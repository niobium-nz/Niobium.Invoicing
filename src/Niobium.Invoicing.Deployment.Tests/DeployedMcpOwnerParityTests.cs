using System.Net;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private async Task VerifyMcpOwnerParityAsync(Guid first, string firstToken, Guid second, string secondToken,
        Guid group, HttpClient transport)
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        Assert.AreEqual("test.api.invoicing.niobium.co.nz", transport.BaseAddress?.Host);
        Assert.AreEqual(Required("TEST_EXPECTED_COMMIT"), verifiedTestCommit);
        Assert.IsTrue(first != second && first != Guid.Empty && second != Guid.Empty && group == FirstApplication);
        Assert.IsTrue(first != biller && second != biller && first != referenceBiller && second != referenceBiller);

        Guid[] customerIds = [Guid.NewGuid(), Guid.NewGuid()];
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long[] invoiceIds = [Invoice.ParseID(now), Invoice.ParseID(now.AddMilliseconds(-1)), Invoice.ParseID(now.AddMilliseconds(-2))];
        string label = "Synthetic MCP parity " + Guid.NewGuid().ToString("N");
        List<(TableClient Table, string Partition, string Row, string Column, string Marker, Guid? Group, ETag Version)> verifiedRows = [];
        TestContext.WriteLine($"Synthetic parity identities: {first:D}, {second:D}; tag={label}.");
        try
        {
            await VerifyEmptyAsync(firstToken);
            await VerifyEmptyAsync(secondToken);
            await SeedAsync(first, "first", 1000);
            await SeedAsync(second, "second", 2000);
            await VerifyOwnedAsync(firstToken, "first", 1000);
            await VerifyOwnedAsync(secondToken, "second", 2000);
            TestContext.WriteLine("Two independently registered TEST billers read only their own synthetic customers and invoices at shared IDs; empty and multiple-page filtered lists verified.");
        }
        finally
        {
            for (int index = verifiedRows.Count - 1; index >= 0; index--)
            {
                var entry = verifiedRows[index];
                var result = await entry.Table.GetEntityIfExistsAsync<TableEntity>(entry.Partition, entry.Row);
                TableEntity? row = result.HasValue ? result.Value : null;
                Assert.IsNotNull(row, "The confirmed synthetic fixture row became unavailable.");
                Assert.IsTrue(row.PartitionKey == entry.Partition && row.RowKey == entry.Row && ValidETag(row)
                    && row.ETag == entry.Version && row.GetString(entry.Column) == entry.Marker
                    && (!entry.Group.HasValue || row.GetGuid(nameof(Invoice.Tenant)) == entry.Group.Value),
                    "Declining cleanup without the exact parity fixture proof.");
                await RequireRetainedTestReleaseAsync();
                await entry.Table.DeleteEntityAsync(entry.Partition, entry.Row, entry.Version);
                ForgetRawCleanup(entry.Table.Name,entry.Partition,entry.Row,"parity-seed");
                Assert.IsFalse((await entry.Table.GetEntityIfExistsAsync<TableEntity>(entry.Partition, entry.Row)).HasValue);
            }
        }

        string CustomerName(string owner, int number) => $"{label} customer {number + 1} {owner}";
        string InvoiceTerms(string owner, int number) => $"{label} invoice {number + 1} {owner}";

        async Task SeedAsync(Guid owner, string recipient, long amount)
        {
            IRepository<Billee> customers = services.GetRequiredService<IRepository<Billee>>();
            IRepository<Invoice> parents = services.GetRequiredService<IRepository<Invoice>>();
            TableClient ct = tables.GetTableClient(nameof(Billee));
            TableClient it = tables.GetTableClient(nameof(Invoice));
            string cpk = Billee.BuildPartitionKey(owner), ipk = Invoice.BuildPartitionKey(owner);
            Biller party = new()
            {
                PartitionKey = group, RowKey = owner, BusinessName = label, Currency = "NZD",
                Culture = "en-NZ", TimeZone = "Pacific/Auckland",
            };
            Billee[] receipts = new Billee[2];
            for (int index = 0; index < receipts.Length; index++)
            {
                string key = Billee.BuildRowKey(customerIds[index]);
                Assert.IsFalse((await ct.GetEntityIfExistsAsync<TableEntity>(cpk, key)).HasValue);
                Billee customer = new()
                {
                    Biller = owner, ID = customerIds[index], Name = CustomerName(recipient, index),
                    Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland",
                };
                RememberRawCleanup(ct.Name,cpk,key,"parity-seed",false);
                await RequireRetainedTestReleaseAsync();
                await customers.CreateAsync([customer], replaceIfExist: false);
                await TrackAsync(ct, cpk, key, nameof(Billee.Name), customer.Name, null);
                receipts[index] = customer;
            }
            for (int index = 0; index < invoiceIds.Length; index++)
            {
                long id = invoiceIds[index];
                string key = Invoice.BuildRowKey(id);
                Assert.IsFalse((await it.GetEntityIfExistsAsync<TableEntity>(ipk, key)).HasValue);
                Invoice invoice = Invoice.BuildNew(id, party, receipts[index == 1 ? 1 : 0]);
                invoice.Terms = InvoiceTerms(recipient, index);
                invoice.SubtotalCents = amount + index;
                invoice.GrandTotalCents = amount + index;
                // Intentionally only a parent row: never touch the shared legacy line table, send, or enqueue.
                RememberRawCleanup(it.Name,ipk,key,"parity-seed",false);
                await RequireRetainedTestReleaseAsync();
                await parents.CreateAsync([invoice], replaceIfExist: false);
                await TrackAsync(it, ipk, key, nameof(Invoice.Terms), invoice.Terms, group);
            }
        }

        async Task TrackAsync(TableClient table, string partition, string rowKey, string column, string marker, Guid? expectedGroup)
        {
            TableEntity row = (await table.GetEntityAsync<TableEntity>(partition, rowKey)).Value;
            Assert.IsTrue(row.PartitionKey == partition && row.RowKey == rowKey && ValidETag(row) && row.GetString(column) == marker
                && (!expectedGroup.HasValue || row.GetGuid(nameof(Invoice.Tenant)) == expectedGroup.Value));
            verifiedRows.Add((table, partition, rowKey, column, marker, expectedGroup, row.ETag));
            RememberRawCleanup(table.Name,partition,rowKey,"parity-seed",true);
        }

        async Task VerifyEmptyAsync(string token)
        {
            Assert.HasCount(0, await CollectAsync(token, customerList: true));
            Assert.HasCount(0, await CollectAsync(token, customerList: false));
        }

        async Task VerifyOwnedAsync(string token, string owner, long amount)
        {
            List<JsonElement> customers = await CollectAsync(token, customerList: true);
            CollectionAssert.AreEquivalent(customerIds, customers.Select(row => McpBilleeWire.Selected.Field(row, McpBilleeWire.Selected.Id).GetGuid()).ToArray());
            for (int index = 0; index < customerIds.Length; index++)
            {
                Guid id = customerIds[index];
                JsonElement listed = customers.Single(row => McpBilleeWire.Selected.Field(row, McpBilleeWire.Selected.Id).GetGuid() == id);
                Assert.AreEqual(CustomerName(owner, index), listed.GetProperty("name").GetString());
                JsonElement detail = await CallAsync(token, McpBilleeWire.Selected.Get, McpBilleeWire.Selected.Arguments(id));
                Assert.AreEqual(id, McpBilleeWire.Selected.Field(detail, McpBilleeWire.Selected.Id).GetGuid());
                Assert.AreEqual(CustomerName(owner, index), detail.GetProperty("details").GetProperty("name").GetString());
            }
            List<JsonElement> invoices = await CollectAsync(token, customerList: false);
            long[] expected = [invoiceIds[0], invoiceIds[2]];
            CollectionAssert.AreEqual(expected, invoices.Select(row => row.GetProperty("invoiceId").GetInt64()).ToArray());
            for (int position = 0; position < expected.Length; position++)
            {
                int index = position * 2;
                long id = expected[position];
                JsonElement listed = invoices[position];
                Assert.AreEqual(customerIds[0], McpBilleeWire.Selected.Field(listed, McpBilleeWire.Selected.Id).GetGuid());
                Assert.AreEqual(CustomerName(owner, 0), McpBilleeWire.Selected.Field(listed, McpBilleeWire.Selected.Name).GetString());
                Assert.AreEqual(amount + index, listed.GetProperty("grandTotalCents").GetInt64());
                JsonElement detail = await CallAsync(token, "get_invoice", new { invoiceId = id });
                Assert.AreEqual(id, detail.GetProperty("summary").GetProperty("invoiceId").GetInt64());
                Assert.AreEqual(CustomerName(owner, 0), McpBilleeWire.Selected.Field(detail.GetProperty("summary"), McpBilleeWire.Selected.Name).GetString());
                Assert.AreEqual(InvoiceTerms(owner, index), detail.GetProperty("terms").GetString());
                Assert.AreEqual("Unverified", detail.GetProperty("lineStatus").GetString());
            }
        }

        async Task<List<JsonElement>> CollectAsync(string token, bool customerList)
        {
            List<JsonElement> records = [];
            string? next = null;
            HashSet<string> continuations = new(StringComparer.Ordinal);
            for (int page = 0; page < 48; page++)
            {
                JsonElement results = customerList
                    ? await CallAsync(token, McpBilleeWire.Selected.List, new { name = label, limit = 1, cursor = next })
                    : await CallAsync(token, "list_invoices", McpBilleeWire.Selected.Arguments(customerIds[0], ("pageSize", 1), ("continuation", next)));
                JsonElement list = (customerList ? McpBilleeWire.Selected.Field(results, McpBilleeWire.Selected.Permission) : results.GetProperty("invoices"));
                Assert.IsTrue(list.GetArrayLength() <= 1);
                records.AddRange(list.EnumerateArray());
                if (!results.TryGetProperty(customerList ? "nextCursor" : "continuation", out JsonElement cursor)
                    || cursor.ValueKind == JsonValueKind.Null)
                    return records;
                next = cursor.GetString();
                Assert.IsTrue(!String.IsNullOrWhiteSpace(next) && continuations.Add(next));
            }
            throw new InvalidOperationException("Synthetic TEST pagination exceeded its bounded page count.");
        }

        async Task<JsonElement> CallAsync(string token, string name, object arguments)
        {
            string request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
            using HttpResponseMessage response = await McpRequest(request, token, transport: transport);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using JsonDocument document = await McpMessage(response);
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.IsFalse(IsError(result), $"The TEST tool {name} refused its owned parity fixture.");
            return result.GetProperty("structuredContent").Clone();
        }
    }
}
