using Azure;
using Azure.Data.Tables;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Release_guard_after_notification_drain_preserves_parent_and_receipt()
    {
        (TableClient invoices, TableClient receipts, TableEntity owned) = await SeedDeliveryCleanupFixture();
        bool waited=false, parentDeleted=false;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>InvoiceDeliveryFixture.RemoveAsync(receipts,owned.PartitionKey,owned.RowKey,true,true,
            async observe=> { DateTimeOffset submitted=DateTimeOffset.UtcNow; await receipts.AddEntityAsync(new TableEntity(owned.PartitionKey,owned.RowKey)
                { ["Version"]=1,["SubmittedAt"]=submitted,["DeliveredAt"]=submitted.AddSeconds(1) }); Assert.IsTrue(await observe());waited=true; },
            ()=> {parentDeleted=true;return Task.CompletedTask;}, ()=> {Assert.IsTrue(waited);return Task.FromException(new InvalidOperationException("synthetic drift")); }));
        Assert.IsFalse(parentDeleted);
        Assert.IsTrue((await invoices.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey,owned.RowKey)).HasValue);
        Assert.IsTrue((await receipts.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey,owned.RowKey)).HasValue);
    }

    [TestMethod]
    public async Task Delivery_fixture_claim_refuses_a_previous_projection_at_the_exact_invoice_key()
    {
        TableClient receipts = tableService!.GetTableClient(prefix + InvoiceDeliveryFixture.Table);
        TableEntity stale = new(Invoice.BuildPartitionKey(Guid.NewGuid()), Invoice.BuildRowKey(Invoice.ParseID(DateTimeOffset.UtcNow)))
        {
            ["Version"] = 1
        };
        await receipts.AddEntityAsync(stale);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            InvoiceDeliveryFixture.RequireUnclaimedAsync(receipts, stale.PartitionKey, stale.RowKey));

        Assert.IsTrue((await receipts.GetEntityIfExistsAsync<TableEntity>(stale.PartitionKey, stale.RowKey)).HasValue,
            "The refused claim must preserve the prior projection.");
    }

    [TestMethod]
    public async Task Delivery_fixture_cleanup_refuses_an_unsupported_receipt_before_parent_removal()
    {
        (TableClient invoices, TableClient receipts, TableEntity owned) = await SeedDeliveryCleanupFixture();
        await receipts.AddEntityAsync(new TableEntity(owned.PartitionKey, owned.RowKey) { ["Version"] = 2 });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            InvoiceDeliveryFixture.RemoveAsync(receipts, owned.PartitionKey, owned.RowKey, false, false, UnexpectedReceiptWait,
                () => invoices.DeleteEntityAsync(owned.PartitionKey, owned.RowKey, owned.ETag)));

        Assert.IsTrue((await invoices.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue,
            "Receipt validation must run before removing its ownership anchor.");
        Assert.IsTrue((await receipts.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Delivery_fixture_cleanup_waits_for_expected_receipts_before_removing_the_parent(bool delivered)
    {
        (TableClient invoices, TableClient receipts, TableEntity owned) = await SeedDeliveryCleanupFixture();

        Task Remove() => InvoiceDeliveryFixture.RemoveAsync(receipts, owned.PartitionKey, owned.RowKey, true, true, WaitForFacts,
            () => invoices.DeleteEntityAsync(owned.PartitionKey, owned.RowKey, owned.ETag));

        if (delivered)
            await Remove();
        else
            await Assert.ThrowsExactlyAsync<TimeoutException>(Remove);

        Assert.AreEqual(!delivered, (await invoices.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);
        Assert.AreEqual(!delivered, (await receipts.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);

        async Task WaitForFacts(Func<Task<bool>> observed)
        {
            Assert.IsFalse(await observed(), "A missing projection is still pending.");
            Assert.IsTrue((await invoices.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);
            DateTimeOffset submitted = DateTimeOffset.UtcNow;
            TableEntity receipt = new(owned.PartitionKey, owned.RowKey) { ["Version"] = 1, ["SubmittedAt"] = submitted };
            await receipts.AddEntityAsync(receipt);
            Assert.IsFalse(await observed(), "Submission alone is still pending.");
            Assert.IsTrue((await invoices.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);
            if (!delivered)
                throw new TimeoutException("The expected fixture delivery remained pending.");
            receipt["DeliveredAt"] = submitted.AddSeconds(1);
            await receipts.UpsertEntityAsync(receipt, TableUpdateMode.Replace);
            Assert.IsTrue(await observed());
        }
    }

    [TestMethod]
    [DataRow(InvoiceNotificationFailure.ProviderRejected, 0)]
    [DataRow(InvoiceNotificationFailure.TemplateMissing, 1)]
    public async Task Missing_template_cleanup_preserves_the_invoice_when_the_failure_does_not_match(
        InvoiceNotificationFailure outcome, int delaySeconds)
    {
        (TableClient invoices, TableClient projections, TableEntity owned) = await SeedDeliveryCleanupFixture();
        DateTimeOffset failedAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await projections.AddEntityAsync(new TableEntity(owned.PartitionKey, owned.RowKey)
        {
            [nameof(InvoiceNotificationDelivery.Version)] = 2,
            [nameof(InvoiceNotificationDelivery.SubmissionID)] = "owned-submission",
            [nameof(InvoiceNotificationDelivery.SubmissionFailureEventID)] = "owned-failure",
            [nameof(InvoiceNotificationDelivery.SubmissionFailedAt)] = failedAt.AddSeconds(delaySeconds),
            [nameof(InvoiceNotificationDelivery.SubmissionFailureCode)] = (int)outcome,
        });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            InvoiceDeliveryFixture.RemoveAfterMissingTemplateAsync(projections, owned.PartitionKey, owned.RowKey, failedAt,
                async observe => Assert.IsFalse(await observe()),
                () => invoices.DeleteEntityAsync(owned.PartitionKey, owned.RowKey, owned.ETag)));

        Assert.IsTrue((await invoices.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);
        Assert.IsTrue((await projections.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue);
    }

    [TestMethod]
    public async Task Delivery_fixture_cleanup_preserves_a_projection_changed_after_capture()
    {
        (TableClient invoices, TableClient receipts, TableEntity owned) = await SeedDeliveryCleanupFixture();
        await receipts.AddEntityAsync(new TableEntity(owned.PartitionKey, owned.RowKey) { ["Version"] = 1 });

        RequestFailedException refusal = await Assert.ThrowsExactlyAsync<RequestFailedException>(() =>
            InvoiceDeliveryFixture.RemoveAsync(receipts, owned.PartitionKey, owned.RowKey, false, false, UnexpectedReceiptWait,
                async () =>
                {
                    TableEntity changed = (await receipts.GetEntityAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).Value;
                    changed["DeliveredAt"] = DateTimeOffset.UtcNow;
                    await receipts.UpdateEntityAsync(changed, changed.ETag);
                    await invoices.DeleteEntityAsync(owned.PartitionKey, owned.RowKey, owned.ETag);
                }));

        Assert.AreEqual(412, refusal.Status);
        Assert.IsTrue((await receipts.GetEntityIfExistsAsync<TableEntity>(owned.PartitionKey, owned.RowKey)).HasValue,
            "A changed receipt requires its own observed ETag.");
    }

    private static Task UnexpectedReceiptWait(Func<Task<bool>> _)
        => throw new AssertFailedException("An invoice without a notification attempt must not await delivery.");

    private static async Task<(TableClient Invoices, TableClient Receipts, TableEntity Owned)> SeedDeliveryCleanupFixture()
    {
        TableClient invoices = tableService!.GetTableClient(prefix + nameof(Invoice));
        TableClient receipts = tableService.GetTableClient(prefix + InvoiceDeliveryFixture.Table);
        string billerKey = Invoice.BuildPartitionKey(Guid.NewGuid());
        string invoiceKey = Invoice.BuildRowKey(Invoice.ParseID(DateTimeOffset.UtcNow));
        await invoices.AddEntityAsync(new TableEntity(billerKey, invoiceKey) { [nameof(Invoice.Billee)] = Guid.NewGuid() });
        TableEntity owned = (await invoices.GetEntityAsync<TableEntity>(billerKey, invoiceKey)).Value;
        return (invoices, receipts, owned);
    }
}
