using Azure;
using Azure.Data.Tables;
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
}
