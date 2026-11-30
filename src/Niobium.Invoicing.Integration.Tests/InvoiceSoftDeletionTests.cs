using System.Security.Claims;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Server;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Soft_deletion_hides_ordinary_use_and_retains_saved_links_history_and_payments()
    {
        IssueInvoiceRequest request = await NewRequest();
        request.NotifyBillee = true;
        Guid biller = request.BillerID;
        Guid tenant = request.Tenant;
        long id = request.InvoiceID;
        IssueFlow issue = host!.Services.GetRequiredService<IssueFlow>();
        await issue.RunAsync(request, null, default);
        InvoiceLifecycleFlow lifecycle = host.Services.GetRequiredService<InvoiceLifecycleFlow>();
        RecordInvoicePaymentRequest payment = new()
        {
            Operation = Guid.NewGuid(),
            AmountCents = 12000,
            Currency = "NZD",
            OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Reason = "Synthetic receipt",
            Evidence = "Synthetic reference"
        };
        InvoicePaymentBalance balance = await lifecycle.RecordPaymentAsync(biller, id, tenant, payment);
        IRepository<Invoice> invoices = host.Services.GetRequiredService<IRepository<Invoice>>();
        string partition = Invoice.BuildPartitionKey(biller);
        string row = Invoice.BuildRowKey(id);
        Invoice before = (await invoices.RetrieveAsync(partition, row))!;
        InvoiceDomain delivery = await host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>()
            .GetAsync(partition, row, forceLoad: true);
        Assert.IsTrue(await delivery.CanQueueNotificationAsync(before.Token!));
        HTMLFlow html = host.Services.GetRequiredService<HTMLFlow>();
        string publicView = await html.RunAsync(biller, id, before.Token!, default);
        SoftDeleteInvoiceRequest command = new()
        {
            Operation = Guid.NewGuid(),
            Reason = "  Archive synthetic invoice  "
        };
        InvoiceLifecycleFunctions handler = new(lifecycle);
        DefaultHttpContext context = new();
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.SoftDeleteInvoice(context.Request, biller, id, command, default));
        context.User = await HttpBoundaryTests.Parser().ParseAsync(HttpBoundaryTests.Token(
            [new Claim(ClaimTypes.Sid, biller.ToString()), new Claim(ClaimTypes.GroupSid, tenant.ToString())]));
        Assert.IsInstanceOfType<BadRequestResult>(await handler.SoftDeleteInvoice(context.Request, biller, id, null, default));
        InvoiceSoftDeletion deletion = (InvoiceSoftDeletion)((OkObjectResult)await handler.SoftDeleteInvoice(
            context.Request, biller, id, command, default)).Value!;
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.AreEqual(command.Operation, deletion.Operation);
        Assert.AreEqual("Archive synthetic invoice", deletion.Reason);
        Assert.AreEqual(biller, deletion.Actor);

        Invoice archived = (await invoices.RetrieveAsync(partition, row))!;
        InvoiceLifecycleSnapshot stored = archived.ReadLifecycle()!;
        Assert.AreEqual(4, stored.Version);
        Assert.AreEqual(deletion, stored.SoftDeletion);
        Assert.AreEqual(before.ReadLifecycle()!.Payments, stored.Payments);
        Assert.IsTrue(archived.Token == before.Token && archived.Delivered == before.Delivered);
        Assert.AreEqual(deletion, await lifecycle.SoftDeleteAsync(biller, id, tenant, command));
        Assert.AreEqual(archived.ETag, (await invoices.RetrieveAsync(partition, row))!.ETag);
        command.Reason = "Conflicting evidence";
        ApplicationException conflict = await Assert.ThrowsExactlyAsync<ApplicationException>(() => lifecycle.SoftDeleteAsync(biller, id, tenant, command));
        Assert.AreEqual(409, conflict.ErrorCode);

        ApplicationException status = await Assert.ThrowsExactlyAsync<ApplicationException>(() => lifecycle.GetAsync(biller, id, tenant));
        Assert.AreEqual(404, status.ErrorCode);
        ApplicationException debug = await Assert.ThrowsExactlyAsync<ApplicationException>(() => html.RunForDebugAsync(biller, id, default));
        Assert.AreEqual(404, debug.ErrorCode);
        ApplicationException upsert = await Assert.ThrowsExactlyAsync<ApplicationException>(() => issue.RunAsync(request, null, default));
        Assert.AreEqual(409, upsert.ErrorCode);
        EmailFlow email = host.Services.GetRequiredService<EmailFlow>();
        ApplicationException resend = await Assert.ThrowsExactlyAsync<ApplicationException>(() => email.RunAsync(biller, id, default));
        Assert.AreEqual(409, resend.ErrorCode);
        Assert.IsFalse(await delivery.CanQueueNotificationAsync(before.Token!));
        Assert.HasCount(1, messages);
        Assert.AreEqual(publicView, await html.RunAsync(biller, id, before.Token!, default));
        Assert.AreEqual(balance, await lifecycle.GetPaymentBalanceAsync(biller, id, tenant));

        InvoiceHistoryPage recorded = await lifecycle.GetHistoryAsync(biller, id, tenant);
        Assert.IsNotNull(recorded.Entry);
        Assert.AreEqual(InvoiceChangeKind.SoftDeleted, recorded.Entry.Change.Kind);
        Assert.AreEqual(InvoiceChangeAuthority.AuthenticatedBiller, recorded.Entry.Change.Authority);
        Assert.AreEqual(deletion.At, recorded.Entry.Change.At);
        Assert.AreEqual(deletion, recorded.Entry.Snapshot.Lifecycle!.SoftDeletion);
        Assert.IsTrue(InvoiceRevision.MatchesInvoice(recorded.Entry.Snapshot, archived));
        Assert.HasCount(1, recorded.Entry.Snapshot.Lines);
        InvoiceHistoryPage prior = await lifecycle.GetHistoryAsync(biller, id, tenant, recorded.Continuation);
        Assert.AreEqual(InvoiceChangeKind.PaymentReceived, prior.Entry!.Change.Kind);
        Assert.IsNull(prior.Entry.Snapshot.Lifecycle!.SoftDeletion);
        Assert.ThrowsExactly<InvalidOperationException>(() => archived.StoreLifecycle(before.ReadLifecycle()!));

        await lifecycle.ReversePaymentAsync(biller, id, tenant, new()
        {
            Operation = Guid.NewGuid(),
            Reverses = payment.Operation,
            AmountCents = 1000,
            Currency = "NZD",
            OccurredAt = DateTimeOffset.UtcNow,
            Reason = "Synthetic reversal",
            Evidence = "Synthetic reversal reference"
        });
        Invoice after = (await invoices.RetrieveAsync(partition, row))!;
        Assert.AreEqual(4, after.ReadLifecycle()!.Version);
        Assert.AreEqual(deletion, after.ReadLifecycle()!.SoftDeletion);
        Assert.AreEqual(11000, (await lifecycle.GetPaymentBalanceAsync(biller, id, tenant)).SettledCents);
        InvoiceHistoryPage latest = await lifecycle.GetHistoryAsync(biller, id, tenant);
        Assert.AreEqual(InvoiceChangeKind.PaymentReversed, latest.Entry!.Change.Kind);
        Assert.AreEqual(deletion, latest.Entry.Snapshot.Lifecycle!.SoftDeletion);
        Assert.IsTrue(InvoiceRevision.MatchesInvoice(latest.Entry.Snapshot, after));
        TableEntity raw = (await tableService!.GetTableClient(prefix + nameof(Invoice)).GetEntityAsync<TableEntity>(partition, row)).Value;
        Assert.AreEqual(latest.Entry.ID, InvoiceCheckpoint.ReadHistoryReference(raw));
        Assert.AreEqual(after.ReadLifecycle()!.Payments!.Head, InvoiceCheckpoint.ReadPaymentPosition(raw)!.Head);
        Assert.ThrowsExactly<InvalidOperationException>(() => InvoiceCheckpoint.ReadActive(raw));
    }

    [TestMethod]
    public async Task Competing_soft_delete_cannot_replace_an_active_preparation_or_its_committed_history()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, default);
        string partition = Invoice.BuildPartitionKey(request.BillerID);
        string row = Invoice.BuildRowKey(request.InvoiceID);
        IDomainRepository<InvoiceDomain, Invoice> domains = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain stale = await domains.GetAsync(partition, row, forceLoad: true);
        _ = await stale.GetEntityAsync();
        InvoiceDomain writer = await domains.GetAsync(partition, row, forceLoad: true);
        InvoiceItem[] items = await host.Services.GetRequiredService<IRepository<InvoiceItem>>()
            .GetAsync(InvoiceItem.BuildPartitionKey(request.InvoiceID)).ToArrayAsync();
        request.Terms = "Preparing synthetic terms";
        Assert.IsTrue(await writer.UpdateAsync(request, items, default));
        Invoice preparing = await writer.GetEntityAsync();
        SoftDeleteInvoiceRequest command = new()
        {
            Operation = Guid.NewGuid(),
            Reason = "Competing archive"
        };
        ApplicationException staleWrite = await Assert.ThrowsExactlyAsync<ApplicationException>(() => stale.SoftDeleteAsync(
            request.Tenant, request.BillerID, command, DateTimeOffset.UtcNow));
        Assert.AreEqual(409, staleWrite.ErrorCode);
        ApplicationException active = await Assert.ThrowsExactlyAsync<ApplicationException>(() => writer.SoftDeleteAsync(
            request.Tenant, request.BillerID, command, DateTimeOffset.UtcNow));
        Assert.AreEqual(409, active.ErrorCode);
        Invoice current = (await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(partition, row))!;
        Assert.AreEqual(preparing.ETag, current.ETag);
        Assert.AreEqual(preparing.LifecycleData, current.LifecycleData);
        Assert.IsNull(current.ReadLifecycle()!.SoftDeletion);
        InvoiceHistoryPage history = await writer.ReadHistoryAsync(request.Tenant, request.BillerID);
        Assert.AreEqual(InvoiceChangeKind.PreparationStarted, history.Entry!.Change.Kind);
        // Every local storage operation above acknowledged its outcome.
        await writer.FailPreparationAsync(default);
    }
}
