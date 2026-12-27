using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Billees;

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
        Exception? primaryFailure = null;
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
            await VerifyNormalBilleeCommandsAsync();
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            try
            {
                // Validate the entire acknowledged seed set before any cleanup,
                // retaining it on unexpected version, invoice identity or state.
                await RequireReadOnlySeedsAsync();
                for (int index = custody.Count - 1; index >= 0; index--)
                {
                    var item = custody[index];
                    await RequireSeedAsync(item);
                    await RequireRetainedTestReleaseAsync();
                    Response removed = await item.Table.DeleteEntityAsync(item.Partition, item.Row, item.Version);
                    Assert.AreEqual((int)HttpStatusCode.NoContent, removed.Status);
                    Assert.IsFalse((await item.Table.GetEntityIfExistsAsync<TableEntity>(item.Partition, item.Row)).HasValue);
                    ForgetRawCleanup(item.Table.Name,item.Partition,item.Row,"owned-query-seed");
                }
            }
            catch (Exception cleanupFailure) when (primaryFailure != null)
            {
                throw new AggregateException("The original synthetic owned-query/command acceptance and its conditional seed cleanup failed.",
                    primaryFailure, cleanupFailure);
            }
        }

        async Task RequireSeedAsync((TableClient Table, string Partition, string Row, string Column, string Marker, ETag Version) item)
        {
            var result = await item.Table.GetEntityIfExistsAsync<TableEntity>(item.Partition, item.Row);
            Assert.IsTrue(result.HasValue);
            TableEntity row = result.Value!;
            Assert.IsTrue(row.PartitionKey == item.Partition && row.RowKey == item.Row
                && row.ETag == item.Version && ValidETag(row) && row.GetString(item.Column) == item.Marker);
        }

        async Task RequireReadOnlySeedsAsync()
        {
            foreach (var item in custody)
                await RequireSeedAsync(item);
            foreach (Guid syntheticOwner in new[] { owner, foreign })
            {
                string selectedPartition = Invoice.BuildPartitionKey(syntheticOwner);
                var expected = custody.Where(item => ReferenceEquals(item.Table, invoices) && item.Partition == selectedPartition)
                    .Select(item => (item.Row, item.Version)).OrderBy(item => item.Row, StringComparer.Ordinal).ToArray();
                List<(string Row, ETag Version)> observed = [];
                await foreach (TableEntity row in invoices.QueryAsync<TableEntity>(
                    TableClient.CreateQueryFilter($"PartitionKey eq {selectedPartition}"), maxPerPage: 4))
                {
                    Assert.IsTrue(row.PartitionKey == selectedPartition && ValidETag(row) && observed.Count < expected.Length,
                        "Unexpected invoice in the dedicated synthetic owner partition; retain evidence.");
                    observed.Add((row.RowKey, row.ETag));
                }
                CollectionAssert.AreEqual(expected, observed.OrderBy(item => item.Row, StringComparer.Ordinal).ToArray(),
                    "Expected complete synthetic invoice identities and versions, not just the record count.");
            }
        }

        async Task VerifyNormalBilleeCommandsAsync()
        {
            // A distinct create-only directory fixture under the already registered
            // synthetic ordinary application subject. No new token/grant or invoice.
            Guid id = Guid.NewGuid();
            string partition = Billee.BuildPartitionKey(owner), key = Billee.BuildRowKey(id);
            string unique = "Synthetic owned command " + id.ToString("N");
            var initial = new BilleeDetails(unique + " first", "NZD", "en-NZ", "Pacific/Auckland",
                Email: "first@example.invalid", AddressLine2: "Synthetic extra address");
            var updated = initial with { Name = unique + " updated", Email = null, AddressLine2 = null };
            TableClient disablements = tables.GetTableClient(CustomerDisablementTable);
            Assert.IsFalse((await recipients.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            Assert.IsFalse((await disablements.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            TableEntity foreignBefore = (await recipients.GetEntityAsync<TableEntity>(
                Billee.BuildPartitionKey(foreign), Billee.BuildRowKey(absent))).Value;
            Assert.IsTrue(ValidETag(foreignBefore));
            await RequireReadOnlySeedsAsync();

            // Do not claim this record for cleanup unless the entire synthetic
            // command sequence, exact versions, and owned readback completed.
            // Any uncertain command result exits without another mutation.
            RememberRawCleanup(recipients.Name,partition,key,"owned-billee-command",false);
            JsonElement created = await ReadAsync("/billees/create", new BilleeCreateRequest(id, initial));
            string version = Receipt(created, disabled: false);
            TableEntity createdRow = (await recipients.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(ValidETag(createdRow) && createdRow.ETag.ToString() == version
                && createdRow.GetString(nameof(Billee.Name)) == initial.Name
                && createdRow.GetString(nameof(Billee.AddressLine2)) == initial.AddressLine2);
            Assert.AreEqual(version, Receipt(await ReadAsync("/billees/create",
                new BilleeCreateRequest(id, initial)), disabled: false));
            Assert.AreEqual(createdRow.ETag, (await recipients.GetEntityAsync<TableEntity>(partition, key)).Value.ETag);
            await ExpectAsync("/billees/create", new BilleeCreateRequest(id, updated), HttpStatusCode.Conflict);
            await ExpectAsync("/billees/update", new BilleeUpdateRequest(absent, version, updated), HttpStatusCode.NotFound);
            await ExpectAsync("/billees/disable", new BilleeDisableRequest(absent, version), HttpStatusCode.NotFound);
            Assert.AreEqual(foreignBefore.ETag, (await recipients.GetEntityAsync<TableEntity>(
                foreignBefore.PartitionKey, foreignBefore.RowKey)).Value.ETag);

            JsonElement changed = await ReadAsync("/billees/update", new BilleeUpdateRequest(id, version, updated));
            string changedVersion = Receipt(changed, disabled: false);
            Assert.AreNotEqual(version, changedVersion);
            TableEntity changedRow = (await recipients.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(ValidETag(changedRow) && changedRow.ETag.ToString() == changedVersion
                && changedRow.GetString(nameof(Billee.Name)) == updated.Name
                && changedRow.GetString(nameof(Billee.Email)) == null
                && changedRow.GetString(nameof(Billee.AddressLine2)) == null);
            JsonElement record = await ReadAsync("/billees/get", new { billeeId = id });
            Assert.AreEqual(updated.Name, record.GetProperty("details").GetProperty("name").GetString());
            Assert.AreEqual(changedVersion, record.GetProperty("version").GetString());
            await ExpectAsync("/billees/update", new BilleeUpdateRequest(id, version, initial), HttpStatusCode.Conflict);
            await ExpectAsync("/billees/disable", new BilleeDisableRequest(id, version), HttpStatusCode.Conflict);
            Assert.AreEqual(changedRow.ETag, (await recipients.GetEntityAsync<TableEntity>(partition, key)).Value.ETag);

            RememberRawCleanup(disablements.Name,partition,key,"owned-billee-command",false);
            JsonElement disabled = await ReadAsync("/billees/disable", new BilleeDisableRequest(id, changedVersion));
            Assert.AreEqual(changedVersion, Receipt(disabled, disabled: true));
            DateTimeOffset at = disabled.GetProperty("disabledAt").GetDateTimeOffset();
            TableEntity disabledRow = (await recipients.GetEntityAsync<TableEntity>(partition, key)).Value;
            TableEntity disabledMarker = (await disablements.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(ValidETag(disabledRow) && disabledRow.ETag != changedRow.ETag
                && disabledRow.GetString(nameof(Billee.Name)) == updated.Name
                && disabledRow.GetDateTimeOffset("DisabledAt") == at);
            Assert.IsTrue(ValidETag(disabledMarker) && disabledMarker.GetGuid("ManagementGroup") == group
                && disabledMarker.PartitionKey == partition && disabledMarker.RowKey == key
                && disabledMarker.GetGuid("Actor") == owner && disabledMarker.GetDateTimeOffset("DisabledAt") == at
                && disabledMarker.GetString(McpBilleeWire.Selected.DisablementVersion) == changedVersion);
            JsonElement exactRetry = await ReadAsync("/billees/disable", new BilleeDisableRequest(id, changedVersion));
            Assert.AreEqual(changedVersion, Receipt(exactRetry, disabled: true));
            Assert.AreEqual(at, exactRetry.GetProperty("disabledAt").GetDateTimeOffset());
            await ExpectAsync("/billees/update", new BilleeUpdateRequest(id, changedVersion, initial), HttpStatusCode.Conflict);
            record = await ReadAsync("/billees/get", new { billeeId = id });
            Assert.AreEqual(at, record.GetProperty("disabledAt").GetDateTimeOffset());
            JsonElement active = await ReadAsync("/billees/query", new { name = unique, limit = 100 });
            Assert.AreEqual(0, active.GetProperty("billees").GetArrayLength());
            await RequireReadOnlySeedsAsync();
            Assert.AreEqual(foreignBefore.ETag, (await recipients.GetEntityAsync<TableEntity>(
                foreignBefore.PartitionKey, foreignBefore.RowKey)).Value.ETag);

            // Exact acknowledged synthetic row and marker only, using the same
            // stored versions that were observed after the accepted disable.
            TableEntity final = (await recipients.GetEntityAsync<TableEntity>(partition, key)).Value;
            TableEntity marker = (await disablements.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(final.ETag == disabledRow.ETag && marker.ETag == disabledMarker.ETag
                && final.GetString(nameof(Billee.Name)) == updated.Name
                && marker.GetGuid("ManagementGroup") == group && marker.GetGuid("Actor") == owner);
            await RequireReadOnlySeedsAsync();
            RememberRawCleanup(recipients.Name,partition,key,"owned-billee-command",true);
            RememberRawCleanup(disablements.Name,partition,key,"owned-billee-command",true);
            await RequireRetainedTestReleaseAsync();
            Response removedBillee = await recipients.DeleteEntityAsync(partition, key, disabledRow.ETag);
            Assert.AreEqual((int)HttpStatusCode.NoContent, removedBillee.Status);
            Assert.IsFalse((await recipients.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            // Never erase the durable disablement stop after an ambiguous
            // profile removal or if any exact accepted evidence has changed.
            await RequireReadOnlySeedsAsync();
            Assert.IsFalse((await recipients.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            TableEntity stillDisabled = (await disablements.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(stillDisabled.ETag == disabledMarker.ETag && ValidETag(stillDisabled)
                && stillDisabled.PartitionKey == partition && stillDisabled.RowKey == key
                && stillDisabled.GetGuid("ManagementGroup") == group && stillDisabled.GetGuid("Actor") == owner
                && stillDisabled.GetDateTimeOffset("DisabledAt") == at
                && stillDisabled.GetString(McpBilleeWire.Selected.DisablementVersion) == changedVersion);
            await RequireRetainedTestReleaseAsync();
            Response removedMarker = await disablements.DeleteEntityAsync(partition, key, disabledMarker.ETag);
            Assert.AreEqual((int)HttpStatusCode.NoContent, removedMarker.Status);
            ForgetRawCleanup(recipients.Name,partition,key,"owned-billee-command");
            ForgetRawCleanup(disablements.Name,partition,key,"owned-billee-command");
            Assert.IsFalse((await recipients.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            Assert.IsFalse((await disablements.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            await RequireReadOnlySeedsAsync();
            TestContext.WriteLine("Normal owned Billee commands: create and exact retry, conditional update/disable, stale and foreign refusal, durable marker, no additional invoice and exact synthetic cleanup.");

            string Receipt(JsonElement value, bool disabled)
            {
                Assert.AreEqual(id, value.GetProperty("billeeId").GetGuid());
                bool hasDate = value.TryGetProperty("disabledAt", out JsonElement date) && date.ValueKind != JsonValueKind.Null;
                Assert.AreEqual(disabled, hasDate);
                foreach (JsonProperty property in value.EnumerateObject())
                    Assert.IsTrue(property.Name is "billeeId" or "version" or "disabledAt");
                string? result = value.GetProperty("version").GetString();
                Assert.IsFalse(String.IsNullOrWhiteSpace(result) || result == "*");
                return result!;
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
            RememberRawCleanup(recipients.Name,recipientPartition,recipientRow,"owned-query-seed",false);
            await RequireRetainedTestReleaseAsync();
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
            RememberRawCleanup(invoices.Name,parentPartition,parentRow,"owned-query-seed",false);
            await RequireRetainedTestReleaseAsync();
            await invoiceRepository.CreateAsync([invoice], replaceIfExist: false);
            await TrackAsync(invoices, parentPartition, parentRow, nameof(Invoice.Terms), name);
        }

        async Task TrackAsync(TableClient table, string partition, string rowKey, string column, string value)
        {
            TableEntity row = (await table.GetEntityAsync<TableEntity>(partition, rowKey)).Value;
            Assert.IsTrue(row.PartitionKey == partition && row.RowKey == rowKey && ValidETag(row) && row.GetString(column) == value);
            custody.Add((table, partition, rowKey, column, value, row.ETag));
            RememberRawCleanup(table.Name,partition,rowKey,"owned-query-seed",true);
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
            await RequireRetainedTestReleaseAsync();
            using HttpRequestMessage request = new(HttpMethod.Post, route) { Content = JsonContent.Create(input) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await transport.SendAsync(request);
        }
    }
}
