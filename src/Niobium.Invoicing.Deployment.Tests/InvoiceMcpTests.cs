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
            Token(biller, tenant, InvoiceMcpReadRole, InvoiceMcpDraftRole));

    private static async Task VerifyMcpDraftAsync(Guid owner, Guid group, Guid actor,
        string readBearer, string draftBearer, HttpClient? transport = null)
    {
        IRepository<Billee> customers = services.GetRequiredService<IRepository<Billee>>();
        IRepository<InvoiceDraft> drafts = services.GetRequiredService<IRepository<InvoiceDraft>>();
        Billee ownedCustomer = Customer(owner);
        ownedCustomer.ID = Guid.NewGuid();
        Guid id = Guid.NewGuid();
        ownedCustomer.Name = $"Owned MCP draft {id:N}";
        StorageKey key = InvoiceDraft.Key(owner, id);
        InvoiceDraft? existing = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
        Assert.IsNull(existing);
        string customerPartition = Billee.BuildPartitionKey(owner);
        string customerRow = Billee.BuildRowKey(ownedCustomer.ID);
        Assert.IsNull(await customers.RetrieveAsync(customerPartition, customerRow));

        try
        {
            await customers.CreateAsync([ownedCustomer], replaceIfExist: false);
            string create = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new
                {
                    name = "create_invoice_draft",
                    arguments = new
                    {
                        draftId = id,
                        draft = new
                        {
                            customerId = ownedCustomer.ID,
                            lines = new[] { new { subject = "Owned test draft", unitPriceCents = 300, quantity = 2 } },
                        },
                    },
                },
            });
            using (HttpResponseMessage denied = await McpRequest(create, readBearer, transport: transport))
            {
                Assert.AreEqual(HttpStatusCode.OK, denied.StatusCode);
                using JsonDocument response = await McpMessage(denied);
                JsonElement error = response.RootElement.GetProperty("result");
                Assert.IsTrue(error.GetProperty("isError").GetBoolean());
                Assert.IsTrue(error.GetRawText().Contains("needs permission to create drafts", StringComparison.Ordinal));
            }
            Assert.IsNull(await drafts.RetrieveAsync(key.PartitionKey, key.RowKey));

            using (HttpResponseMessage first = await McpRequest(create, draftBearer, transport: transport))
            {
                Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
                using JsonDocument response = await McpMessage(first);
                JsonElement stored = response.RootElement.GetProperty("result").GetProperty("structuredContent");
                Assert.AreEqual(id, stored.GetProperty("draftId").GetGuid());
                Assert.AreEqual(ownedCustomer.ID, stored.GetProperty("content").GetProperty("customerId").GetGuid());
            }
            InvoiceDraft? before = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
            Assert.IsNotNull(before);
            Assert.AreEqual(actor, before.CreatedBy);
            using HttpResponseMessage replay = await McpRequest(create, draftBearer, transport: transport);
            Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
            using JsonDocument replayResponse = await McpMessage(replay);
            Assert.AreEqual(id, replayResponse.RootElement.GetProperty("result").GetProperty("structuredContent")
                .GetProperty("draftId").GetGuid());
            Assert.AreEqual(before.ETag, (await drafts.RetrieveAsync(key.PartitionKey, key.RowKey))?.ETag);

            string retrieve = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "get_invoice_draft", arguments = new { draftId = id } },
            });
            using HttpResponseMessage saved = await McpRequest(retrieve, readBearer, transport: transport);
            Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
            using JsonDocument savedResponse = await McpMessage(saved);
            Assert.AreEqual(id, savedResponse.RootElement.GetProperty("result").GetProperty("structuredContent")
                .GetProperty("draftId").GetGuid());
        }
        finally
        {
            try
            {
                InvoiceDraft? owned = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
                if (owned != null)
                {
                    Assert.AreEqual(owner, owned.Biller);
                    Assert.AreEqual(actor, owned.CreatedBy);
                    Assert.AreEqual(group, owned.ManagementGroup);
                    Assert.AreEqual(id, owned.DraftId);
                    using JsonDocument data = JsonDocument.Parse(owned.DraftData);
                    Assert.AreEqual(ownedCustomer.ID, data.RootElement.GetProperty("customerId").GetGuid());
                    await drafts.DeleteAsync([owned], preconditionCheck: true);
                }
            }
            finally
            {
                Billee? customer = await customers.RetrieveAsync(customerPartition, customerRow);
                if (customer != null)
                {
                    Assert.AreEqual(owner, customer.Biller);
                    Assert.AreEqual(ownedCustomer.ID, customer.ID);
                    Assert.AreEqual(ownedCustomer.Name, customer.Name);
                    await customers.DeleteAsync([customer], preconditionCheck: true);
                }
            }
        }
    }

    private static async Task<HttpResponseMessage> McpRequest(string json, string? credential, bool origin = false, HttpClient? transport = null)
    {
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
