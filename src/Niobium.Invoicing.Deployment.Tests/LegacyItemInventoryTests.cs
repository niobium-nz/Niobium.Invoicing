using System.Text.Json;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_legacy_item_inventory_reports_the_reference_partition()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        LegacyInvoiceItemInventory inventory = await LegacyInvoiceItemInventory.ReadAsync(
            tables.GetTableClient(nameof(Invoice)), tables.GetTableClient(nameof(InvoiceItem)), referenceInvoice, deadline.Token);
        Assert.IsTrue(inventory.ParentRows >= 1, "The inventory must see the configured reference invoice.");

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
        });
        await File.WriteAllTextAsync(Path.Combine(directory, "test-legacy-item-inventory.json"), report, deadline.Token);
    }
}
