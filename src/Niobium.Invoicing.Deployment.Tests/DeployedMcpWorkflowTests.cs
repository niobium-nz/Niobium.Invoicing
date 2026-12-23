using System.Net;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private const string WorkflowOperationsTable = "InvoiceIssueOperation";
    private const string WorkflowOperationProperty = "McpIssueOperation";

    // Invoked only by the trusted interactive TEST runner with a new Identity fixture.
    // A subset configuration still verifies its granted tools. These business checks
    // exercise every available segment and the complete journey when all three are granted.
    private async Task VerifyMcpWorkflowAsync(Guid owner, Guid group, string baseline, IReadOnlyDictionary<string, string> grants,
        HttpClient transport)
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        Assert.AreEqual("test.api.invoicing.niobium.co.nz", transport.BaseAddress?.Host);
        Assert.AreEqual(Required("TEST_EXPECTED_COMMIT"), verifiedTestCommit);
        Assert.IsTrue(owner != Guid.Empty && owner != biller && owner != referenceBiller && group == FirstApplication);

        grants.TryGetValue("directory", out string? directory);
        grants.TryGetValue("customers", out string? management);
        grants.TryGetValue("issue", out string? issue);

        Guid id = Guid.NewGuid(), operation = Guid.NewGuid();
        string billerPartition = Invoice.BuildPartitionKey(owner);
        string customerPartition = Billee.BuildPartitionKey(owner);
        string customerRow = Billee.BuildRowKey(id);
        string originalName = "Fixture " + id.ToString("N");
        string initialName = originalName + " initial";
        string revisedName = originalName + " invoice";
        string subsequentName = originalName + " current";
        const string subject = "Synthetic MCP acceptance";
        const string terms = "Synthetic payment terms";
        const string payment = "Synthetic payment instructions; do not pay.";
        const string city = "Auckland";
        const long unitPrice = 1234;
        const int quantity = 2;
        DateTimeOffset dueBy = new(DateTimeOffset.UtcNow.Date.AddDays(14), TimeSpan.Zero);
        TableClient customerTable = tables.GetTableClient(nameof(Billee));
        TableClient parentTable = tables.GetTableClient(nameof(Invoice));
        TableClient operationTable = tables.GetTableClient(WorkflowOperationsTable);
        bool uncertainMutation = false;
        bool mayRemoveCustomer = false;
        bool checkedIssue = false;
        long? issuedId = null;

        TestContext.WriteLine($"Synthetic MCP case: owner={owner:D} customer={id:D} operation={operation:D}.");
        try
        {
            Assert.IsFalse((await customerTable.GetEntityIfExistsAsync<TableEntity>(customerPartition, customerRow)).HasValue);
            if (management != null)
            {
                object request = new { customerId = id, details = Details(initialName) };
                await ExpectDenied(baseline, "create_customer", request);
                JsonElement created = await Mutate(management, "create_customer", request);
                VerifyCustomer(created, initialName);
                string firstVersion = CustomerVersion(created);
                mayRemoveCustomer = true;

                JsonElement same = await Mutate(management, "create_customer", request);
                Assert.AreEqual(firstVersion, CustomerVersion(same), "An exact create retry must not write the customer again.");
                if (directory != null)
                {
                    JsonElement found = await Call(directory, "get_customer", new { customerId = id });
                    VerifyCustomer(found, initialName);
                    await CheckDirectory(directory, initialName, disabled: false, expected: true);
                }

                JsonElement updated = await Mutate(management, "update_customer",
                    new { customerId = id, version = firstVersion, details = Details(revisedName) });
                VerifyCustomer(updated, revisedName);
                Assert.AreNotEqual(firstVersion, CustomerVersion(updated));
                await ExpectDenied(management, "update_customer",
                    new { customerId = id, version = firstVersion, details = Details(subsequentName) });
            }
            else if (directory != null)
            {
                // No management grant: prepare only this fresh owned test record using the TEST Table fixture.
                var repo = services.GetRequiredService<IRepository<Billee>>();
                Billee seed = new()
                {
                    Biller = owner, ID = id, Name = revisedName, City = city, Currency = "NZD",
                    Culture = "en-NZ", TimeZone = "Pacific/Auckland", Country = "NZ",
                };
                uncertainMutation = true;
                await repo.CreateAsync([seed], replaceIfExist: false);
                uncertainMutation = false;
                mayRemoveCustomer = true;
            }

            var input = new
            {
                customerId = id, dueBy, terms, paymentInstructions = payment,
                lines = new[] { new { subject, unitPriceCents = unitPrice, quantity } },
            };
            JsonElement ownedBefore = default;
            object? issueRequest = null;
            if (directory != null)
            {
                JsonElement found = await Call(directory, "get_customer", new { customerId = id });
                VerifyCustomer(found, revisedName);
                await CheckDirectory(directory, revisedName, disabled: false, expected: true);
                await ExpectDenied(baseline, "list_customers", new { name = originalName });
                int initialParents = await CountOwnInvoices(parentTable, billerPartition);
                JsonElement preview = await Call(directory, "preview_invoice_issue", new { input });
                Assert.AreEqual(id, preview.GetProperty("customerId").GetGuid());
                Assert.AreEqual(revisedName, preview.GetProperty("customerName").GetString());
                Assert.AreEqual("NZD", preview.GetProperty("currency").GetString());
                Assert.AreEqual(unitPrice * quantity, preview.GetProperty("subtotalCents").GetInt64());
                long tax = preview.GetProperty("taxCents").GetInt64();
                Assert.AreEqual(unitPrice * quantity + tax, preview.GetProperty("grandTotalCents").GetInt64());
                Assert.AreEqual(dueBy, preview.GetProperty("dueBy").GetDateTimeOffset());
                Assert.AreEqual(initialParents, await CountOwnInvoices(parentTable, billerPartition), "A preview cannot persist an invoice.");

                issueRequest = new
                {
                    operationId = operation, input, reviewedDueBy = preview.GetProperty("dueBy").GetDateTimeOffset(),
                    reviewRevision = preview.GetProperty("reviewRevision").GetString(),
                };
                await ExpectDenied(directory, "issue_invoice", issueRequest);

                if (issue != null)
                {
                    checkedIssue = true;
                    JsonElement receipt = await Mutate(issue, "issue_invoice", issueRequest);
                    issuedId = receipt.GetProperty("invoiceId").GetInt64();
                    Assert.IsTrue(issuedId > 0);
                    Assert.IsTrue(JsonElement.DeepEquals(preview, receipt.GetProperty("quote")));
                    JsonElement retry = await Mutate(issue, "issue_invoice", issueRequest);
                    Assert.IsTrue(JsonElement.DeepEquals(receipt, retry), "Exact issue retry must return the same invoice and totals.");
                    Assert.AreEqual(initialParents + 1, await CountOwnInvoices(parentTable, billerPartition),
                        "Issuance and exact retry must create only one parent invoice.");

                    TableEntity parent = await Read(issuedId.Value, owner);
                    Assert.AreEqual(operation.ToString("D"), parent.GetString(WorkflowOperationProperty));
                    Assert.AreEqual(group, parent.GetGuid(nameof(Invoice.Tenant)));
                    Assert.AreEqual(id, parent.GetGuid(nameof(Invoice.Billee)));
                    Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(parent), "An issued invoice must be prepared but not frozen for notification.");
                    Assert.IsNull(parent.GetDateTimeOffset(nameof(Invoice.Delivered)));
                    Assert.IsTrue(String.IsNullOrEmpty(parent.GetString(nameof(Invoice.Token)))
                        && String.IsNullOrEmpty(parent.GetString(nameof(Invoice.RecipientEmail))));
                    await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
                        parent.PartitionKey, parent.RowKey);
                    var status = await Call(baseline, "get_invoice_status", new { invoiceId = issuedId });
                    Assert.IsFalse(status.GetProperty("cancelled").GetBoolean());

                    await CheckInvoiceDirectory(directory, id, issuedId.Value);
                    ownedBefore = await Call(directory, "get_invoice", new { invoiceId = issuedId });
                    JsonElement summary = ownedBefore.GetProperty("summary");
                    Assert.AreEqual(id, summary.GetProperty("customerId").GetGuid());
                    Assert.AreEqual(revisedName, summary.GetProperty("customerName").GetString());
                    Assert.AreEqual(unitPrice * quantity + tax, summary.GetProperty("grandTotalCents").GetInt64());
                    Assert.AreEqual(terms, ownedBefore.GetProperty("terms").GetString());
                    Assert.AreEqual(payment, ownedBefore.GetProperty("paymentInstructions").GetString());
                    Assert.AreEqual(dueBy, ownedBefore.GetProperty("dueBy").GetDateTimeOffset());
                    Assert.AreEqual("Verified", ownedBefore.GetProperty("lineStatus").GetString());
                    JsonElement line = ownedBefore.GetProperty("lines").EnumerateArray().Single();
                    Assert.AreEqual(subject, line.GetProperty("subject").GetString());
                    Assert.AreEqual(unitPrice, line.GetProperty("unitPriceCents").GetInt64());
                    Assert.AreEqual(quantity, line.GetProperty("quantity").GetInt32());
                    Assert.AreEqual(unitPrice * quantity, line.GetProperty("lineTotalCents").GetInt64());
                    await ExpectDenied(baseline, "get_invoice", new { invoiceId = issuedId });
                }
            }

            if (management != null)
            {
                var row = (await customerTable.GetEntityAsync<TableEntity>(customerPartition, customerRow)).Value;
                JsonElement updated = await Mutate(management, "update_customer",
                    new { customerId = id, version = row.ETag.ToString(), details = Details(subsequentName) });
                VerifyCustomer(updated, subsequentName);
                JsonElement finalQuote = directory != null && issue != null
                    ? await Call(directory, "preview_invoice_issue", new { input }) : default;
                JsonElement disabled = await Mutate(management, "disable_customer", new { customerId = id, version = CustomerVersion(updated) });
                Assert.AreEqual(id, disabled.GetProperty("customerId").GetGuid());
                Assert.IsTrue(disabled.GetProperty("disabledAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow.AddMinutes(1));
                if (directory != null)
                {
                    await CheckDirectory(directory, subsequentName, disabled: false, expected: false);
                    await CheckDirectory(directory, subsequentName, disabled: true, expected: true);
                    await ExpectDenied(directory, "preview_invoice_issue", new { input });
                    if (issue != null)
                    {
                        Guid blockedOperation = Guid.NewGuid();
                        int beforeNewIssue = await CountOwnInvoices(parentTable, billerPartition);
                        await ExpectDenied(issue, "issue_invoice", new
                        {
                            operationId = blockedOperation, input, reviewedDueBy = finalQuote.GetProperty("dueBy").GetDateTimeOffset(),
                            reviewRevision = finalQuote.GetProperty("reviewRevision").GetString(),
                        });
                        Assert.AreEqual(beforeNewIssue, await CountOwnInvoices(parentTable, billerPartition));
                        Assert.IsFalse((await operationTable.GetEntityIfExistsAsync<TableEntity>(
                            owner.ToString("D"), blockedOperation.ToString("D"))).HasValue);
                    }
                    if (issuedId.HasValue)
                    {
                        JsonElement unchanged = await Call(directory, "get_invoice", new { invoiceId = issuedId });
                        Assert.IsTrue(JsonElement.DeepEquals(ownedBefore, unchanged),
                            "Editing and disabling the customer must not rewrite the committed invoice snapshot.");
                        await CheckInvoiceDirectory(directory, id, issuedId.Value);
                        int beforeRetry = await CountOwnInvoices(parentTable, billerPartition);
                        JsonElement retry = await Mutate(issue!, "issue_invoice", issueRequest!);
                        Assert.AreEqual(issuedId.Value, retry.GetProperty("invoiceId").GetInt64());
                        Assert.AreEqual(beforeRetry, await CountOwnInvoices(parentTable, billerPartition));
                    }
                }
            }

            TestContext.WriteLine(issuedId.HasValue
                ? "Synthetic scoped MCP preview, persisted issue without notification, exact retry, browsing and available customer transitions verified."
                : "Synthetic scoped MCP customer and preview operations verified where the configured grants permit them.");
            if (issue != null && directory == null)
                TestContext.WriteLine("Issuance business proof requires directory permission to obtain a reviewed quote; the issue grant and its discovery were verified.");
        }
        finally
        {
            // An uncertain HTTP/storage result may still commit: retain only these synthetic IDs for diagnosis.
            if (uncertainMutation)
                TestContext.WriteLine($"Retained uncertain synthetic MCP fixture: owner={owner:D} customer={id:D} operation={operation:D}.");
            else
                await RemoveOwnWorkflowFixtureAsync(owner, group, id, operation, subject, checkedIssue, issuedId, mayRemoveCustomer,
                    customerTable, operationTable, parentTable);
        }

        object Details(string name) => new { name, currency = "NZD", culture = "en-NZ", timeZone = "Pacific/Auckland", city, country = "NZ" };

        void VerifyCustomer(JsonElement record, string name)
        {
            Assert.AreEqual(id, record.GetProperty("customerId").GetGuid());
            Assert.AreEqual(name, record.GetProperty("details").GetProperty("name").GetString());
            Assert.AreEqual("NZD", record.GetProperty("details").GetProperty("currency").GetString());
        }

        async Task CheckDirectory(string token, string name, bool disabled, bool expected)
        {
            string? cursor = null;
            int count = 0;
            for (int page = 0; page < 32; page++)
            {
                JsonElement result = await Call(token, "list_customers", new { name, limit = 1, cursor, includeDisabled = disabled });
                foreach (JsonElement entry in result.GetProperty("customers").EnumerateArray())
                {
                    Assert.AreEqual(id, entry.GetProperty("customerId").GetGuid());
                    Assert.AreEqual(name, entry.GetProperty("name").GetString());
                    Assert.AreEqual(disabled, entry.GetProperty("disabled").GetBoolean());
                    count++;
                }
                if (!result.TryGetProperty("nextCursor", out JsonElement next) || next.ValueKind == JsonValueKind.Null)
                {
                    Assert.AreEqual(expected ? 1 : 0, count);
                    return;
                }
                cursor = next.GetString();
                Assert.IsFalse(String.IsNullOrEmpty(cursor));
            }
            Assert.Fail("Synthetic customer pagination did not terminate.");
        }

        async Task CheckInvoiceDirectory(string token, Guid customerId, long invoiceId)
        {
            string? continuation = null;
            int count = 0;
            for (int page = 0; page < 32; page++)
            {
                JsonElement result = await Call(token, "list_invoices", new { customerId, pageSize = 1, continuation });
                foreach (JsonElement entry in result.GetProperty("invoices").EnumerateArray())
                {
                    Assert.AreEqual(invoiceId, entry.GetProperty("invoiceId").GetInt64());
                    Assert.AreEqual(customerId, entry.GetProperty("customerId").GetGuid());
                    count++;
                }
                if (!result.TryGetProperty("continuation", out JsonElement next) || next.ValueKind == JsonValueKind.Null)
                {
                    Assert.AreEqual(1, count);
                    return;
                }
                continuation = next.GetString();
                Assert.IsFalse(String.IsNullOrEmpty(continuation));
            }
            Assert.Fail("Synthetic invoice pagination did not terminate.");
        }

        async Task<JsonElement> Call(string token, string name, object arguments)
        {
            JsonElement result = await RequestTool(token, name, arguments);
            Assert.IsFalse(IsError(result), $"The TEST tool {name} refused its owned fixture.");
            return result.GetProperty("structuredContent");
        }

        async Task<JsonElement> Mutate(string token, string name, object arguments)
        {
            uncertainMutation = true;
            JsonElement result = await Call(token, name, arguments);
            uncertainMutation = false;
            return result;
        }

        async Task ExpectDenied(string token, string name, object arguments)
        {
            uncertainMutation = true;
            JsonElement rejected = await RequestTool(token, name, arguments);
            Assert.IsTrue(IsError(rejected), $"The TEST tool {name} unexpectedly allowed a denied operation.");
            Assert.IsFalse(rejected.TryGetProperty("structuredContent", out _));
            uncertainMutation = false;
        }

        async Task<JsonElement> RequestTool(string token, string name, object arguments)
        {
            string request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
            using HttpResponseMessage response = await McpRequest(request, token, transport: transport);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"Unexpected TEST HTTP status from {name}.");
            using JsonDocument body = await McpMessage(response);
            return body.RootElement.GetProperty("result").Clone();
        }
    }

    private static string CustomerVersion(JsonElement record)
        => record.GetProperty("version").GetString() ?? throw new InvalidOperationException("No conditional customer version.");

    private static bool IsError(JsonElement result)
        => result.TryGetProperty("isError", out JsonElement error) && error.GetBoolean();

    private static async Task<int> CountOwnInvoices(TableClient table, string partition)
    {
        int count = 0;
        await foreach (TableEntity _ in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {partition}"),
            select: ["PartitionKey", "RowKey"]))
        {
            count++;
            Assert.IsTrue(count <= 32, "Fresh synthetic biller unexpectedly has many stored invoices.");
        }
        return count;
    }

    private static async Task RemoveOwnWorkflowFixtureAsync(Guid owner, Guid group, Guid customerId, Guid operationId, string subject,
        bool checkedIssue, long? issuedId, bool mayRemoveCustomer, TableClient customerTable, TableClient operationTable, TableClient parentTable)
    {
        if (checkedIssue)
        {
            string partition = owner.ToString("D"), key = operationId.ToString("D");
            var checkpoint = await operationTable.GetEntityIfExistsAsync<TableEntity>(partition, key);
            if (issuedId.HasValue)
            {
                Assert.IsTrue(checkpoint.HasValue);
                TableEntity operation = checkpoint.Value ?? throw new InvalidOperationException("No owned workflow checkpoint.");
                Assert.IsTrue(operation.PartitionKey == partition && operation.RowKey == key
                    && operation.GetGuid("ManagementGroup") == group && operation.GetGuid("Actor") == owner
                    && operation.GetInt64("InvoiceId") == issuedId && operation.GetBoolean("Completed") == true
                    && ValidETag(operation));
                long invoice = issuedId.Value;
                TableEntity parent = await Read(invoice, owner);
                Assert.IsTrue(parent.GetGuid(nameof(Invoice.Tenant)) == group && parent.GetGuid(nameof(Invoice.Billee)) == customerId
                    && parent.GetString(WorkflowOperationProperty) == key && InvoiceCheckpoint.HasBillerScopedItems(parent)
                    && InvoiceCheckpoint.ReadActive(parent) == PreparationCheckpoint.Ready && ValidETag(parent),
                    "Refusing to remove any invoice not owned by this completed TEST fixture.");
                await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
                    parent.PartitionKey, parent.RowKey);
                TableClient items = tables.GetTableClient(nameof(BillerInvoiceItem));
                string partitionItems = BillerInvoiceItem.BuildPartitionKey(owner, invoice);
                List<TableEntity> lines = [];
                await foreach (TableEntity line in items.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {partitionItems}")))
                    lines.Add(line);
                TableEntity single = lines.Single();
                Assert.IsTrue(single.PartitionKey == partitionItems && single.RowKey == InvoiceItem.BuildRowKey(1)
                    && single.GetString(nameof(InvoiceItem.Subject)) == subject && ValidETag(single));
                await InvoiceHistoryFixture.RemoveAsync(tables.GetTableClient(InvoiceHistoryFixture.RevisionsTable),
                    tables.GetTableClient(InvoiceHistoryFixture.PartsTable), parent, owner, invoice, customerId, async () =>
                    {
                        await parentTable.DeleteEntityAsync(parent.PartitionKey, parent.RowKey, parent.ETag);
                        await items.DeleteEntityAsync(single.PartitionKey, single.RowKey, single.ETag);
                    });
                await operationTable.DeleteEntityAsync(operation.PartitionKey, operation.RowKey, operation.ETag);
            }
            else
                Assert.IsFalse(checkpoint.HasValue, "Retain an unresolved issue operation for diagnosis.");
        }
        if (mayRemoveCustomer)
        {
            string partition = Billee.BuildPartitionKey(owner), key = Billee.BuildRowKey(customerId);
            TableEntity row = (await customerTable.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(row.PartitionKey == partition && row.RowKey == key && ValidETag(row)
                && row.GetString(nameof(Billee.Name))?.StartsWith("Fixture " + customerId.ToString("N") + " ", StringComparison.Ordinal) == true,
                "Refusing to remove an unrecognized customer fixture.");
            await customerTable.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag);
        }
    }

    private static bool ValidETag(TableEntity row) => row.ETag != ETag.All && !String.IsNullOrWhiteSpace(row.ETag.ToString());
}
