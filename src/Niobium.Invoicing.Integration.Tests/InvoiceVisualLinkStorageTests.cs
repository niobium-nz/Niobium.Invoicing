using System.Security.Claims;
using System.Text.Json;
using System.Text;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Visual_preview_cache_is_atomic_bounded_and_digest_verified_and_retention_is_expiring()
    {
        IInvoiceVisualLinkStore store = host!.Services.GetRequiredService<IInvoiceVisualLinkStore>();
        (string handle, InvoiceVisualLinkKey key) = InvoiceVisualLinkKey.Generate();
        Assert.AreEqual(43, handle.Length);
        Assert.AreEqual(key, InvoiceVisualLinkKey.FromHandle(handle)!.Value);
        Assert.AreNotEqual(handle, key.Digest);
        Assert.IsNull(InvoiceVisualLinkKey.FromHandle("not a handle"));
        DateTimeOffset now = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset expiry = now.AddMinutes(30);
        string html = "<!doctype html><html>多行" + new string('x', 100000) + "</html>";
        Guid biller = Guid.NewGuid(), group = Guid.NewGuid();
        await store.CreateAsync(key, new(biller, group, expiry, null, html), default);
        InvoiceVisualLinkEntry? loaded = await store.GetAsync(key, now, default);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(html, loaded.PreviewHtml);
        Assert.AreEqual(biller, loaded.Biller);
        Assert.AreEqual(group, loaded.Group);
        Assert.IsNull(loaded.InvoiceId);
        Assert.IsNull(await store.GetAsync(key, expiry, default));

        TableClient table = tableService!.GetTableClient(prefix + InvoiceVisualLinkTableStore.Table);
        TableEntity header = (await table.GetEntityAsync<TableEntity>(key.Shard, key.Header)).Value;
        Assert.AreEqual(4, header.GetInt32("PartCount"));
        Assert.IsFalse(header.ContainsKey("Handle"));
        Assert.IsFalse(header.ContainsKey("InvoiceId"));
        await Assert.ThrowsAsync<RequestFailedException>(() =>
            store.CreateAsync(key, new(biller, group, expiry, null, "<html>overwrite</html>"), default));
        Assert.AreEqual(html, (await store.GetAsync(key, now, default))!.PreviewHtml);

        // Wrong Azure property types fail closed rather than leaking a public 500.
        header["Version"] = "wrong-type";
        await table.UpdateEntityAsync(header, header.ETag, TableUpdateMode.Replace);
        Assert.IsNull(await store.GetAsync(key, now, default));
        header = (await table.GetEntityAsync<TableEntity>(key.Shard, key.Header)).Value;
        header["Version"] = 1;
        await table.UpdateEntityAsync(header, header.ETag, TableUpdateMode.Replace);

        // A corrupted part cannot be served, and an independent active link remains live.
        TableEntity part = (await table.GetEntityAsync<TableEntity>(key.Shard, key.Part(1))).Value;
        part["Content"] = new byte[InvoiceVisualLinkTableStore.ChunkSize];
        await table.UpdateEntityAsync(part, part.ETag, TableUpdateMode.Replace);
        Assert.IsNull(await store.GetAsync(key, now, default));
        InvoiceVisualLinkKey safeKey = new(key.Shard, key.Shard + new string('A', 62));
        await store.CreateAsync(safeKey, new(biller, group, expiry.AddMinutes(1), 123, null), default);
        Assert.AreEqual(123L, (await store.GetAsync(safeKey, now, default))!.InvoiceId);
        Assert.AreEqual(5, await store.DeleteExpiredAsync(key.Shard, expiry, default));
        Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(key.Shard, key.Header)).HasValue);
        Assert.IsNotNull(await store.GetAsync(safeKey, expiry, default));
        Assert.IsNull(await store.GetAsync(safeKey, expiry.AddMinutes(1), default));
        Assert.AreEqual(1, await store.DeleteExpiredAsync(safeKey.Shard, expiry.AddMinutes(1), default));
    }

    [TestMethod]
    public async Task Visual_preview_exact_two_MiB_boundary_and_oversize_rejection_are_atomic()
    {
        IInvoiceVisualLinkStore store = host!.Services.GetRequiredService<IInvoiceVisualLinkStore>();
        (_, InvoiceVisualLinkKey key) = InvoiceVisualLinkKey.Generate();
        (_, InvoiceVisualLinkKey tooLarge) = InvoiceVisualLinkKey.Generate();
        DateTimeOffset now = DateTimeOffset.UtcNow, expiry = now.AddMinutes(30);
        Guid biller = Guid.NewGuid(), group = Guid.NewGuid();
        string limit = new('x', InvoiceVisualLinkTableStore.MaximumBytes);
        await store.CreateAsync(key, new(biller, group, expiry, null, limit), default);
        Assert.AreEqual(limit, (await store.GetAsync(key, now, default))!.PreviewHtml);
        TableClient table = tableService!.GetTableClient(prefix + InvoiceVisualLinkTableStore.Table);
        Assert.AreEqual(64, (await table.GetEntityAsync<TableEntity>(key.Shard, key.Header)).Value.GetInt32("PartCount"));
        await Assert.ThrowsAsync<ApplicationException>(() =>
            store.CreateAsync(tooLarge, new(biller, group, expiry, null, limit + "x"), default));
        Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(tooLarge.Shard, tooLarge.Header)).HasValue);
        Assert.AreEqual(65, await store.DeleteExpiredAsync(key.Shard, expiry, default));
    }

    [TestMethod]
    public async Task Visual_links_preserve_read_only_quote_and_owned_actual_invoice_without_notifications()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        DateTimeOffset dueBy = DateTimeOffset.UtcNow.AddDays(12);
        InvoiceIssueInput input = new(fixture.BilleeID,
            [new("Visible <synthetic> service", "Visual line description", 4800, 2)],
            DueBy: dueBy, InvoiceCycle: (int)InvoiceCycle.Range,
            BillingPeriodStart: dueBy.AddDays(-12), BillingPeriodEnd: dueBy.AddDays(-1),
            Terms: "Synthetic terms", PaymentInstructions: "Synthetic instructions");
        ClaimsPrincipal principal = Principal(fixture.BillerID, fixture.Tenant);
        var operations = tableService!.GetTableClient(prefix + nameof(InvoiceIssueOperation));
        var invoices = tableService.GetTableClient(prefix + nameof(Invoice));
        var drafts = tableService.GetTableClient(prefix + nameof(InvoiceDraft));
        string partition = Invoice.BuildPartitionKey(fixture.BillerID);
        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {partition}");

        JsonElement numeric = await Invoke(principal, "preview_invoice_issue", new { input });
        Assert.IsFalse(numeric.TryGetProperty("htmlPreview", out _));
        JsonElement preview = await Invoke(principal, "preview_invoice_issue", new { input, includeHtmlLink = true });
        Assert.AreEqual(numeric.GetProperty("grandTotalCents").GetInt64(), preview.GetProperty("grandTotalCents").GetInt64());
        Assert.AreEqual(numeric.GetProperty("reviewRevision").GetString(), preview.GetProperty("reviewRevision").GetString());
        string previewHandle = ReadHandle(preview.GetProperty("htmlPreview"));
        (int previewStatus, string? previewHtml, IHeaderDictionary headers) = await Browser(previewHandle);
        Assert.AreEqual(200, previewStatus);
        Assert.IsNotNull(previewHtml);
        StringAssert.Contains(previewHtml, "Visible &lt;synthetic&gt; service");
        StringAssert.Contains(previewHtml, "Visual line description");
        StringAssert.Contains(previewHtml, "Synthetic terms");
        StringAssert.Contains(previewHtml, "Synthetic instructions");
        StringAssert.Contains(previewHtml, "Preview");
        Assert.AreEqual("no-store", headers.CacheControl.ToString());
        Assert.AreEqual("no-referrer", headers["Referrer-Policy"].ToString());
        Assert.AreEqual(0, await Count(invoices));
        Assert.AreEqual(0, await Count(operations));
        Assert.AreEqual(0, await Count(drafts));
        Assert.IsEmpty(messages);
        string tampered = (previewHandle[0] == 'A' ? "B" : "A") + previewHandle[1..];
        Assert.AreEqual(404, (await Browser(tampered)).Status);
        Assert.AreEqual(404, (await Browser("wrong")).Status);
        // A valid capability is still rejected when delivered in an unsupported
        // request form, including duplicate fields and oversized chunked bodies.
        Assert.AreEqual(404, (await Browser(previewHandle, contentType: "application/json")).Status);
        Assert.AreEqual(404, (await Browser(previewHandle, rawForm: "handle=" + previewHandle + "&handle=" + previewHandle)).Status);
        Assert.AreEqual(404, (await Browser(previewHandle, rawForm: "handle=" + previewHandle + new string('x', 4096), chunked: true)).Status);
        Assert.AreEqual(404, (await Browser(previewHandle, query: "?extra=1")).Status);

        long id = 0;
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, async () =>
        {
            JsonElement receipt = await Invoke(principal, "issue_invoice", new
            {
                operationId = Guid.NewGuid(),
                input,
                reviewedDueBy = preview.GetProperty("dueBy").GetDateTimeOffset(),
                reviewRevision = preview.GetProperty("reviewRevision").GetString()
            });
            id = receipt.GetProperty("invoiceId").GetInt64();
        });
        Invoice issued = (await ReadMcpInvoiceAsync(fixture.BillerID, id))!;
        Assert.IsNull(issued.Token);
        JsonElement defaultDetails = await Invoke(principal, "get_invoice", new { invoiceId = id });
        Assert.IsFalse(defaultDetails.TryGetProperty("htmlView", out _));
        JsonElement linked = await Invoke(principal, "get_invoice", new { invoiceId = id, includeHtmlLink = true });
        string invoiceHandle = ReadHandle(linked.GetProperty("htmlView"));
        Assert.AreNotEqual(previewHandle, invoiceHandle);
        (int actualStatus, string? actualHtml, _) = await Browser(invoiceHandle);
        Assert.AreEqual(200, actualStatus);
        Assert.AreEqual(await host!.Services.GetRequiredService<HTMLFlow>().RunForBillerAsync(fixture.BillerID, fixture.Tenant, id, default), actualHtml);
        StringAssert.Contains(actualHtml!, "Visible &lt;synthetic&gt; service");
        StringAssert.Contains(actualHtml!, "Tax Invoice");
        Assert.IsFalse(actualHtml!.Contains("Invoice preview", StringComparison.Ordinal));
        Assert.IsFalse(actualHtml.Contains("Assigned when issued", StringComparison.Ordinal));
        Assert.AreEqual(issued.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, id))!.ETag);
        Assert.AreEqual(1, await Count(invoices));
        Assert.AreEqual(1, await Count(operations));
        Assert.AreEqual(0, await Count(drafts));
        Assert.IsEmpty(messages);

        JsonElement foreign = await Invoke(Principal(fixture.BillerID, Guid.NewGuid()), "get_invoice",
            new { invoiceId = id, includeHtmlLink = true }, expectError: true);
        Assert.IsTrue(foreign.GetProperty("isError").GetBoolean());

        ClaimsPrincipal Principal(Guid biller, Guid tenant) => new(new ClaimsIdentity([
            new(ClaimTypes.Sid, biller.ToString("D")), new(ClaimTypes.GroupSid, tenant.ToString("D")),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Read), new(ClaimTypes.Role, InvoiceMcpScopePolicy.Directory),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Issue)], "test"));

        async Task<JsonElement> Invoke(ClaimsPrincipal actor, string tool, object arguments, bool expectError = false)
        {
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            (int status, string body, _) = await InvoiceMcpHttpTests.SendAsync(host!, actor, "POST", false, request);
            Assert.AreEqual(200, status);
            using JsonDocument message = InvoiceMcpHttpTests.ParseMessage(body);
            JsonElement result = message.RootElement.GetProperty("result");
            bool error = result.TryGetProperty("isError", out JsonElement flag) && flag.GetBoolean();
            Assert.AreEqual(expectError, error, result.GetRawText());
            return expectError ? result.Clone() : result.GetProperty("structuredContent").Clone();
        }

        async Task<int> Count(TableClient table)
        {
            int count = 0;
            await foreach (TableEntity _ in table.QueryAsync<TableEntity>(filter, select: ["RowKey"]))
                count++;
            return count;
        }
        static string ReadHandle(JsonElement link)
        {
            Uri url = new(link.GetProperty("url").GetString()!);
            Assert.AreEqual("invoice.example.invalid", url.Host);
            Assert.AreEqual("/invoice-views", url.AbsolutePath);
            Assert.IsTrue(String.IsNullOrEmpty(url.Query));
            Assert.IsTrue(link.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            Assert.AreEqual(44, url.Fragment.Length);
            return url.Fragment[1..];
        }
        async Task<(int Status, string? Html, IHeaderDictionary Headers)> Browser(
            string handle, string contentType = "application/x-www-form-urlencoded", string? rawForm = null,
            bool chunked = false, string? query = null)
        {
            DefaultHttpContext opening = new(), http = new();
            Mock<FunctionContext> context = new();
            context.SetupGet(c => c.InstanceServices).Returns(host!.Services);
            InvoiceVisualLinkView function = new();
            opening.Request.Method = "GET";
            ContentResult bootstrap = (ContentResult)await function.Run(opening.Request, context.Object, default);
            Assert.AreEqual(200, bootstrap.StatusCode);
            StringAssert.Contains(bootstrap.Content!, "location.hash");
            StringAssert.Contains(bootstrap.Content!, "form.method = 'post'");
            Assert.IsFalse(bootstrap.Content!.Contains(handle, StringComparison.Ordinal) && handle.Length == 43);
            http.Request.Method = "POST";
            http.Request.ContentType = contentType;
            if (query != null)
                http.Request.QueryString = new QueryString(query);
            byte[] body = Encoding.ASCII.GetBytes(rawForm ?? "handle=" + handle);
            if (!chunked)
                http.Request.ContentLength = body.Length;
            http.Request.Body = new MemoryStream(body);
            IActionResult result = await function.Run(http.Request, context.Object, default);
            return result is ContentResult content
                ? (content.StatusCode ?? 200, content.Content, http.Response.Headers)
                : (404, null, http.Response.Headers);
        }
    }
}
