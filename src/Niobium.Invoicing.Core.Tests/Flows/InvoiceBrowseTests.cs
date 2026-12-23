using System.Text.Json;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Customers;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class InvoiceBrowseTests
{
    [TestMethod]
    public async Task Pages_are_partitioned_filter_by_customer_and_preserve_a_continuation_for_empty_filtered_pages()
    {
        IssuanceScenario s = new();
        Guid biller = s.Request.BillerID;
        Guid tenant = s.Request.Tenant;
        Guid customer = s.Request.BilleeID;
        long foreignSharedId = s.Request.InvoiceID - 4;
        Invoice foreignBiller = Invoice.BuildNew(foreignSharedId, s.Biller, s.Billee);
        foreignBiller.Biller = Guid.NewGuid();
        Invoice foreignGroup = Invoice.BuildNew(foreignSharedId, s.Biller, s.Billee);
        foreignGroup.Tenant = Guid.NewGuid();
        Invoice otherCustomer = Invoice.BuildNew(foreignSharedId, s.Biller, s.Billee);
        otherCustomer.Billee = Guid.NewGuid();
        await s.RunAsync();
        await s.Domain().SoftDeleteAsync(tenant, biller,
            new() { Operation = Guid.NewGuid(), Reason = "synthetic archive" }, s.Clock.GetUtcNow());
        Invoice archived = s.Stored!;
        Invoice pending = Invoice.BuildNew(s.Request.InvoiceID - 1, s.Biller, s.Billee);
        pending.SetPreparationStage(InvoicePreparationStage.Preparing);
        Invoice visible = Invoice.BuildNew(foreignSharedId, s.Biller, s.Billee);
        visible.GrandTotalCents = 11500;
        const string providerCursor = "internal-table-state";

        SetPage(s, 5, null, [foreignBiller, foreignGroup, otherCustomer, archived, pending], providerCursor);
        SetPage(s, 5, providerCursor, [visible], null);
        InvoiceBrowseFlow flow = CreateFlow(s);
        InvoiceBrowsePage first = await flow.ListAsync(biller, tenant, customer, 5, null, default);
        Assert.IsEmpty(first.Invoices);
        Assert.IsNotNull(first.Continuation);
        Assert.DoesNotContain(providerCursor, first.Continuation);

        InvoiceBrowsePage second = await flow.ListAsync(biller, tenant, customer, 5, first.Continuation, default);
        Assert.IsNull(second.Continuation);
        Assert.HasCount(1, second.Invoices);
        Assert.AreEqual(foreignSharedId, second.Invoices[0].InvoiceId);
        Assert.AreEqual(customer, second.Invoices[0].CustomerId);
        Assert.AreEqual("NZD", second.Invoices[0].Currency);
        Assert.AreEqual(11500L, second.Invoices[0].GrandTotalCents);

        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, null, 5, first.Continuation, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, customer, 4, first.Continuation, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(Guid.NewGuid(), tenant, customer, 5, first.Continuation, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, Guid.NewGuid(), customer, 5, first.Continuation, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, customer, 51, null, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, Guid.Empty, 5, null, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, customer, 5, "invalid", default));
    }

    [TestMethod]
    [DataRow(null, InvoicePreparationStage.Draft, true)]
    [DataRow("ready-v1", InvoicePreparationStage.Ready, true)]
    [DataRow("frozen-v1", InvoicePreparationStage.Frozen, true)]
    [DataRow("preparing-v1", InvoicePreparationStage.Preparing, false)]
    [DataRow("retryable-v1", InvoicePreparationStage.Retryable, false)]
    [DataRow("unsupported-invoice-state", InvoicePreparationStage.Draft, false)]
    public async Task List_and_details_agree_on_invoice_visibility(string? checkpoint, InvoicePreparationStage stage, bool visible)
    {
        IssuanceScenario s = new();
        Invoice invoice = Invoice.BuildNew(s.Request.InvoiceID, s.Biller, s.Billee);
        invoice.IssuanceState = checkpoint;
        s.Stored = invoice;
        SetPage(s, 5, null, [invoice], null);
        InvoiceBrowseFlow flow = CreateFlow(s);

        InvoiceBrowsePage list = await flow.ListAsync(s.Request.BillerID, s.Request.Tenant, null, 5, null, default);
        if (visible)
        {
            InvoiceBrowseDetails details = await flow.GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default);
            Assert.AreEqual(stage, details.Summary.Preparation);
            Assert.AreEqual(details.Summary, list.Invoices.Single());
        }
        else
        {
            Assert.IsEmpty(list.Invoices);
            ApplicationException error = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
                flow.GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default));
            Assert.AreEqual(404, error.ErrorCode);
        }

        s.ItemRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Details_return_verified_snapshot_even_if_current_legacy_rows_or_customer_change()
    {
        IssuanceScenario s = new();
        await s.RunAsync();
        int invoiceWrites = s.InvoiceWrites;
        int itemWrites = s.ItemWrites;
        s.ItemRepo.Invocations.Clear();
        s.Billee.Name = "New directory name";
        s.Items[0].Subject = "Unverified replacement from the colliding partition";
        s.Stored!.Token = "synthetic-hidden-link-token";
        InvoiceBrowseFlow flow = CreateFlow(s);

        InvoiceBrowseDetails result = await flow.GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default);
        Assert.AreEqual("Synthetic customer", result.Summary.CustomerName);
        Assert.AreEqual(10000L, result.Summary.SubtotalCents);
        Assert.AreEqual(1500L, result.Summary.TaxCents);
        Assert.AreEqual(11500L, result.Summary.GrandTotalCents);
        Assert.AreEqual(InvoiceBrowseLineStatus.Verified, result.LineStatus);
        Assert.HasCount(1, result.Lines!);
        Assert.AreEqual("Synthetic service", result.Lines![0].Subject);
        Assert.AreEqual(10000L, result.Lines[0].LineTotalCents);
        string response = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("synthetic-hidden-link-token", response);
        Assert.DoesNotContain("Unverified replacement", response);
        Assert.AreEqual(invoiceWrites, s.InvoiceWrites);
        Assert.AreEqual(itemWrites, s.ItemWrites);
        s.ItemRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Historically_unattributed_lines_and_wrong_owners_are_not_exposed()
    {
        IssuanceScenario s = new();
        s.Stored = Invoice.BuildNew(s.Request.InvoiceID, s.Biller, s.Billee);
        s.Items.Add(s.Request.InvoiceItems.Single());
        InvoiceBrowseFlow flow = CreateFlow(s);
        InvoiceBrowseDetails result = await flow.GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default);
        Assert.AreEqual(InvoiceBrowseLineStatus.Unverified, result.LineStatus);
        Assert.IsNull(result.Lines);

        s.InvoiceRepo.Setup(p => p.RetrieveAsync(Invoice.BuildPartitionKey(Guid.Parse("941a934f-9c27-43ac-b634-6d41d40577d3")),
            Invoice.BuildRowKey(s.Request.InvoiceID), It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(s.Stored);
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.GetAsync(Guid.Parse("941a934f-9c27-43ac-b634-6d41d40577d3"),
            s.Request.Tenant, s.Request.InvoiceID, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.GetAsync(s.Request.BillerID, Guid.NewGuid(), s.Request.InvoiceID, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.GetAsync(s.Request.BillerID, s.Request.Tenant, 0, default));
        s.ItemRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Archived_detailed_invoice_is_hidden()
    {
        IssuanceScenario s = new();
        await s.RunAsync();
        await s.Domain().SoftDeleteAsync(s.Request.Tenant, s.Request.BillerID,
            new() { Operation = Guid.NewGuid(), Reason = "synthetic archive" }, s.Clock.GetUtcNow());

        ApplicationException error = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            CreateFlow(s).GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default));
        Assert.AreEqual(404, error.ErrorCode);
    }

    [TestMethod]
    public async Task Cancelled_invoices_are_visible_but_externally_changed_rows_do_not_reuse_previous_lines()
    {
        IssuanceScenario s = new();
        await s.RunAsync();
        await s.Domain().CancelAsync(s.Request.Tenant, s.Request.BillerID,
            new() { Operation = Guid.NewGuid(), Reason = "synthetic cancellation" }, s.Clock.GetUtcNow());
        InvoiceBrowseFlow flow = CreateFlow(s);
        InvoiceBrowseDetails cancelled = await flow.GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default);
        Assert.IsTrue(cancelled.Summary.Cancelled);
        Assert.AreEqual(InvoiceBrowseLineStatus.Verified, cancelled.LineStatus);

        // An old maintenance path changed fields without committing a matching line snapshot.
        s.Stored!.Terms = "Edited outside the writer";
        InvoiceBrowseDetails inconsistent = await flow.GetAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default);
        Assert.IsTrue(inconsistent.Summary.Cancelled);
        Assert.AreEqual(InvoiceBrowseLineStatus.Unverified, inconsistent.LineStatus);
        Assert.IsNull(inconsistent.Lines);
    }

    [TestMethod]
    public void Paging_state_is_expiring_and_rejects_wrong_context_or_modified_values()
    {
        DirectoryCursor.Binding binding = new(DirectoryCursor.Kind.Invoice, Guid.NewGuid(), Guid.NewGuid(), null, 25);
        const string salt = "synthetic";
        const string data = "private provider cursor";
        DateTimeOffset now = DateTimeOffset.UtcNow;

        string cursor = DirectoryCursor.Create(binding, data, now, salt);
        Assert.AreEqual(data, DirectoryCursor.Read(binding, cursor, now.AddMinutes(29), salt));
        Assert.AreNotEqual(cursor, DirectoryCursor.Create(binding, data, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(binding, cursor, now.AddMinutes(30), salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(binding, cursor, now, "changed"));
        char altered = cursor[5] == 'A' ? 'B' : 'A';
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(binding, cursor[..5] + altered + cursor[6..], now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(binding, new string('a', 52), now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(binding, "ZZZ+ZZZZZZZZZ", now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Create(binding, "", now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Create(binding, data, now, ""));
    }

    [TestMethod]
    public void Invoice_and_customer_cursors_do_not_interchange_and_customer_filters_are_bound()
    {
        DirectoryCursor.Binding invoice = new(DirectoryCursor.Kind.Invoice, Guid.NewGuid(), Guid.NewGuid(), null, 25);
        DirectoryCursor.Binding customer = invoice with { Kind = DirectoryCursor.Kind.Customer };
        DateTimeOffset now = DateTimeOffset.UtcNow;
        const string salt = "synthetic";
        const string position = "shared provider token example";
        string invoiceCursor = DirectoryCursor.Create(invoice, position, now, salt);
        string customerCursor = DirectoryCursor.Create(customer, position, now, salt);

        Assert.AreEqual(position, DirectoryCursor.Read(customer, customerCursor, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(customer, invoiceCursor, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() => DirectoryCursor.Read(invoice, customerCursor, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() =>
            DirectoryCursor.Read(customer with { SearchName = "" }, customerCursor, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() =>
            DirectoryCursor.Read(customer with { SearchName = "buyer" }, customerCursor, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() =>
            DirectoryCursor.Read(customer with { IncludeDisabled = true }, customerCursor, now, salt));

        DirectoryCursor.Binding filtered = customer with { SearchName = "buyer", IncludeDisabled = true };
        string filteredCursor = DirectoryCursor.Create(filtered, position, now, salt);
        Assert.AreEqual(position, DirectoryCursor.Read(filtered, filteredCursor, now, salt));
        Assert.ThrowsExactly<ApplicationException>(() =>
            DirectoryCursor.Read(filtered with { SearchName = "another buyer" }, filteredCursor, now, salt));
    }

    [TestMethod]
    public async Task Customer_directory_continues_a_filtered_empty_page_without_exposing_storage_state()
    {
        IssuanceScenario s = new();
        Guid biller = s.Request.BillerID;
        Guid tenant = s.Request.Tenant;
        BillerHome home = BillerHome.For(new(tenant, biller));
        Mock<IRepository<BillerHome>> homes = new(MockBehavior.Strict);
        homes.Setup(repo => repo.RetrieveAsync(home.UserPrefix, BillerHome.BuildRowKey(biller), null,
            It.IsAny<CancellationToken>())).ReturnsAsync(home);

        const string provider = "customer-legacy-storage-pointer";
        const string search = "Synthetic";
        string partition = Billee.BuildPartitionKey(biller);
        s.BilleeRepo.Setup(repo => repo.GetAsync(partition, 1, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityBag<Billee>([], provider));
        s.BilleeRepo.Setup(repo => repo.GetAsync(partition, 1, provider, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityBag<Billee>([s.Billee], null));

        CustomerDirectoryFlow flow = new(s.BilleeRepo.Object, homes.Object, s.Clock,
            Microsoft.Extensions.Options.Options.Create(s.Options), s.Disablements);
        CustomerPage first = await flow.ListAsync(biller, tenant, 1, null, search, false, default);
        Assert.IsEmpty(first.Customers);
        Assert.IsNotNull(first.NextCursor);
        Assert.DoesNotContain(provider, first.NextCursor);
        CustomerPage second = await flow.ListAsync(biller, tenant, 1, first.NextCursor, search, false, default);
        Assert.IsNull(second.NextCursor);
        Assert.HasCount(1, second.Customers);

        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, 1, first.NextCursor, search, true, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => flow.ListAsync(biller, tenant, 1, first.NextCursor, null, false, default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            CreateFlow(s).ListAsync(biller, tenant, null, 1, first.NextCursor, default));
    }

    private static InvoiceBrowseFlow CreateFlow(IssuanceScenario s)
    {
        GenericDomainRepository<InvoiceDomain, Invoice> domains = new(() =>
            new(Microsoft.Extensions.Options.Options.Create(s.Options), new(() => s.InvoiceRepo.Object), [], s.History.Domains(),
                s.ItemStore, s.Clock, s.PaymentRecords.Payments.Object, s.PaymentRecords.Postings.Object, s.PaymentRecords.Index.Object),
            new(() => s.InvoiceRepo.Object));
        return new(s.InvoiceRepo.Object, domains, Microsoft.Extensions.Options.Options.Create(s.Options), s.Clock);
    }

    private static void SetPage(IssuanceScenario s, int size, string? cursor, Invoice[] data, string? next)
        => s.InvoiceRepo.Setup(repository => repository.GetAsync(Invoice.BuildPartitionKey(s.Request.BillerID), size,
            cursor, null, It.IsAny<CancellationToken>())).ReturnsAsync(new EntityBag<Invoice>(data, next));
}
