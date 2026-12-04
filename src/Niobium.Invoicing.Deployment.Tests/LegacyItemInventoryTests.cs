using System.Text.Json;
using Azure.Data.Tables;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_legacy_item_inventory_reports_the_reference_partition()
    {
        const int maximumInvoiceRows = 16;
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));
        TableClient invoices = tables.GetTableClient(nameof(Invoice));
        TableClient lines = tables.GetTableClient(nameof(InvoiceItem));
        LegacyInvoiceItemInventory inventory = await LegacyInvoiceItemInventory.ReadAsync(invoices, lines,
            referenceInvoice, deadline.Token);
        Assert.IsTrue(inventory.ParentRows >= 1, "The inventory must see the configured reference invoice.");
        LegacyInvoiceItemBillerSample sample = await LegacyInvoiceItemInventory.ReadBillerSampleAsync(invoices, lines,
            referenceBiller, maximumInvoiceRows, deadline.Token);
        Assert.IsTrue(sample.SampledInvoiceRows > 0, "The inventory must see the configured reference biller's partition.");

        string root = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
        string directory = Path.Combine(root, "artifacts", "deployed");
        Directory.CreateDirectory(directory);
        string report = JsonSerializer.Serialize(new
        {
            schema = 1,
            environment = "test",
            commit = verifiedTestCommit,
            parentEvidence = inventory.ParentEvidence.ToString(),
            parentRows = inventory.ParentRows,
            lineRows = inventory.LineRows,
            noncanonicalParentKeys = inventory.NoncanonicalParentKeys,
            noncanonicalLineKeys = inventory.NoncanonicalLineKeys,
            billerSample = sample,
        }, JsonSerializerOptions.Web);
        await File.WriteAllTextAsync(Path.Combine(directory, "test-legacy-item-inventory.json"), report, deadline.Token);
    }
}
