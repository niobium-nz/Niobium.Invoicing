using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    // Reuse the already registered dedicated TEST application bearer from the
    // operations-page suite. No extra sign-in, grants, sends or live records.
    private async Task VerifyOwnedApplicationQueriesAsync(Guid group, Guid owner, string bearer, HttpClient transport)
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        Assert.AreEqual("test.api.invoicing.niobium.co.nz", transport.BaseAddress?.Host);
        Assert.AreEqual(Required("TEST_EXPECTED_COMMIT"), verifiedTestCommit);
        Assert.IsTrue(owner != Guid.Empty && owner != biller && owner != referenceBiller && group == FirstApplication);
        Guid foreign = Guid.NewGuid(), shared = Guid.NewGuid(), absent = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long sharedInvoice = Invoice.ParseID(now);
        long absentInvoice = Invoice.ParseID(now.AddMilliseconds(-3));
        string marker = "Synthetic owned query " + Guid.NewGuid().ToString("N");
        TableClient recipients = tables.GetTableClient(nameof(Billee));
        TableClient invoices = tables.GetTableClient(nameof(Invoice));
        IRepository<Billee> recipientRepository = services.GetRequiredService<IRepository<Billee>>();
        IRepository<Invoice> invoiceRepository = services.GetRequiredService<IRepository<Invoice>>();
        List<(TableClient Table, string Partition, string Row, string Column, string Marker, ETag Version)> custody = [];
        try
        {
            await SeedAsync(owner, shared, sharedInvoice, "own");
            await SeedAsync(foreign, shared, sharedInvoice, "foreign collision");
            await SeedAsync(foreign, absent, absentInvoice, "foreign only");

            JsonElement page = await ReadAsync("/billees/query", new { name = marker, limit = 100 });
            JsonElement entry = page.GetProperty("billees").EnumerateArray().Single();
            Assert.AreEqual(shared, entry.GetProperty("billeeId").GetGuid());
            Assert.AreEqual(marker + " own", entry.GetProperty("name").GetString());
            Assert.AreEqual("Synthetic address", entry.GetProperty("addressLine1").GetString());
            Assert.AreEqual("synthetic@example.invalid", entry.GetProperty("email").GetString());

            JsonElement recipient = await ReadAsync("/billees/get", new { billeeId = shared });
            Assert.AreEqual(marker + " own", recipient.GetProperty("details").GetProperty("name").GetString());
            Assert.IsFalse(String.IsNullOrWhiteSpace(recipient.GetProperty("version").GetString()));

            JsonElement invoicePage = await ReadAsync("/invoices/query", new { billeeId = shared, pageSize = 50 });
            Assert.AreEqual(sharedInvoice, invoicePage.GetProperty("invoices").EnumerateArray().Single()
                .GetProperty("summary").GetProperty("invoiceId").GetInt64());

            JsonElement application = await ReadAsync("/invoices/get", new { invoiceId = sharedInvoice });
            Assert.AreEqual("en-NZ", application.GetProperty("culture").GetString());
            Assert.AreEqual("Pacific/Auckland", application.GetProperty("timeZone").GetString());
            Assert.AreEqual("NZD", application.GetProperty("taxCurrency").GetString());
            Assert.AreEqual(0L, application.GetProperty("settledCents").GetInt64());
            JsonElement detail = application.GetProperty("details");
            Assert.AreEqual(marker + " own", detail.GetProperty("summary").GetProperty("billeeName").GetString());
            Assert.AreEqual("Unverified", detail.GetProperty("lineStatus").GetString());
            Assert.IsFalse(detail.TryGetProperty("lines", out _));
            Assert.IsFalse(detail.TryGetProperty("htmlView", out _));
            Assert.IsFalse(detail.TryGetProperty("token", out _));
            Assert.IsFalse(detail.TryGetProperty("partitionKey", out _));

            await ExpectAsync("/billees/get", new { billeeId = absent }, HttpStatusCode.NotFound);
            await ExpectAsync("/invoices/get", new { invoiceId = absentInvoice }, HttpStatusCode.NotFound);
            await ExpectAsync("/billees/query", new { billerId = foreign }, HttpStatusCode.BadRequest);
            await ExpectAsync("/invoices/query", new { tenant = group }, HttpStatusCode.BadRequest);
            using HttpResponseMessage anonymous = await transport.PostAsJsonAsync("/invoices/query", new { });
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            TestContext.WriteLine("Normal application bearer: exact owned directory and invoice reads, foreign-only denial, colliding owner isolation, unverified line evidence, invalid owner arguments and no business mutations.");
        }
        finally
        {
            // Rows are create-only, generated by this run, and retained on any
            // ownership/version ambiguity rather than deleting unknown data.
            for (int index = custody.Count - 1; index >= 0; index--)
            {
                var item = custody[index];
                var result = await item.Table.GetEntityIfExistsAsync<TableEntity>(item.Partition, item.Row);
                Assert.IsTrue(result.HasValue);
                TableEntity row = result.Value!;
                Assert.IsTrue(row.PartitionKey == item.Partition && row.RowKey == item.Row
                    && row.ETag == item.Version && ValidETag(row) && row.GetString(item.Column) == item.Marker);
                await item.Table.DeleteEntityAsync(item.Partition, item.Row, item.Version);
                Assert.IsFalse((await item.Table.GetEntityIfExistsAsync<TableEntity>(item.Partition, item.Row)).HasValue);
            }
        }

        async Task SeedAsync(Guid billerId, Guid billeeId, long invoiceId, string suffix)
        {
            string name = marker + " " + suffix;
            string recipientPartition = Billee.BuildPartitionKey(billerId);
            string recipientRow = Billee.BuildRowKey(billeeId);
            string parentPartition = Invoice.BuildPartitionKey(billerId);
            string parentRow = Invoice.BuildRowKey(invoiceId);
            Assert.IsFalse((await recipients.GetEntityIfExistsAsync<TableEntity>(recipientPartition, recipientRow)).HasValue);
            Assert.IsFalse((await invoices.GetEntityIfExistsAsync<TableEntity>(parentPartition, parentRow)).HasValue);
            Billee recipient = new()
            {
                Biller = billerId, ID = billeeId, Name = name, Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland",
                Email = "synthetic@example.invalid", AddressLine1 = "Synthetic address",
            };
            await recipientRepository.CreateAsync([recipient], replaceIfExist: false);
            await TrackAsync(recipients, recipientPartition, recipientRow, nameof(Billee.Name), name);
            Biller issuer = new()
            {
                PartitionKey = group, RowKey = billerId, BusinessName = marker,
                Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland",
            };
            Invoice invoice = Invoice.BuildNew(invoiceId, issuer, recipient);
            invoice.Terms = name;
            invoice.SubtotalCents = 100;
            invoice.GrandTotalCents = 100;
            // Parent only, with no historical line evidence. Never send or
            // read an ambiguous shared item partition for this test fixture.
            await invoiceRepository.CreateAsync([invoice], replaceIfExist: false);
            await TrackAsync(invoices, parentPartition, parentRow, nameof(Invoice.Terms), name);
        }

        async Task TrackAsync(TableClient table, string partition, string rowKey, string column, string value)
        {
            TableEntity row = (await table.GetEntityAsync<TableEntity>(partition, rowKey)).Value;
            Assert.IsTrue(row.PartitionKey == partition && row.RowKey == rowKey && ValidETag(row) && row.GetString(column) == value);
            custody.Add((table, partition, rowKey, column, value, row.ETag));
        }

        async Task<JsonElement> ReadAsync(string route, object input)
        {
            using HttpResponseMessage response = await SendAsync(route, input);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            return document.RootElement.Clone();
        }

        async Task ExpectAsync(string route, object input, HttpStatusCode status)
        {
            using HttpResponseMessage response = await SendAsync(route, input);
            Assert.AreEqual(status, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        }

        async Task<HttpResponseMessage> SendAsync(string route, object input)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, route) { Content = JsonContent.Create(input) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await transport.SendAsync(request);
        }
    }
}
