using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    private const string LegacyInventoryParents = "LegacyInventoryParents";
    private const string LegacyInventoryLines = "LegacyInventoryLines";

    [TestMethod]
    [DataRow(0, false, "MissingParent")]
    [DataRow(1, false, "SingleParentRequiresAttribution")]
    [DataRow(2, false, "SharedParentKey")]
    [DataRow(1, true, "SingleParentRequiresAttribution")]
    public async Task Legacy_item_inventory_reports_parent_attribution_and_full_line_keys(
        int parentCount, bool noncanonicalParent, string expectedEvidence)
    {
        long id = Invoice.ParseID(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)
            .AddMilliseconds(parentCount + (noncanonicalParent ? 10 : 0)));
        long unrelatedID = id - 1000;
        string invoiceKey = Invoice.BuildRowKey(id);
        string partition = InvoiceItem.BuildPartitionKey(id);
        TableClient parents = tableService!.GetTableClient(prefix + LegacyInventoryParents);
        TableClient lines = tableService.GetTableClient(prefix + LegacyInventoryLines);
        for (int i = 0; i < parentCount; i++)
        {
            Guid biller = noncanonicalParent ? Guid.Empty : Guid.NewGuid();
            await parents.AddEntityAsync(new TableEntity(Invoice.BuildPartitionKey(biller), invoiceKey));
        }
        await parents.AddEntityAsync(new TableEntity(Invoice.BuildPartitionKey(Guid.NewGuid()), Invoice.BuildRowKey(unrelatedID)));
        await lines.AddEntityAsync(new TableEntity(InvoiceItem.BuildPartitionKey(unrelatedID), "1"));
        foreach (string lineKey in new[] { "0", "9223372036854775807", "-9223372036854775808", "001" })
            await lines.AddEntityAsync(new TableEntity(partition, lineKey));

        ETag version = (await lines.GetEntityAsync<TableEntity>(partition, "0")).Value.ETag;
        LegacyInvoiceItemInventory report = await LegacyInvoiceItemInventory.ReadAsync(parents, lines, id, CancellationToken.None);

        Assert.AreEqual(new LegacyInvoiceItemInventory(parentCount, 4, noncanonicalParent ? 1 : 0, 1), report);
        Assert.AreEqual(expectedEvidence, report.ParentEvidence.ToString());
        TableEntity after = (await lines.GetEntityAsync<TableEntity>(partition, "0")).Value;
        Assert.AreEqual(version, after.ETag);
    }

    [TestMethod]
    [DataRow(3, true, 1, 0)]
    [DataRow(4, false, 2, 1)]
    public async Task Legacy_biller_sample_reports_scope_shared_keys_and_malformed_rows_without_writes(
        int maximumRows, bool hasMore, int singleParents, int emptyPartitions)
    {
        long id = Invoice.ParseID(new DateTimeOffset(2022, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(maximumRows));
        Guid biller = Guid.NewGuid();
        string owner = Invoice.BuildPartitionKey(biller);
        string other = Invoice.BuildPartitionKey(Guid.NewGuid());
        string single = Invoice.BuildRowKey(id);
        string shared = Invoice.BuildRowKey(id + 1);
        string empty = Invoice.BuildRowKey(id + 2);
        TableClient parents = tableService!.GetTableClient(prefix + LegacyInventoryParents);
        TableClient lines = tableService.GetTableClient(prefix + LegacyInventoryLines);
        await parents.AddEntityAsync(new TableEntity(owner, "!invalid"));
        await parents.AddEntityAsync(new TableEntity(owner, single));
        await parents.AddEntityAsync(new TableEntity(owner, shared));
        await parents.AddEntityAsync(new TableEntity(owner, empty));
        await parents.AddEntityAsync(new TableEntity(other, shared));
        await parents.AddEntityAsync(new TableEntity(other, Invoice.BuildRowKey(id + 3)));

        string firstItems = InvoiceItem.BuildPartitionKey(id);
        string sharedItems = InvoiceItem.BuildPartitionKey(id + 1);
        await lines.AddEntityAsync(new TableEntity(firstItems, "9223372036854775807"));
        await lines.AddEntityAsync(new TableEntity(firstItems, "001"));
        await lines.AddEntityAsync(new TableEntity(sharedItems, "1"));
        await lines.AddEntityAsync(new TableEntity(InvoiceItem.BuildPartitionKey(id + 3), "1"));

        ETag otherVersion = (await parents.GetEntityAsync<TableEntity>(other, shared)).Value.ETag;
        ETag lineVersion = (await lines.GetEntityAsync<TableEntity>(sharedItems, "1")).Value.ETag;
        LegacyInvoiceItemBillerSample sample = await LegacyInvoiceItemInventory.ReadBillerSampleAsync(parents, lines,
            biller, maximumRows, CancellationToken.None);

        LegacyInvoiceItemBillerSample expected = new(MaximumInvoiceRows: maximumRows, SampledInvoiceRows: maximumRows,
            HasMoreInvoiceRows: hasMore, NoncanonicalInvoiceKeys: 1, UnverifiedParents: 0, MissingParents: 0,
            SingleParentsRequiringAttribution: singleParents, SharedParentKeys: 1, EmptyLinePartitions: emptyPartitions,
            LineRows: 3, NoncanonicalParentKeys: 0, NoncanonicalLineKeys: 1);
        Assert.AreEqual(expected, sample);
        Assert.AreEqual(otherVersion, (await parents.GetEntityAsync<TableEntity>(other, shared)).Value.ETag);
        Assert.AreEqual(lineVersion, (await lines.GetEntityAsync<TableEntity>(sharedItems, "1")).Value.ETag);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Legacy_biller_sample_retains_raw_counts_when_typed_parent_cannot_be_read(bool invalidIssueTime)
    {
        Guid biller = Guid.NewGuid();
        long id = invalidIssueTime ? long.MaxValue : Invoice.ParseID(DateTimeOffset.UtcNow.AddDays(-1));
        string owner = Invoice.BuildPartitionKey(biller);
        string key = Invoice.BuildRowKey(id);
        TableClient invoices = tableService!.GetTableClient(prefix + nameof(Invoice));
        TableClient lines = tableService.GetTableClient(prefix + nameof(InvoiceItem));
        TableEntity parent = new(owner, key)
        {
            [nameof(Invoice.Tenant)] = invalidIssueTime ? Guid.NewGuid() : "Malformed group"
        };
        await invoices.AddEntityAsync(parent);
        await lines.AddEntityAsync(new TableEntity(InvoiceItem.BuildPartitionKey(id), "1"));
        ETag original = (await invoices.GetEntityAsync<TableEntity>(owner, key)).Value.ETag;

        IServiceProvider services = host!.Services;
        LegacyInvoiceItemAttribution attribution = new(services.GetRequiredService<IRepository<Invoice>>(),
            services.GetRequiredService<IRepository<InvoiceItem>>(), services.GetRequiredService<IRepository<InvoiceRevision>>(),
            services.GetRequiredService<IRepository<InvoiceRevisionPart>>());
        LegacyInvoiceItemBillerSample sample = await LegacyInvoiceItemInventory.ReadBillerSampleAsync(invoices, lines,
            biller, 1, CancellationToken.None, attribution);

        Assert.AreEqual(1, sample.SampledInvoiceRows);
        Assert.AreEqual(1, sample.SingleParentsRequiringAttribution);
        Assert.AreEqual(1L, sample.LineRows);
        Assert.AreEqual(0, sample.MatchingCommittedPreparations);
        Assert.AreEqual(original, (await invoices.GetEntityAsync<TableEntity>(owner, key)).Value.ETag);
    }

    [TestMethod]
    public async Task Legacy_fixture_parent_check_requires_the_observed_version_or_confirmed_absence()
    {
        long id = Invoice.ParseID(new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Guid biller = Guid.NewGuid();
        string owner = Invoice.BuildPartitionKey(biller);
        string invoiceKey = Invoice.BuildRowKey(id);
        TableClient parents = tableService!.GetTableClient(prefix + LegacyInventoryParents);
        await parents.AddEntityAsync(new TableEntity(owner, invoiceKey));
        await parents.AddEntityAsync(new TableEntity(Invoice.BuildPartitionKey(Guid.NewGuid()), Invoice.BuildRowKey(id - 1)));
        TableEntity original = (await parents.GetEntityAsync<TableEntity>(owner, invoiceKey)).Value;

        await RequireParent(original.ETag);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RequireParent(null));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RequireParent(ETag.All));

        original["Change"] = "new parent version";
        await parents.UpdateEntityAsync(original, original.ETag, TableUpdateMode.Merge);
        TableEntity current = (await parents.GetEntityAsync<TableEntity>(owner, invoiceKey)).Value;
        Assert.AreNotEqual(original.ETag, current.ETag);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RequireParent(original.ETag));
        await RequireParent(current.ETag);

        await parents.DeleteEntityAsync(owner, invoiceKey, current.ETag);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RequireParent(current.ETag));
        await RequireParent(null);

        Task RequireParent(ETag? version) =>
            LegacyInvoiceItemInventory.RequireOnlyObservedParentAsync(parents, biller, id, version, CancellationToken.None);
    }

    [TestMethod]
    public async Task Legacy_fixture_parent_check_refuses_a_second_biller_with_the_same_key()
    {
        long id = Invoice.ParseID(new DateTimeOffset(2021, 1, 2, 0, 0, 0, TimeSpan.Zero));
        Guid firstBiller = Guid.NewGuid();
        Guid secondBiller = Guid.NewGuid();
        string first = Invoice.BuildPartitionKey(firstBiller);
        string second = Invoice.BuildPartitionKey(secondBiller);
        string invoiceKey = Invoice.BuildRowKey(id);
        TableClient parents = tableService!.GetTableClient(prefix + LegacyInventoryParents);
        await parents.AddEntityAsync(new TableEntity(second, invoiceKey));
        ETag secondVersion = (await parents.GetEntityAsync<TableEntity>(second, invoiceKey)).Value.ETag;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            LegacyInvoiceItemInventory.RequireOnlyObservedParentAsync(parents, firstBiller, id, null, CancellationToken.None));
        Assert.AreEqual(secondVersion, (await parents.GetEntityAsync<TableEntity>(second, invoiceKey)).Value.ETag);

        await parents.AddEntityAsync(new TableEntity(first, invoiceKey));
        ETag firstVersion = (await parents.GetEntityAsync<TableEntity>(first, invoiceKey)).Value.ETag;

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            LegacyInvoiceItemInventory.RequireOnlyObservedParentAsync(parents, firstBiller, id, firstVersion, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            LegacyInvoiceItemInventory.RequireOnlyObservedParentAsync(parents, secondBiller, id, secondVersion, CancellationToken.None));
        Assert.AreEqual(firstVersion, (await parents.GetEntityAsync<TableEntity>(first, invoiceKey)).Value.ETag);
        Assert.AreEqual(secondVersion, (await parents.GetEntityAsync<TableEntity>(second, invoiceKey)).Value.ETag);
    }
}
