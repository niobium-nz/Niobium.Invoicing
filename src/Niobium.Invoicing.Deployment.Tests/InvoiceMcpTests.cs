using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Drafts;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private const string InvoiceMcpReadRole = "invoicing.mcp.read";
    private const string InvoiceMcpDraftRole = "invoicing.mcp.draft";

    [TestMethod]
    [DataRow("anonymous", 401)]
    [DataRow("unscoped", 403)]
    [DataRow("origin", 403)]
    public async Task Mcp_indexed_route_requires_a_scoped_bearer_and_absent_origin(string mode, int status)
    {
        string? credential = mode switch
        {
            "anonymous" => null,
            "unscoped" => Token(biller, tenant),
            _ => Token(biller, tenant, InvoiceMcpReadRole),
        };
        using HttpResponseMessage response = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            credential, mode == "origin");
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
    }

    [TestMethod]
    public async Task Mcp_biller_reads_its_own_invoice_status_without_writing()
    {
        long invoice = await SeedInvoice(recipient: String.Empty);
        string version = (await Read(invoice)).ETag.ToString();
        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name = "get_invoice_status", arguments = new { invoiceId = invoice } },
        });
        using (HttpResponseMessage ownInvoice = await McpRequest(json, Token(biller, tenant, InvoiceMcpReadRole)))
        {
            Assert.AreEqual(HttpStatusCode.OK, ownInvoice.StatusCode);
            using JsonDocument result = await McpMessage(ownInvoice);
            JsonElement status = result.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.IsFalse(status.GetProperty("cancelled").GetBoolean());
            Assert.IsFalse(status.TryGetProperty("token", out _));
        }

        foreach (string unrelated in new[]
        {
            Token(biller, Guid.NewGuid(), InvoiceMcpReadRole), Token(Guid.NewGuid(), tenant, InvoiceMcpReadRole),
        })
        {
            using HttpResponseMessage rejected = await McpRequest(json, unrelated);
            Assert.AreEqual(HttpStatusCode.OK, rejected.StatusCode);
            using JsonDocument result = await McpMessage(rejected);
            JsonElement failure = result.RootElement.GetProperty("result");
            Assert.IsTrue(failure.GetProperty("isError").GetBoolean());
            Assert.IsFalse(failure.TryGetProperty("structuredContent", out _));
        }
        Assert.AreEqual(version, (await Read(invoice)).ETag.ToString());
    }

    [TestMethod]
    public Task Mcp_draft_creation_requires_draft_permission_and_reuses_its_operation() =>
        VerifyMcpDraftAsync(biller, tenant, biller, Token(biller, tenant, InvoiceMcpReadRole),
            Token(biller, tenant, InvoiceMcpReadRole, InvoiceMcpDraftRole),
            otherReadBearer: Token(Guid.NewGuid(), tenant, InvoiceMcpReadRole));

    private static async Task VerifyMcpToolsAsync(string bearer, HttpClient? transport, params string[] expected)
    {
        using HttpResponseMessage listing = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", bearer, transport: transport);
        Assert.AreEqual(HttpStatusCode.OK, listing.StatusCode);
        using JsonDocument response = await McpMessage(listing);
        JsonElement tools = response.RootElement.GetProperty("result").GetProperty("tools");
        CollectionAssert.AreEquivalent(expected, tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray());
    }

    private static async Task VerifyMcpPreviewAsync(Billee customer, string readBearer, HttpClient? transport)
    {
        string preview = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new
            {
                name = "preview_invoice_draft",
                arguments = McpBilleeWire.Selected.Arguments(customer.ID, ("lines", new[] { new { unitPriceCents = 300, quantity = 2 } })),
            },
        });
        using HttpResponseMessage calculated = await McpRequest(preview, readBearer, transport: transport);
        Assert.AreEqual(HttpStatusCode.OK, calculated.StatusCode);
        using JsonDocument response = await McpMessage(calculated);
        JsonElement totals = response.RootElement.GetProperty("result").GetProperty("structuredContent");
        Assert.AreEqual(customer.Currency, totals.GetProperty("currency").GetString());
        Assert.AreEqual(600L, totals.GetProperty("subtotalCents").GetInt64());
        long tax = totals.GetProperty("taxCents").GetInt64();
        Assert.AreEqual(checked(600L + tax), totals.GetProperty("grandTotalCents").GetInt64());

        // Supplying only the retired/other field must not be interpreted as an alias.
        string other = McpBilleeWire.Selected.Renamed ? "customerId" : "billeeId";
        string alias = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new
            {
                name = "preview_invoice_draft",
                arguments = new Dictionary<string, object>
                {
                    [other] = customer.ID,
                    ["lines"] = new[] { new { unitPriceCents = 300, quantity = 2 } },
                },
            },
        });
        using HttpResponseMessage rejected = await McpRequest(alias, readBearer, transport: transport);
        Assert.AreEqual(HttpStatusCode.OK, rejected.StatusCode);
        using JsonDocument denied = await McpMessage(rejected);
        JsonElement error = denied.RootElement.GetProperty("result");
        Assert.IsTrue(error.GetProperty("isError").GetBoolean());
        Assert.IsFalse(error.TryGetProperty("structuredContent", out _));
    }

    private static async Task VerifyReadOnlyPreviewAsync(Guid owner, string bearer, HttpClient transport)
    {
        var customers = services.GetRequiredService<IRepository<Billee>>();
        Billee target = BuildFixtureBillee(owner);
        target.ID = Guid.NewGuid();
        RememberSyntheticCleanup(owner,null,target.ID,null,"MCP-preview-billee",false);
        await RequireRetainedTestReleaseAsync();
        await customers.CreateAsync([target], replaceIfExist: false);
        RememberSyntheticCleanup(owner,null,target.ID,null,"MCP-preview-billee",true);
        Billee? created = await customers.RetrieveAsync(Billee.BuildPartitionKey(owner), Billee.BuildRowKey(target.ID));
        Assert.IsNotNull(created);
        Assert.IsTrue(created.Biller == owner && created.ID == target.ID
            && !String.IsNullOrWhiteSpace(created.ETag) && created.ETag != "*");
        try
        {
            await VerifyMcpPreviewAsync(created, bearer, transport);
        }
        finally
        {
            await RequireRetainedTestReleaseAsync();
            await customers.DeleteAsync([created], preconditionCheck: true, successIfNotExist: false);
            ForgetSyntheticCleanup(owner,null,target.ID,null,"MCP-preview-billee");
        }
    }

    private static async Task VerifyMcpDraftAsync(Guid owner, Guid group, Guid actor,
        string readBearer, string draftBearer, HttpClient? transport = null, string? referenceCurrency = null,
        string? otherReadBearer = null, bool transportChallenges = false)
    {
        await VerifyMcpToolsAsync(readBearer, transport, "get_invoice_status", "preview_invoice_draft", "get_invoice_draft");
        await VerifyMcpToolsAsync(draftBearer, transport, "get_invoice_status", "preview_invoice_draft", "get_invoice_draft", "create_invoice_draft");
        IRepository<Billee> customers = services.GetRequiredService<IRepository<Billee>>();
        IRepository<InvoiceDraft> drafts = services.GetRequiredService<IRepository<InvoiceDraft>>();
        Billee ownedCustomer = BuildFixtureBillee(owner);
        if (referenceCurrency != null)
            ownedCustomer.Currency = referenceCurrency;
        ownedCustomer.ID = Guid.NewGuid();
        Guid id = Guid.NewGuid();
        ownedCustomer.Name = $"Owned MCP draft {id:N}";
        StorageKey key = InvoiceDraft.Key(owner, id);
        InvoiceDraft? existing = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
        Assert.IsNull(existing);
        string customerPartition = Billee.BuildPartitionKey(owner);
        string customerRow = Billee.BuildRowKey(ownedCustomer.ID);
        Assert.IsNull(await customers.RetrieveAsync(customerPartition, customerRow));

        RememberSyntheticCleanup(owner,null,ownedCustomer.ID,null,"MCP-draft-billee",false);
        await RequireRetainedTestReleaseAsync();
        await customers.CreateAsync([ownedCustomer], replaceIfExist: false);
        RememberSyntheticCleanup(owner,null,ownedCustomer.ID,null,"MCP-draft-billee",true);
        RememberRawCleanup(nameof(InvoiceDraft),key.PartitionKey,key.RowKey,"MCP-draft",false);
        Billee? createdCustomer = await customers.RetrieveAsync(customerPartition, customerRow);
        Assert.IsNotNull(createdCustomer);
        Assert.IsTrue(createdCustomer.Biller == owner && createdCustomer.ID == ownedCustomer.ID
            && createdCustomer.Name == ownedCustomer.Name, "Customer cleanup requires the original fixture.");
        Assert.IsTrue(!String.IsNullOrWhiteSpace(createdCustomer.ETag) && createdCustomer.ETag != "*");
        InvoiceDraft? confirmedDraft = null;
        bool mayCleanUp = true;
        try
        {
            // Only profile-backed synthetic billers can perform a live preview.
            if (referenceCurrency != null)
                await VerifyMcpPreviewAsync(ownedCustomer, readBearer, transport);
            string create = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new
                {
                    name = "create_invoice_draft",
                    arguments = new
                    {
                        draftId = id,
                        draft = McpBilleeWire.Selected.Arguments(ownedCustomer.ID,
                            ("lines", new[] { new { subject = "Owned test draft", unitPriceCents = 300, quantity = 2 } })),
                    },
                },
            });
            // A timed-out create or retry can still commit. Retain both fixtures until the outcome is known.
            mayCleanUp = false;
            using (HttpResponseMessage denied = await McpRequest(create, readBearer, transport: transport))
            {
                if (transportChallenges)
                    McpOAuthChallengeWire.AssertStepUp(denied, readBearer, InvoiceMcpDraftRole);
                else
                {
                    Assert.AreEqual(HttpStatusCode.OK, denied.StatusCode);
                    using JsonDocument response = await McpMessage(denied);
                    JsonElement error = response.RootElement.GetProperty("result");
                    Assert.IsTrue(error.GetProperty("isError").GetBoolean());
                    Assert.IsTrue(error.GetRawText().Contains("needs permission to create drafts", StringComparison.Ordinal));
                }
            }
            Assert.IsNull(await drafts.RetrieveAsync(key.PartitionKey, key.RowKey));

            using (HttpResponseMessage first = await McpRequest(create, draftBearer, transport: transport))
            {
                Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
                using JsonDocument response = await McpMessage(first);
                JsonElement stored = response.RootElement.GetProperty("result").GetProperty("structuredContent");
                Assert.AreEqual(id, stored.GetProperty("draftId").GetGuid());
                Assert.AreEqual(ownedCustomer.ID, McpBilleeWire.Selected.Field(stored.GetProperty("content"), McpBilleeWire.Selected.Id).GetGuid());
            }
            InvoiceDraft? before = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
            Assert.IsNotNull(before);
            Assert.IsTrue(before.Biller == owner && before.ManagementGroup == group && before.DraftId == id,
                "The saved draft must belong to the expected biller and management group.");
            Assert.IsTrue(before.CreatedBy == actor, "The draft must record the authenticated account.");
            Assert.IsTrue(!String.IsNullOrWhiteSpace(before.ETag) && before.ETag != "*");
            using JsonDocument data = JsonDocument.Parse(before.DraftData);
            Assert.AreEqual(ownedCustomer.ID, data.RootElement.GetProperty("customerId").GetGuid(),
                "The private draft ABI must remain unchanged across the public wire rename.");
            Assert.IsFalse(data.RootElement.TryGetProperty("billeeId", out _), "The public name must not change persisted draft JSON.");
            using HttpResponseMessage replay = await McpRequest(create, draftBearer, transport: transport);
            Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
            using JsonDocument replayResponse = await McpMessage(replay);
            Assert.AreEqual(id, replayResponse.RootElement.GetProperty("result").GetProperty("structuredContent")
                .GetProperty("draftId").GetGuid());
            Assert.AreEqual(before.ETag, (await drafts.RetrieveAsync(key.PartitionKey, key.RowKey))?.ETag);
            confirmedDraft = before;
            RememberRawCleanup(nameof(InvoiceDraft),key.PartitionKey,key.RowKey,"MCP-draft",true);
            mayCleanUp = true;

            string retrieve = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "get_invoice_draft", arguments = new { draftId = id } },
            });
            using HttpResponseMessage saved = await McpRequest(retrieve, readBearer, transport: transport);
            Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
            using JsonDocument savedResponse = await McpMessage(saved);
            JsonElement savedContent = savedResponse.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.AreEqual(id, savedContent.GetProperty("draftId").GetGuid());
            Assert.AreEqual(ownedCustomer.ID, McpBilleeWire.Selected.Field(savedContent.GetProperty("content"), McpBilleeWire.Selected.Id).GetGuid());

            if (otherReadBearer != null)
            {
                using HttpResponseMessage foreign = await McpRequest(retrieve, otherReadBearer, transport: transport);
                Assert.AreEqual(HttpStatusCode.OK, foreign.StatusCode);
                using JsonDocument foreignResponse = await McpMessage(foreign);
                JsonElement denied = foreignResponse.RootElement.GetProperty("result");
                Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
                Assert.IsFalse(denied.TryGetProperty("structuredContent", out _));
                Assert.AreEqual(before.ETag, (await drafts.RetrieveAsync(key.PartitionKey, key.RowKey))?.ETag);
            }
        }
        finally
        {
            if (mayCleanUp)
            {
                await RequireRetainedTestReleaseAsync();
                if (confirmedDraft != null)
                    await drafts.DeleteAsync([confirmedDraft], preconditionCheck: true, successIfNotExist: false);
                InvoiceDraft? remaining = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
                Assert.IsNull(remaining, "Retain the customer while its draft exists.");
                ForgetRawCleanup(nameof(InvoiceDraft),key.PartitionKey,key.RowKey,"MCP-draft");
                await RequireRetainedTestReleaseAsync();
                await customers.DeleteAsync([createdCustomer], preconditionCheck: true, successIfNotExist: false);
                ForgetSyntheticCleanup(owner,null,ownedCustomer.ID,null,"MCP-draft-billee");
            }
        }
    }

    private static async Task<HttpResponseMessage> McpRequest(string json, string? credential, bool origin = false, HttpClient? transport = null)
    {
        await RequireRetainedTestReleaseAsync();
        using HttpRequestMessage request = new(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("Mcp-Protocol-Version", "2025-11-25");
        if (credential != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (origin)
            request.Headers.Add("Origin", "https://test-origin.example.invalid");
        return await (transport ?? http).SendAsync(request);
    }

    private static async Task<JsonDocument> McpMessage(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
            return JsonDocument.Parse(body);
        string data = body.Split('\n').Last(line => line.StartsWith("data: {", StringComparison.Ordinal));
        return JsonDocument.Parse(data[6..]);
    }
}
