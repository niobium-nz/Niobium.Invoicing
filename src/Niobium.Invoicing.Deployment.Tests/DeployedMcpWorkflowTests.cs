using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    // Kept as an independent deployment-harness contract so a candidate model
    // cannot silently reinterpret the raw checkpoint that the trusted runner verifies.
    private static string CustomerDisablementTable => McpBilleeWire.Selected.DisablementTable;
    private const string WorkflowOperationsTable = "InvoiceIssueOperation";
    private const string WorkflowOperationProperty = "McpIssueOperation";

    // Invoked only by the trusted interactive TEST runner with a new Identity fixture.
    // A subset configuration still verifies its granted tools. These business checks
    // exercise every available segment and the complete journey when all three are granted.
    private async Task VerifyMcpWorkflowAsync(Guid owner, Guid group, string baseline, IReadOnlyDictionary<string, string> grants,
        HttpClient transport, bool transportChallenges)
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        Assert.AreEqual("test.api.invoicing.niobium.co.nz", transport.BaseAddress?.Host);
        Assert.AreEqual(Required("TEST_EXPECTED_COMMIT"), verifiedTestCommit);
        Assert.IsTrue(owner != Guid.Empty && owner != biller && owner != referenceBiller && group == FirstApplication);

        // A valid MCP credential must never authorize the normal application channel.
        using (HttpRequestMessage wrongChannel = new(HttpMethod.Post, "/billees/query"))
        {
            wrongChannel.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", baseline);
            wrongChannel.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using HttpResponseMessage denied = await transport.SendAsync(wrongChannel);
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        grants.TryGetValue("directory", out string? directory);
        grants.TryGetValue(McpBilleeWire.Selected.Permission, out string? management);
        grants.TryGetValue("issue", out string? issue);

        Guid id = Guid.NewGuid(), operation = Guid.NewGuid();
        string billerPartition = Invoice.BuildPartitionKey(owner);
        string customerPartition = Billee.BuildPartitionKey(owner);
        string customerRow = Billee.BuildRowKey(id);
        string originalName = "Fixture " + id.ToString("N");
        string initialName = originalName + " initial";
        string revisedName = originalName + " invoice";
        string subsequentName = originalName + " current";
        string? activeVersion = null;
        const string omittedAddress = "Synthetic extra line";
        const string subject = "Synthetic MCP acceptance";
        const string terms = "Synthetic payment terms";
        const string payment = "Synthetic payment instructions; do not pay.";
        const string city = "Auckland";
        const long unitPrice = 1234;
        const int quantity = 2;
        DateTimeOffset dueBy = new(DateTimeOffset.UtcNow.Date.AddDays(14), TimeSpan.Zero);
        TableClient customerTable = tables.GetTableClient(nameof(Billee));
        TableClient disablementTable = tables.GetTableClient(CustomerDisablementTable);
        TableClient parentTable = tables.GetTableClient(nameof(Invoice));
        TableClient operationTable = tables.GetTableClient(WorkflowOperationsTable);
        bool uncertainMutation = false;
        bool mayRemoveCustomer = false;
        bool checkedIssue = false;
        long? issuedId = null;
        List<(string Shard, string Digest)> visualLinks = [];

        TestContext.WriteLine($"Synthetic MCP case: owner={owner:D} customer={id:D} operation={operation:D}.");
        try
        {
            Assert.IsFalse((await customerTable.GetEntityIfExistsAsync<TableEntity>(customerPartition, customerRow)).HasValue);
            if (management != null)
            {
                object request = McpBilleeWire.Selected.Arguments(id, ("details", Details(initialName, omittedAddress)));
                RememberSyntheticCleanup(owner,null,id,null,"MCP-billee",false);
                await ExpectDenied(baseline, McpBilleeWire.Selected.Create, request, "invoicing.mcp." + McpBilleeWire.Selected.Permission);
                JsonElement created = await Mutate(management, McpBilleeWire.Selected.Create, request);
                string firstVersion = VerifyMutationReceipt(created, id, disabled: false);
                mayRemoveCustomer = true;
                RememberSyntheticCleanup(owner,null,id,null,"MCP-billee",true);

                JsonElement same = await Mutate(management, McpBilleeWire.Selected.Create, request);
                Assert.AreEqual(firstVersion, VerifyMutationReceipt(same, id, disabled: false),
                    "An exact create retry must not write the customer again.");
                await ExpectDenied(management, McpBilleeWire.Selected.Get, McpBilleeWire.Selected.Arguments(id), "invoicing.mcp.directory");
                await VerifyCustomerRowAsync(id, initialName, omittedAddress);
                if (directory != null)
                {
                    JsonElement found = await Call(directory, McpBilleeWire.Selected.Get, McpBilleeWire.Selected.Arguments(id));
                    VerifyCustomer(found, initialName);
                    Assert.AreEqual(omittedAddress, found.GetProperty("details").GetProperty("addressLine2").GetString());
                    await CheckDirectory(directory, initialName, disabled: false, expected: true);
                }

                JsonElement updated = await Mutate(management, McpBilleeWire.Selected.Update,
                    McpBilleeWire.Selected.Arguments(id, ("version", firstVersion), ("details", Details(revisedName))));
                activeVersion = VerifyMutationReceipt(updated, id, disabled: false);
                Assert.AreNotEqual(firstVersion, activeVersion);
                await VerifyCustomerRowAsync(id, revisedName, addressLine2: null);
                await ExpectDenied(management, McpBilleeWire.Selected.Update,
                    McpBilleeWire.Selected.Arguments(id, ("version", firstVersion), ("details", Details(subsequentName))));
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
                await AdmitSyntheticCreateAsync(RequireRetainedTestReleaseAsync,
                    () => RememberSyntheticCleanup(owner,null,id,null,"MCP-billee",false),
                    () => repo.CreateAsync([seed], replaceIfExist: false),
                    () => RememberSyntheticCleanup(owner,null,id,null,"MCP-billee",true));
                uncertainMutation = false;
                mayRemoveCustomer = true;
            }

            var input = McpBilleeWire.Selected.Arguments(id, ("dueBy", dueBy), ("terms", terms), ("paymentInstructions", payment),
                ("lines", new[] { new { subject, unitPriceCents = unitPrice, quantity } }));
            JsonElement ownedBefore = default;
            object? issueRequest = null;
            if (directory != null)
            {
                JsonElement found = await Call(directory, McpBilleeWire.Selected.Get, McpBilleeWire.Selected.Arguments(id));
                VerifyCustomer(found, revisedName);
                await CheckDirectory(directory, revisedName, disabled: false, expected: true);
                await ExpectDenied(baseline, McpBilleeWire.Selected.List, new { name = originalName }, "invoicing.mcp.directory");
                int initialParents = await CountOwnInvoices(parentTable, billerPartition);
                JsonElement preview = await Call(directory, "preview_invoice_issue", new { input });
                Assert.AreEqual(id, McpBilleeWire.Selected.Field(preview, McpBilleeWire.Selected.Id).GetGuid());
                Assert.AreEqual(revisedName, McpBilleeWire.Selected.Field(preview, McpBilleeWire.Selected.Name).GetString());
                Assert.AreEqual("NZD", preview.GetProperty("currency").GetString());
                Assert.AreEqual(unitPrice * quantity, preview.GetProperty("subtotalCents").GetInt64());
                long tax = preview.GetProperty("taxCents").GetInt64();
                Assert.AreEqual(unitPrice * quantity + tax, preview.GetProperty("grandTotalCents").GetInt64());
                Assert.AreEqual(dueBy, preview.GetProperty("dueBy").GetDateTimeOffset());
                Assert.AreEqual(initialParents, await CountOwnInvoices(parentTable, billerPartition), "A preview cannot persist an invoice.");
                Assert.IsFalse(preview.TryGetProperty("htmlPreview", out _));
                RememberSyntheticCleanup(owner,null,id,null,"MCP-visual-preview-request",false);
                JsonElement visualPreview = await Call(directory, "preview_invoice_issue", new { input, includeHtmlLink = true });
                Assert.AreEqual(preview.GetProperty("reviewRevision").GetString(), visualPreview.GetProperty("reviewRevision").GetString());
                Assert.AreEqual(preview.GetProperty("grandTotalCents").GetInt64(), visualPreview.GetProperty("grandTotalCents").GetInt64());
                string previewDocument = await ReadVisualLink(visualPreview.GetProperty("htmlPreview"), null);
                StringAssert.Contains(previewDocument, "Preview");
                StringAssert.Contains(previewDocument, subject);
                StringAssert.Contains(previewDocument, payment);
                Assert.AreEqual(initialParents, await CountOwnInvoices(parentTable, billerPartition), "A rendered preview cannot persist an invoice.");
                Assert.IsFalse((await operationTable.GetEntityIfExistsAsync<TableEntity>(billerPartition, operation.ToString("D"))).HasValue);

                issueRequest = new
                {
                    operationId = operation, input, reviewedDueBy = preview.GetProperty("dueBy").GetDateTimeOffset(),
                    reviewRevision = preview.GetProperty("reviewRevision").GetString(),
                };
                RememberSyntheticCleanup(owner,null,id,operation,"MCP-issue",false);
                await ExpectDenied(directory, "issue_invoice", issueRequest, "invoicing.mcp.issue");
                Assert.IsFalse((await operationTable.GetEntityIfExistsAsync<TableEntity>(billerPartition,operation.ToString("D"))).HasValue);
                Assert.AreEqual(initialParents,await CountOwnInvoices(parentTable,billerPartition));
                ForgetSyntheticCleanup(owner,null,id,operation,"MCP-issue");

                if (issue != null)
                {
                    checkedIssue = true;
                    RememberSyntheticCleanup(owner,null,id,operation,"MCP-issue",false);
                    string reviewedRevision = preview.GetProperty("reviewRevision").GetString()!;
                    string staleRevision = reviewedRevision[..^1] + (reviewedRevision[^1] == 'A' ? 'B' : 'A');
                    // Same exclusively owned, fresh operation ID: a stale quote must not allocate or issue.
                    await ExpectDenied(issue, "issue_invoice", new
                    {
                        operationId = operation, input, reviewedDueBy = preview.GetProperty("dueBy").GetDateTimeOffset(),
                        reviewRevision = staleRevision,
                    }, expectedMessage: "The invoice changed since review.");
                    Assert.IsFalse((await operationTable.GetEntityIfExistsAsync<TableEntity>(
                        billerPartition, operation.ToString("D"))).HasValue);
                    Assert.AreEqual(initialParents, await CountOwnInvoices(parentTable, billerPartition));
                    JsonElement receipt = await Mutate(issue, "issue_invoice", issueRequest);
                    issuedId = receipt.GetProperty("invoiceId").GetInt64();
                    Assert.IsTrue(issuedId > 0);
                    ForgetSyntheticCleanup(owner,null,id,operation,"MCP-issue");
                    RememberSyntheticCleanup(owner,issuedId,id,operation,"MCP-issue",false);
                    Assert.IsTrue(JsonElement.DeepEquals(preview, receipt.GetProperty("quote")));
                    TableEntity persistedOperation = (await operationTable.GetEntityAsync<TableEntity>(
                        billerPartition, operation.ToString("D"))).Value;
                    using JsonDocument persistedQuote = JsonDocument.Parse(persistedOperation.GetString("ReviewedQuote")!);
                    Assert.AreEqual(id, persistedQuote.RootElement.GetProperty("customerId").GetGuid(),
                        "The private issuance receipt ABI must remain stable independently of the public wire.");
                    Assert.AreEqual(revisedName, persistedQuote.RootElement.GetProperty("customerName").GetString());
                    Assert.IsFalse(persistedQuote.RootElement.TryGetProperty("billeeId", out _));
                    Assert.IsFalse(persistedQuote.RootElement.TryGetProperty("billeeName", out _));
                    Assert.AreEqual(preview.GetProperty("reviewRevision").GetString(),
                        persistedQuote.RootElement.GetProperty("reviewRevision").GetString());
                    JsonElement retry = await Mutate(issue, "issue_invoice", issueRequest);
                    Assert.IsTrue(JsonElement.DeepEquals(receipt, retry), "Exact issue retry must return the same invoice and totals.");
                    TableEntity persistedRetry = (await operationTable.GetEntityAsync<TableEntity>(
                        billerPartition, operation.ToString("D"))).Value;
                    Assert.AreEqual(persistedOperation.GetString("ReviewedQuote"), persistedRetry.GetString("ReviewedQuote"));
                    Assert.AreEqual(persistedOperation.GetString("InputRevision"), persistedRetry.GetString("InputRevision"));
                    Assert.AreEqual(initialParents + 1, await CountOwnInvoices(parentTable, billerPartition),
                        "Issuance and exact retry must create only one parent invoice.");

                    // The public ID from issue_invoice must work unmodified with the existing
                    // read-only status tool; creation by itself is not delivery or cancellation.
                    JsonElement lifecycle = await Call(baseline, "get_invoice_status", new { invoiceId = issuedId.Value });
                    Assert.IsFalse(lifecycle.GetProperty("cancelled").GetBoolean());
                    Assert.IsFalse(lifecycle.TryGetProperty("queuedAt", out JsonElement queued) && queued.ValueKind != JsonValueKind.Null);
                    Assert.IsFalse(lifecycle.TryGetProperty("confirmedDeliveredAt", out JsonElement delivered) && delivered.ValueKind != JsonValueKind.Null);

                    TableEntity parent = await Read(issuedId.Value, owner);
                    Assert.AreEqual(!restoredAdmission, InvoiceCheckpoint.HasBillerScopedItems(parent));
                    if (restoredAdmission)
                        await VerifyFreshAdmission(owner, group, issuedId.Value, operation.ToString("D"));
                    Assert.AreEqual(operation.ToString("D"), parent.GetString(WorkflowOperationProperty));
                    Assert.AreEqual(group, parent.GetGuid(nameof(Invoice.Tenant)));
                    Assert.AreEqual(id, parent.GetGuid(nameof(Invoice.Billee)));
                    RememberSyntheticCleanup(owner,issuedId,id,operation,"MCP-issue",true);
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
                    Assert.IsFalse(ownedBefore.TryGetProperty("htmlView", out _));
                    RememberSyntheticCleanup(owner,issuedId,id,null,"MCP-visual-invoice-request",false);
                    JsonElement visualInvoice = await Call(directory, "get_invoice", new { invoiceId = issuedId, includeHtmlLink = true });
                    string actualDocument = await ReadVisualLink(visualInvoice.GetProperty("htmlView"), issuedId.Value);
                    StringAssert.Contains(actualDocument, subject);
                    StringAssert.Contains(actualDocument, payment);
                    StringAssert.Contains(actualDocument, "Tax Invoice");
                    Assert.IsFalse(actualDocument.Contains("Invoice preview", StringComparison.Ordinal));
                    Assert.IsFalse(actualDocument.Contains("Assigned when issued", StringComparison.Ordinal));
                    StringAssert.Contains(actualDocument, parent.GetString(nameof(Invoice.Reference))!);
                    Assert.AreEqual(parent.ETag, (await Read(issuedId.Value, owner)).ETag,
                        "Biller view must not change the saved invoice or create a recipient token.");
                    await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table), parent.PartitionKey, parent.RowKey);
                    JsonElement summary = ownedBefore.GetProperty("summary");
                    Assert.AreEqual(id, McpBilleeWire.Selected.Field(summary, McpBilleeWire.Selected.Id).GetGuid());
                    Assert.AreEqual(revisedName, McpBilleeWire.Selected.Field(summary, McpBilleeWire.Selected.Name).GetString());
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
                    await ExpectDenied(baseline, "get_invoice", new { invoiceId = issuedId }, "invoicing.mcp.directory");
                }
            }

            if (management != null)
            {
                JsonElement updated = await Mutate(management, McpBilleeWire.Selected.Update,
                    McpBilleeWire.Selected.Arguments(id, ("version", activeVersion), ("details", Details(subsequentName))));
                string updatedVersion = VerifyMutationReceipt(updated, id, disabled: false);
                await VerifyCustomerRowAsync(id, subsequentName, addressLine2: null);
                JsonElement finalQuote = directory != null && issue != null
                    ? await Call(directory, "preview_invoice_issue", new { input }) : default;
                var disable = McpBilleeWire.Selected.Arguments(id, ("version", updatedVersion));
                JsonElement disabled = await Mutate(management, McpBilleeWire.Selected.Disable, disable);
                string disabledVersion = VerifyMutationReceipt(disabled, id, disabled: true);
                Assert.AreEqual(updatedVersion, disabledVersion, "A disable receipt identifies the version on which the conditional transition won.");
                var disabledRetry = await Mutate(management, McpBilleeWire.Selected.Disable, disable);
                Assert.AreEqual(disabledVersion, VerifyMutationReceipt(disabledRetry, id, disabled: true));
                await VerifyCustomerRowAsync(id, subsequentName, addressLine2: null);

                // Emulate an existing writer replacing this synthetic profile with the original Billee columns.
                // The read-only marker is application-owned and must outlive loss of any optional profile metadata.
                TableEntity original = (await customerTable.GetEntityAsync<TableEntity>(customerPartition, customerRow)).Value;
                Assert.IsTrue(ValidETag(original));
                Assert.AreNotEqual(updatedVersion, original.ETag.ToString(), "The edit and disable must contend on the same customer version.");
                Assert.AreEqual(updatedVersion, original.GetString("DisableRequestVersion"));
                Assert.IsNotNull(original.GetDateTimeOffset("DisabledAt"));
                TableEntity legacyReplacement = new(customerPartition, customerRow)
                {
                    [nameof(Billee.Name)] = subsequentName, [nameof(Billee.City)] = city,
                    [nameof(Billee.Currency)] = "NZD", [nameof(Billee.Culture)] = "en-NZ",
                    [nameof(Billee.TimeZone)] = "Pacific/Auckland", [nameof(Billee.Country)] = "NZ",
                };
                uncertainMutation = true;
                await RequireRetainedTestReleaseAsync();
                await customerTable.UpdateEntityAsync(legacyReplacement, original.ETag, TableUpdateMode.Replace);
                uncertainMutation = false;
                DateTimeOffset disabledAt = disabled.GetProperty("disabledAt").GetDateTimeOffset();
                TableEntity marker = (await disablementTable.GetEntityAsync<TableEntity>(customerPartition, customerRow)).Value;
                Assert.AreEqual(disabledAt, marker.GetDateTimeOffset("DisabledAt"));
                Assert.AreEqual(group, marker.GetGuid("ManagementGroup"));
                Assert.AreEqual(owner, marker.GetGuid("Actor"));
                Assert.AreEqual(updatedVersion, marker.GetString(McpBilleeWire.Selected.DisablementVersion));
                var legacy = (await customerTable.GetEntityAsync<TableEntity>(customerPartition, customerRow)).Value;
                await ExpectDenied(management, McpBilleeWire.Selected.Update,
                    McpBilleeWire.Selected.Arguments(id, ("version", legacy.ETag.ToString()), ("details", Details(revisedName))));
                JsonElement creationRetry = await Mutate(management, McpBilleeWire.Selected.Create,
                    McpBilleeWire.Selected.Arguments(id, ("details", Details(initialName, omittedAddress))));
                Assert.AreEqual(disabledVersion, VerifyMutationReceipt(creationRetry, id, disabled: true));
                await VerifyCustomerRowAsync(id, subsequentName, addressLine2: null);
                if (directory != null)
                {
                    JsonElement found = await Call(directory, McpBilleeWire.Selected.Get, McpBilleeWire.Selected.Arguments(id));
                    VerifyCustomer(found, subsequentName);
                    Assert.AreEqual(disabled.GetProperty("disabledAt").GetDateTimeOffset(), found.GetProperty("disabledAt").GetDateTimeOffset());
                    await CheckDirectory(directory, subsequentName, disabled: false, expected: false);
                    await CheckDirectory(directory, subsequentName, disabled: true, expected: true);
                    await ExpectDenied(directory, "preview_invoice_issue", new { input });
                    if (issue != null)
                    {
                        Guid blockedOperation = Guid.NewGuid();
                        RememberSyntheticCleanup(owner,null,id,blockedOperation,"MCP-denied-issue",false);
                        int beforeNewIssue = await CountOwnInvoices(parentTable, billerPartition);
                        await ExpectDenied(issue, "issue_invoice", new
                        {
                            operationId = blockedOperation, input, reviewedDueBy = finalQuote.GetProperty("dueBy").GetDateTimeOffset(),
                            reviewRevision = finalQuote.GetProperty("reviewRevision").GetString(),
                        }, expectedMessage: "The selected billee is unavailable for a new invoice.");
                        Assert.AreEqual(beforeNewIssue, await CountOwnInvoices(parentTable, billerPartition));
                        Assert.IsFalse((await operationTable.GetEntityIfExistsAsync<TableEntity>(
                            owner.ToString("D"), blockedOperation.ToString("D"))).HasValue);
                        ForgetSyntheticCleanup(owner,null,id,blockedOperation,"MCP-denied-issue");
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
            try
            {
                await RemoveOwnVisualLinks();
            }
            finally
            {
                if (uncertainMutation)
                    TestContext.WriteLine("Retained uncertain synthetic MCP fixture; separate exact reconciliation required.");
                else
                    await RemoveOwnWorkflowFixtureAsync(owner, group, id, operation, subject, checkedIssue, issuedId, mayRemoveCustomer,
                        customerTable, disablementTable, operationTable, parentTable);
            }
        }

        async Task<string> ReadVisualLink(JsonElement link, long? invoiceId)
        {
            Uri url = new(link.GetProperty("url").GetString()!);
            Assert.AreEqual("https", url.Scheme);
            Assert.AreEqual("test.api.invoicing.niobium.co.nz", url.Host);
            Assert.IsTrue(String.IsNullOrEmpty(url.Query));
            Assert.AreEqual("/invoice-views", url.AbsolutePath);
            Assert.AreEqual(44, url.Fragment.Length);
            string handle = url.Fragment[1..];
            Uri endpoint = new UriBuilder(url) { Fragment = String.Empty }.Uri;
            Assert.IsTrue(handle.Length == 43 && handle.All(c => Char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
            DateTimeOffset expires = link.GetProperty("expiresAt").GetDateTimeOffset();
            Assert.IsTrue(expires > DateTimeOffset.UtcNow && expires <= DateTimeOffset.UtcNow.AddMinutes(31));
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(handle)));
            string shard = digest[..2];
            visualLinks.Add((shard, digest));
            RememberRawCleanup("InvoiceVisualLink",shard,digest+".h","MCP-visual-link",false);
            ForgetSyntheticCleanup(owner,invoiceId,id,null,invoiceId.HasValue ? "MCP-visual-invoice-request" : "MCP-visual-preview-request");
            TableClient cache = tables.GetTableClient("InvoiceVisualLink");
            TableEntity header = (await cache.GetEntityAsync<TableEntity>(shard, digest + ".h")).Value;
            Assert.AreEqual(owner, header.GetGuid("Biller"));
            Assert.AreEqual(group, header.GetGuid("ManagementGroup"));
            Assert.AreEqual(invoiceId, header.GetInt64("InvoiceId"));
            Assert.AreEqual(invoiceId == null ? "preview" : "invoice", header.GetString("Kind"));
            Assert.IsTrue(ValidETag(header));
            RememberRawCleanup("InvoiceVisualLink",shard,digest+".h","MCP-visual-link",true);
            using HttpClient browser = new(new HttpClientHandler { AllowAutoRedirect = false });
            using HttpResponseMessage opening = await browser.GetAsync(endpoint);
            Assert.AreEqual(HttpStatusCode.OK, opening.StatusCode);
            string bootstrap = await opening.Content.ReadAsStringAsync();
            StringAssert.Contains(bootstrap, "location.hash");
            StringAssert.Contains(bootstrap, "form.method = 'post'");
            Assert.IsFalse(bootstrap.Contains(handle, StringComparison.Ordinal));
            using HttpResponseMessage response = await browser.PostAsync(endpoint,
                new FormUrlEncodedContent(new Dictionary<string, string> { ["handle"] = handle }));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            Assert.AreEqual("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            string document = await response.Content.ReadAsStringAsync();
            string tampered = (handle[0] == 'A' ? "B" : "A") + handle[1..];
            using HttpResponseMessage rejected = await browser.PostAsync(endpoint,
                new FormUrlEncodedContent(new Dictionary<string, string> { ["handle"] = tampered }));
            Assert.AreEqual(HttpStatusCode.NotFound, rejected.StatusCode);
            Assert.AreEqual(header.ETag, (await cache.GetEntityAsync<TableEntity>(shard, digest + ".h")).Value.ETag);
            return document;
        }

        async Task RemoveOwnVisualLinks()
        {
            await RequireRetainedTestReleaseAsync();
            TableClient cache = tables.GetTableClient("InvoiceVisualLink");
            foreach ((string shard, string digest) in visualLinks)
            {
                NullableResponse<TableEntity> headerResponse = await cache.GetEntityIfExistsAsync<TableEntity>(shard, digest + ".h");
                if (!headerResponse.HasValue)
                {
                    // The service expires rows individually. A removed header
                    // does not establish that its exact digest parts are gone.
                    // Read keys only; never delete an orphan without its owned
                    // header or drop private custody on an uncertain observation.
                    string prefix = digest + ".", exclusiveEnd = digest + "/";
                    string expiredFilter = TableClient.CreateQueryFilter($"PartitionKey eq {shard} and RowKey ge {prefix} and RowKey lt {exclusiveEnd}");
                    using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
                    await ConfirmEmptyVisualLinkRangeAsync(cache.QueryAsync<TableEntity>(expiredFilter,maxPerPage:1,
                        select:["PartitionKey","RowKey"],cancellationToken:deadline.Token),
                        () => ForgetRawCleanup(cache.Name,shard,digest+".h","MCP-visual-link"));
                    continue;
                }
                TableEntity header = headerResponse.Value!;
                Assert.AreEqual(owner, header.GetGuid("Biller"));
                Assert.AreEqual(group, header.GetGuid("ManagementGroup"));
                Assert.IsTrue(ValidETag(header));
                int count = header.GetInt32("PartCount")!.Value;
                Assert.IsTrue(count is >= 0 and <= 64);
                string first = digest + ".", last = digest + ".h";
                string filter = TableClient.CreateQueryFilter($"PartitionKey eq {shard} and RowKey ge {first} and RowKey le {last}");
                List<TableTransactionAction> deletions = [];
                HashSet<string> expected = Enumerable.Range(0, count)
                    .Select(index => digest + "." + index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(digest + ".h").ToHashSet(StringComparer.Ordinal);
                await foreach (TableEntity row in cache.QueryAsync<TableEntity>(filter, maxPerPage: 65))
                {
                    Assert.IsTrue(row.PartitionKey == shard && expected.Remove(row.RowKey)
                        && ValidETag(row) && row.GetDateTimeOffset("ExpiresAt") == header.GetDateTimeOffset("ExpiresAt"));
                    deletions.Add(new(TableTransactionActionType.Delete, row, row.ETag));
                }
                Assert.IsEmpty(expected, "The owned synthetic visual-link cache is incomplete.");
                await RequireRetainedTestReleaseAsync();
                await cache.SubmitTransactionAsync(deletions);
                ForgetRawCleanup(cache.Name,shard,digest+".h","MCP-visual-link");
            }
        }

        object Details(string name, string? addressLine2 = null)
            => new { name, currency = "NZD", culture = "en-NZ", timeZone = "Pacific/Auckland", city, country = "NZ", addressLine2 };

        async Task VerifyCustomerRowAsync(Guid customerId, string name, string? addressLine2)
        {
            TableEntity row = (await customerTable.GetEntityAsync<TableEntity>(customerPartition, Billee.BuildRowKey(customerId))).Value;
            Assert.AreEqual(name, row.GetString(nameof(Billee.Name)));
            Assert.AreEqual("NZD", row.GetString(nameof(Billee.Currency)));
            Assert.AreEqual(addressLine2, row.GetString(nameof(Billee.AddressLine2)));
        }

        void VerifyCustomer(JsonElement record, string name)
        {
            Assert.AreEqual(id, McpBilleeWire.Selected.Field(record, McpBilleeWire.Selected.Id).GetGuid());
            Assert.AreEqual(name, record.GetProperty("details").GetProperty("name").GetString());
            Assert.AreEqual("NZD", record.GetProperty("details").GetProperty("currency").GetString());
        }

        async Task CheckDirectory(string token, string name, bool disabled, bool expected)
        {
            string? cursor = null;
            int count = 0;
            for (int page = 0; page < 32; page++)
            {
                JsonElement result = await Call(token, McpBilleeWire.Selected.List, new { name, limit = 1, cursor, includeDisabled = disabled });
                foreach (JsonElement entry in McpBilleeWire.Selected.Field(result, McpBilleeWire.Selected.Permission).EnumerateArray())
                {
                    Assert.AreEqual(id, McpBilleeWire.Selected.Field(entry, McpBilleeWire.Selected.Id).GetGuid());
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
            if (McpBilleeWire.Selected.Renamed)
            {
                // The retired optional filter must not silently become an unfiltered listing.
                foreach (object oldArguments in new object[]
                {
                    new { customerId }, new { billeeId = customerId, CustomerId = Guid.NewGuid() },
                })
                {
                    JsonElement refused = await RequestTool(token, "list_invoices", oldArguments);
                    Assert.IsTrue(IsError(refused));
                    Assert.IsFalse(refused.TryGetProperty("structuredContent", out _));
                }
            }
            string? continuation = null;
            int count = 0;
            for (int page = 0; page < 32; page++)
            {
                JsonElement result = await Call(token, "list_invoices", McpBilleeWire.Selected.Arguments(customerId, ("pageSize", 1), ("continuation", continuation)));
                foreach (JsonElement entry in result.GetProperty("invoices").EnumerateArray())
                {
                    Assert.AreEqual(invoiceId, entry.GetProperty("invoiceId").GetInt64());
                    Assert.AreEqual(customerId, McpBilleeWire.Selected.Field(entry, McpBilleeWire.Selected.Id).GetGuid());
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
            await RequireRetainedTestReleaseAsync();
            uncertainMutation = true;
            JsonElement result = await RequestTool(token, name, arguments);
            Assert.IsFalse(IsError(result), $"The TEST tool {name} refused its owned fixture.");
            JsonElement structured = result.GetProperty("structuredContent");
            if (McpBilleeWire.Selected.IsMutation(name))
            {
                // The SDK also sends a JSON text block for clients without structured payload support.
                JsonElement block = result.GetProperty("content").EnumerateArray().Single();
                Assert.AreEqual("text", block.GetProperty("type").GetString());
                using JsonDocument compatibility = JsonDocument.Parse(block.GetProperty("text").GetString()!);
                Assert.IsTrue(JsonElement.DeepEquals(structured, compatibility.RootElement),
                    "The fallback response must not disclose details excluded from the mutation receipt.");
            }
            uncertainMutation = false;
            return structured;
        }

        async Task ExpectDenied(string token, string name, object arguments, string? requiredScope = null,
            string? expectedMessage = null)
        {
            uncertainMutation = true;
            if (requiredScope != null && transportChallenges)
            {
                string request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
                using HttpResponseMessage response = await McpRequest(request, token, transport: transport);
                // Only the exact configured TEST client's grants can be stepped up.
                // Domain refusals and stale versions deliberately retain their existing JSON-RPC errors.
                if (grants.ContainsKey(requiredScope["invoicing.mcp.".Length..]))
                    McpOAuthChallengeWire.AssertStepUp(response, token, requiredScope);
                else
                    McpOAuthChallengeWire.AssertDisallowed(response);
            }
            else
            {
                JsonElement rejected = await RequestTool(token, name, arguments);
                Assert.IsTrue(IsError(rejected), $"The TEST tool {name} unexpectedly allowed a denied operation.");
                Assert.IsFalse(rejected.TryGetProperty("structuredContent", out _));
                if (expectedMessage != null)
                    StringAssert.Contains(rejected.GetProperty("content").GetRawText(), expectedMessage);
            }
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

    private static string VerifyMutationReceipt(JsonElement record, Guid customerId, bool disabled)
    {
        Assert.AreEqual(customerId, McpBilleeWire.Selected.Field(record, McpBilleeWire.Selected.Id).GetGuid());
        bool hasDisabledAt = record.TryGetProperty("disabledAt", out JsonElement disabledAt);
        Assert.AreEqual(disabled, hasDisabledAt && disabledAt.ValueKind != JsonValueKind.Null);
        if (disabled)
            Assert.IsTrue(disabledAt.GetDateTimeOffset() <= DateTimeOffset.UtcNow.AddMinutes(1));
        foreach (JsonProperty property in record.EnumerateObject())
            Assert.IsTrue(property.Name == McpBilleeWire.Selected.Id || property.Name is "version" or "disabledAt", "Management receipts must not disclose directory details.");
        return record.GetProperty("version").GetString() ?? throw new InvalidOperationException("No conditional customer version.");
    }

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
        bool checkedIssue, long? issuedId, bool mayRemoveCustomer, TableClient customerTable, TableClient disablementTable,
        TableClient operationTable, TableClient parentTable)
    {
        await RequireRetainedTestReleaseAsync();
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
                    && parent.GetString(WorkflowOperationProperty) == key && InvoiceCheckpoint.HasBillerScopedItems(parent) == !restoredAdmission
                    && InvoiceCheckpoint.ReadActive(parent) == PreparationCheckpoint.Ready && ValidETag(parent),
                    "Refusing to remove any invoice not owned by this completed TEST fixture.");
                RememberSyntheticCleanup(owner,invoice,customerId,operationId,"MCP-issue",true);
                await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
                    parent.PartitionKey, parent.RowKey);
                await RequireUnsharedFixtureParent(owner, invoice, parent.ETag);
                TableEntity? admissionClaim = restoredAdmission
                    ? await VerifyFreshAdmission(owner, group, invoice, key) : null;
                TableClient items = tables.GetTableClient(restoredAdmission ? nameof(InvoiceItem) : nameof(BillerInvoiceItem));
                string partitionItems = restoredAdmission ? InvoiceItem.BuildPartitionKey(invoice)
                    : BillerInvoiceItem.BuildPartitionKey(owner, invoice);
                List<TableEntity> lines = [];
                await foreach (TableEntity line in items.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {partitionItems}")))
                    lines.Add(line);
                TableEntity single = lines.Single();
                Assert.IsTrue(single.PartitionKey == partitionItems && single.RowKey == InvoiceItem.BuildRowKey(1)
                    && single.GetString(nameof(InvoiceItem.Subject)) == subject && ValidETag(single));
                await InvoiceHistoryFixture.RemoveAsync(tables.GetTableClient(InvoiceHistoryFixture.RevisionsTable),
                    tables.GetTableClient(InvoiceHistoryFixture.PartsTable), parent, owner, invoice, customerId, async () =>
                    {
                        await RequireRetainedTestReleaseAsync();
                        Response removed = await parentTable.DeleteEntityAsync(parent.PartitionKey, parent.RowKey, parent.ETag);
                        Assert.AreEqual((int)HttpStatusCode.NoContent, removed.Status);
                        await RequireRetainedTestReleaseAsync();
                        await items.DeleteEntityAsync(single.PartitionKey, single.RowKey, single.ETag);
                    }, verifyRelease: RequireRetainedTestReleaseAsync);
                await RequireRetainedTestReleaseAsync();
                await operationTable.DeleteEntityAsync(operation.PartitionKey, operation.RowKey, operation.ETag);
                if (admissionClaim != null)
                    await VerifyRetainedAdmissionClaim(admissionClaim, owner, group, invoice);
                ForgetSyntheticCleanup(owner,invoice,customerId,operationId,"MCP-issue");
            }
            else
            {
                Assert.IsFalse(checkpoint.HasValue, "Retain an unresolved issue operation for diagnosis.");
                ForgetSyntheticCleanup(owner,null,customerId,operationId,"MCP-issue");
            }
        }
        if (mayRemoveCustomer)
        {
            string partition = Billee.BuildPartitionKey(owner), key = Billee.BuildRowKey(customerId);
            TableEntity row = (await customerTable.GetEntityAsync<TableEntity>(partition, key)).Value;
            Assert.IsTrue(row.PartitionKey == partition && row.RowKey == key && ValidETag(row)
                && row.GetString(nameof(Billee.Name))?.StartsWith("Fixture " + customerId.ToString("N") + " ", StringComparison.Ordinal) == true,
                "Refusing to remove an unrecognized customer fixture.");
            var disablement = await disablementTable.GetEntityIfExistsAsync<TableEntity>(partition, key);
            TableEntity? marker = disablement.HasValue ? disablement.Value : null;
            if (marker != null)
                Assert.IsTrue(marker.PartitionKey == partition && marker.RowKey == key && ValidETag(marker)
                    && marker.GetGuid("ManagementGroup") == group && marker.GetGuid("Actor") == owner
                    && marker.GetDateTimeOffset("DisabledAt").HasValue, "Refusing to remove an unrecognized disablement marker.");

            await RequireRetainedTestReleaseAsync();
            await customerTable.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag);
            if (marker != null)
            {
                await RequireRetainedTestReleaseAsync();
                await disablementTable.DeleteEntityAsync(marker.PartitionKey, marker.RowKey, marker.ETag);
            }
            Assert.IsFalse((await customerTable.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            Assert.IsFalse((await disablementTable.GetEntityIfExistsAsync<TableEntity>(partition, key)).HasValue);
            ForgetSyntheticCleanup(owner,null,customerId,null,"MCP-billee");
        }
    }

    internal static async Task ConfirmEmptyVisualLinkRangeAsync(IAsyncEnumerable<TableEntity> rows,Action verifiedEmpty)
    {
        await foreach (TableEntity _ in rows)
            throw new InvalidOperationException("The exact expired visual-link range may retain parts; keep private fixture custody.");
        verifiedEmpty();
    }

    private static bool ValidETag(TableEntity row) => row.ETag != ETag.All && !String.IsNullOrWhiteSpace(row.ETag.ToString());
}
