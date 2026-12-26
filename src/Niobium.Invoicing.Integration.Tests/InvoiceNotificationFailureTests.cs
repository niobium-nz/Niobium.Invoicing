using Azure;
using Azure.Data.Tables;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;
using Niobium.Invoicing.Testing;
using Niobium.Messaging;
using Niobium.Notification;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    [DataRow(NotificationSubmissionFailureKind.TemplateMissing, InvoiceNotificationFailure.TemplateMissing, false)]
    [DataRow(NotificationSubmissionFailureKind.ProviderRejected, InvoiceNotificationFailure.ProviderRejected, false)]
    [DataRow(NotificationSubmissionFailureKind.TemplateMissing, InvoiceNotificationFailure.TemplateMissing, true)]
    [DataRow(NotificationSubmissionFailureKind.ProviderRejected, InvoiceNotificationFailure.ProviderRejected, true)]
    public async Task SubmissionFailure_ProjectsOnceForTheFrozenInvoiceAndPreservesItsLifecycle(
        NotificationSubmissionFailureKind outcome, InvoiceNotificationFailure expected, bool managedLink)
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, default);
        string biller = Invoice.BuildPartitionKey(request.BillerID);
        string invoice = Invoice.BuildRowKey(request.InvoiceID);
        InvoiceNotificationDeliveryFlow notifications = host.Services.GetRequiredService<InvoiceNotificationDeliveryFlow>();
        InvoiceNotificationFailureConsumer consumer = new(notifications);
        DateTimeOffset at = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        NotificationSubmissionFailureEvent failure = FailureEvent(request, outcome, at);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReceiveFailure(consumer, failure, "wrong-envelope"));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));

        var invoices = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain owner = await invoices.GetAsync(biller, invoice, forceLoad: true);
        if (managedLink)
        {
            await RunWithManagedRecipientLinks(request.BillerID, async () =>
            {
                PreparedInvoiceEmail? notification = await owner.FreezeForEmailAsync(
                    request.InvoiceItems.ToArray(), "synthetic-integration-salt", default);
                Assert.IsNotNull(notification);
                Invoice frozen = await owner.GetEntityAsync();
                Assert.IsNull(frozen.Token);
                InvoiceRecipientLink? issued = frozen.ReadLifecycle()?.FrozenRecipientLink;
                Assert.IsNotNull(issued);
                at = issued.IssuedAt.AddSeconds(1);
                failure.OccurredAt = at;
                await owner.ChangeRecipientLinkAsync(request.Tenant, request.BillerID, new()
                {
                    Operation = Guid.NewGuid(), ExpectedGeneration = issued.Generation, Reason = "Owned failure test replacement"
                }, InvoiceRecipientLinkAction.Replace);
                InvoiceLifecycleSnapshot? replaced = (await owner.GetEntityAsync()).ReadLifecycle();
                Assert.IsNotNull(replaced?.RecipientLink);
                Assert.AreNotEqual(issued.Generation, replaced.RecipientLink.Generation);
                Assert.AreEqual(issued, replaced.FrozenRecipientLink);
            });
        }
        else
        {
            await owner.FreezeAsync(request.InvoiceItems.ToArray(), "synthetic-integration-salt", default);
        }

        InvoiceLifecycleFlow lifecycle = host.Services.GetRequiredService<InvoiceLifecycleFlow>();
        InvoiceLifecycleStatus cancelled = await lifecycle.CancelAsync(request.BillerID, request.InvoiceID,
            request.Tenant, new() { Operation = Guid.NewGuid(), Reason = "Owned failure test cancellation" });
        IRepository<Invoice> invoiceRows = host.Services.GetRequiredService<IRepository<Invoice>>();
        Invoice original = (await invoiceRows.RetrieveAsync(biller, invoice))!;

        failure.Tenant = request.Tenant;
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));
        failure.Tenant = request.BillerID;
        failure.Channel = "ContactUs";
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));
        failure.Channel = "Invoice";
        await ReceiveFailure(consumer, failure);

        IRepository<InvoiceNotificationDelivery> evidenceRows = host.Services.GetRequiredService<IRepository<InvoiceNotificationDelivery>>();
        InvoiceNotificationDelivery stored = (await evidenceRows.RetrieveAsync(biller, invoice))!;
        await ReceiveFailure(consumer, failure);
        failure.OccurredAt = at.AddSeconds(1);
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));
        Assert.AreEqual(stored.ETag, (await evidenceRows.RetrieveAsync(biller, invoice))?.ETag);

        InvoiceLifecycleStatus withFailure = await lifecycle.GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual(cancelled.Delivery, withFailure.Delivery);
        Assert.IsNull(withFailure.ConfirmedDeliveredAt);
        Assert.AreEqual(new InvoiceNotificationProgress(null, null, at, expected), withFailure.Notification);

        InvoiceNotificationDeliveryConsumer receipts = new(notifications);
        NotificationDeliveryEvent delivered = Receipt(request, NotificationDeliveryKind.Delivered, "delivered", at.AddSeconds(2));
        delivered.SubmissionID = "unrelated-submission";
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => Receive(receipts, delivered));
        Assert.AreEqual(stored.ETag, (await evidenceRows.RetrieveAsync(biller, invoice))?.ETag);
        delivered.SubmissionID = failure.SubmissionID;
        await Receive(receipts, delivered);
        InvoiceLifecycleStatus confirmed = await lifecycle.GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual(InvoiceDeliveryState.Delivered, confirmed.Delivery);
        Assert.AreEqual(expected, confirmed.Notification?.LastFailure);
        Assert.IsTrue(confirmed.Cancelled);
        Assert.AreEqual(cancelled.PaymentHistory, confirmed.PaymentHistory);
        await Receive(receipts, Receipt(request, NotificationDeliveryKind.Complained, "complained", at.AddSeconds(3)));
        InvoiceLifecycleStatus latest = await lifecycle.GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual(InvoiceNotificationFailure.Complained, latest.Notification?.LastFailure);
        Assert.AreEqual(original.ETag, (await invoiceRows.RetrieveAsync(biller, invoice))?.ETag);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task MissingTemplateFixtureRemovesTheOwnedInvoiceAndExpectedFailure()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, default);
        StorageKey key = InvoiceNotificationDelivery.BuildKey(request.BillerID, request.InvoiceID);
        var domains = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain invoice = await domains.GetAsync(key.PartitionKey, key.RowKey, forceLoad: true);
        await invoice.FreezeAsync(request.InvoiceItems.ToArray(), "synthetic-integration-salt", default);
        InvoiceNotificationFailureConsumer consumer = new(host.Services.GetRequiredService<InvoiceNotificationDeliveryFlow>());
        NotificationSubmissionFailureEvent failure = FailureEvent(request, NotificationSubmissionFailureKind.TemplateMissing,
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        TableClient invoices = tableService!.GetTableClient(prefix + nameof(Invoice));
        TableClient projections = tableService.GetTableClient(prefix + InvoiceDeliveryFixture.Table);
        TableEntity owned = (await invoices.GetEntityAsync<TableEntity>(key.PartitionKey, key.RowKey)).Value;
        await InvoiceDeliveryFixture.RemoveAfterMissingTemplateAsync(projections, key.PartitionKey, key.RowKey,
            failure.OccurredAt, WaitForFailure, () => invoices.DeleteEntityAsync(key.PartitionKey, key.RowKey, owned.ETag));

        Assert.IsFalse((await invoices.GetEntityIfExistsAsync<TableEntity>(key.PartitionKey, key.RowKey)).HasValue);
        Assert.IsFalse((await projections.GetEntityIfExistsAsync<TableEntity>(key.PartitionKey, key.RowKey)).HasValue);

        async Task WaitForFailure(Func<Task<bool>> observe)
        {
            Assert.IsFalse(await observe());
            await ReceiveFailure(consumer, failure);
            Assert.IsTrue(await observe());
        }
    }

    [TestMethod]
    public async Task ReceiptAndFailureShareASubmissionAndConditionalVersion()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, default);
        StorageKey key = InvoiceNotificationDelivery.BuildKey(request.BillerID, request.InvoiceID);
        var invoices = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain owner = await invoices.GetAsync(key.PartitionKey, key.RowKey, forceLoad: true);
        await owner.FreezeAsync(request.InvoiceItems.ToArray(), "synthetic-integration-salt", default);
        InvoiceNotificationDeliveryFlow notifications = host.Services.GetRequiredService<InvoiceNotificationDeliveryFlow>();
        InvoiceNotificationDeliveryConsumer receipts = new(notifications);
        InvoiceNotificationFailureConsumer failures = new(notifications);
        DateTimeOffset at = DateTimeOffset.UtcNow;
        await Receive(receipts, Receipt(request, NotificationDeliveryKind.Submitted, "submitted", at));

        NotificationSubmissionFailureEvent failure = FailureEvent(request, NotificationSubmissionFailureKind.ProviderRejected, at.AddSeconds(1));
        string submissionID = failure.SubmissionID;
        failure.SubmissionID = "unrelated-submission";
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(failures, failure));

        var repository = host.Services.GetRequiredService<IDomainRepository<InvoiceNotificationDeliveryDomain, InvoiceNotificationDelivery>>();
        InvoiceNotificationDeliveryDomain stale = await repository.GetAsync(key.PartitionKey, key.RowKey, forceLoad: true);
        await stale.GetEntityAsync();
        failure.SubmissionID = submissionID;
        await ReceiveFailure(failures, failure);

        NotificationDeliveryEvent delivered = Receipt(request, NotificationDeliveryKind.Delivered, "delivered", at.AddSeconds(2));
        RepositoryFailureException conflict = await Assert.ThrowsExactlyAsync<RepositoryFailureException>(() =>
            stale.RecordAsync(delivered, request.BillerID, request.InvoiceID, default));
        Assert.AreEqual(RepositoryFailureKind.StaleVersion, conflict.Kind);
        Assert.AreEqual(RepositoryWriteOutcome.NotCommitted, conflict.WriteOutcome);
        await Receive(receipts, delivered);
        InvoiceLifecycleStatus status = await host.Services.GetRequiredService<InvoiceLifecycleFlow>()
            .GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual<DateTimeOffset?>(delivered.OccurredAt, status.ConfirmedDeliveredAt);
        Assert.AreEqual(InvoiceNotificationFailure.ProviderRejected, status.Notification?.LastFailure);
    }

    private static NotificationSubmissionFailureEvent FailureEvent(IssueInvoiceRequest request,
        NotificationSubmissionFailureKind outcome, DateTimeOffset at) => new()
    {
        ID = "submission-failure",
        Tenant = request.BillerID,
        Channel = "Invoice",
        NotificationID = Invoice.BuildFullID(request.BillerID, request.InvoiceID),
        SubmissionID = "original-invoice-submission",
        Kind = outcome,
        OccurredAt = at,
    };

    private static Task ReceiveFailure(InvoiceNotificationFailureConsumer consumer, NotificationSubmissionFailureEvent failure,
        string? envelopeID = null)
    {
        MessagingEntry<NotificationSubmissionFailureEvent> entry = new() { ID = failure.ID, Value = failure };
        ServiceBusReceivedMessage message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(entry.Body), messageId: envelopeID ?? failure.ID, contentType: "application/json");
        return consumer.Run(message, default);
    }
}
