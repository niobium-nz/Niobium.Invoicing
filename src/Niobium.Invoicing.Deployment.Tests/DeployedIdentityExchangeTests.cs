using System.Net;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Niobium.Identity;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    // This suite's ClassInitialize already pins the exact TEST host, commit and environment.
    // Use short-lived synthetic TEST assertions from the runner. Never log a form or token.
    [TestMethod]
    public async Task Test_identity_exchange_reads_only_the_mapped_reference_invoice()
    {
        string resource = Required("TEST_IDENTITY_EXCHANGE_RESOURCE");
        string assertion = Required("TEST_IDENTITY_MAPPED_ASSERTION");
        using HttpResponseMessage mapped = await Exchange(assertion, resource);
        Assert.AreEqual(HttpStatusCode.OK, mapped.StatusCode);
        Assert.IsTrue(mapped.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await mapped.Content.ReadAsStreamAsync());
        Assert.AreEqual("Bearer", payload.RootElement.GetProperty("token_type").GetString());
        Assert.AreEqual(TokenExchangeProtocol.AccessTokenType, payload.RootElement.GetProperty("issued_token_type").GetString());
        string token = payload.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("The mapped TEST exchange returned no access token.");
        Assert.AreEqual(resource, new JsonWebToken(token).GetPayloadValue<string>("NB-InvoicingExchangeResource"));

        using HttpResponseMessage owned = await LifecycleRequest(referenceInvoice, "status", null, token, referenceBiller);
        Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
        using HttpResponseMessage unrelated = await LifecycleRequest(referenceInvoice, "status", null, token, Guid.NewGuid());
        Assert.AreEqual(HttpStatusCode.Forbidden, unrelated.StatusCode);
        using HttpResponseMessage mcp = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", token);
        Assert.AreEqual(HttpStatusCode.Forbidden, mcp.StatusCode);
    }

    [TestMethod]
    public async Task Test_unmapped_identity_is_denied_without_issuing_an_application_token()
    {
        using HttpResponseMessage denied = await Exchange(Required("TEST_IDENTITY_UNMAPPED_ASSERTION"),
            Required("TEST_IDENTITY_EXCHANGE_RESOURCE"));
        await AssertDeniedExchange(denied, "invalid_grant");
    }

    [TestMethod]
    public async Task Test_exchange_denies_a_mapped_identity_for_an_unregistered_resource()
    {
        using HttpResponseMessage denied = await Exchange(Required("TEST_IDENTITY_MAPPED_ASSERTION"),
            "https://unregistered-resource.example.invalid/invoicing");
        await AssertDeniedExchange(denied, "invalid_target");
    }

    private static async Task AssertDeniedExchange(HttpResponseMessage denied, string expectedError)
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.IsTrue(denied.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await denied.Content.ReadAsStreamAsync());
        Assert.AreEqual(expectedError, payload.RootElement.GetProperty("error").GetString());
        Assert.IsFalse(payload.RootElement.TryGetProperty("access_token", out _));
    }

    private static async Task<HttpResponseMessage> Exchange(string assertion, string resource)
    {
        using FormUrlEncodedContent form = new(TokenExchangeProtocol.CreateParameters(
            Required("TEST_IDENTITY_EXCHANGE_CLIENT_ID"), assertion, resource));
        return await http.PostAsync("/token", form);
    }
}
