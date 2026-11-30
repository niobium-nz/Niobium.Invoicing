using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private const string InvoiceMcpReadRole = "invoicing.mcp.read";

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

    private static async Task<HttpResponseMessage> McpRequest(string json, string? credential, bool origin = false)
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
        return await http.SendAsync(request);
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
