using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Draft_creation_handles_concurrent_exact_replays_and_keeps_issued_invoices_separate()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        InvoiceDraftFlow flow = host!.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid id = Guid.NewGuid();
        Guid actor = Guid.NewGuid();
        InvoiceDraftContent content = new(fixture.BilleeID, [new("Synthetic draft", "One line", 1200, 2)], null);

        SavedInvoiceDraft[] results = await Task.WhenAll(
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, actor, content, default),
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, actor, content, default));
        Assert.AreEqual(results[0].CreatedAt, results[1].CreatedAt);

        SavedInvoiceDraft saved = await flow.GetAsync(fixture.BillerID, fixture.Tenant, id, default);
        Assert.AreEqual(id, saved.DraftId);
        Assert.AreEqual(content.CustomerId, saved.Content.CustomerId);
        CollectionAssert.AreEqual(content.Lines.ToArray(), saved.Content.Lines.ToArray());
        IRepository<InvoiceDraft> drafts = host.Services.GetRequiredService<IRepository<InvoiceDraft>>();
        StorageKey key = InvoiceDraft.Key(fixture.BillerID, id);
        InvoiceDraft? row = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
        Assert.IsNotNull(row);
        Assert.AreEqual(actor, row.CreatedBy);
        Assert.AreEqual(fixture.Tenant, row.ManagementGroup);
        Assert.IsNotNull(row.ETag);
        Invoice? invoice = await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(fixture.BillerID), Invoice.BuildRowKey(fixture.InvoiceID));
        Assert.IsNull(invoice);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Draft_ownership_and_operation_identity_are_checked_before_a_replay_can_return_content()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        InvoiceDraftFlow flow = host!.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid id = Guid.NewGuid();
        InvoiceDraftContent content = new(fixture.BilleeID, [new("Synthetic draft", null, 100, 1)], null);
        await flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, fixture.BillerID, content, default);

        ApplicationException wrongGroup = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.GetAsync(fixture.BillerID, Guid.NewGuid(), id, default));
        Assert.AreEqual(404, wrongGroup.ErrorCode);
        ApplicationException wrongBiller = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.GetAsync(Guid.NewGuid(), fixture.Tenant, id, default));
        Assert.AreEqual(404, wrongBiller.ErrorCode);
        ApplicationException changed = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, fixture.BillerID,
                content with { Lines = [new("Changed draft", null, 100, 1)] }, default));
        Assert.AreEqual(409, changed.ErrorCode);
        ApplicationException customer = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, Guid.NewGuid(), fixture.BillerID,
                content with { CustomerId = Guid.NewGuid() }, default));
        Assert.AreEqual(404, customer.ErrorCode);
    }
}
