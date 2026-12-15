using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Niobium.Identity;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    // Only the next reviewed workflow sets this input. Keep the existing assertions for the
    // current deployment until that same workflow is installed.
    private static bool PublicRegistration => Environment.GetEnvironmentVariable("TEST_IDENTITY_APPLICATION_ID") != null;
    private static string FirstAssertion => Required(PublicRegistration ? "TEST_IDENTITY_FIRST_ASSERTION" : "TEST_IDENTITY_MAPPED_ASSERTION");

    private static Guid TestSubject(string assertion)
    {
        JsonWebToken token = new(assertion);
        Assert.IsTrue(token.TryGetPayloadValue(ClaimTypes.Sid, out string? subject)
            && Guid.TryParse(subject, out _) && subject != Guid.Empty.ToString());
        return Guid.Parse(subject!);
    }

    // This suite's ClassInitialize already pins the exact TEST host, commit and environment.
    // Use short-lived synthetic TEST assertions from the runner. Never log a form or token.
    [TestMethod]
    public async Task Test_identity_exchange_reads_only_the_authenticated_billers_invoice()
    {
        string resource = Required("TEST_IDENTITY_EXCHANGE_RESOURCE");
        string assertion = FirstAssertion;
        if (PublicRegistration)
        {
            await VerifyBillerAccessAsync(assertion, Required("TEST_IDENTITY_SECOND_ASSERTION"));
            return;
        }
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
    public async Task Test_second_identity_has_only_its_own_authority()
    {
        if (PublicRegistration)
        {
            await VerifyBillerAccessAsync(Required("TEST_IDENTITY_SECOND_ASSERTION"), FirstAssertion);
            return;
        }
        using HttpResponseMessage denied = await Exchange(Required("TEST_IDENTITY_UNMAPPED_ASSERTION"),
            Required("TEST_IDENTITY_EXCHANGE_RESOURCE"));
        await AssertDeniedExchange(denied, "invalid_grant");
    }

    [TestMethod]
    public async Task Test_exchange_denies_an_unregistered_resource()
    {
        using HttpResponseMessage denied = await Exchange(FirstAssertion,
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

    private static async Task VerifyBillerAccessAsync(string assertion, string other)
    {
        Guid app = Guid.Parse(Required("TEST_IDENTITY_APPLICATION_ID"));
        Guid owner = TestSubject(assertion);
        Guid stranger = TestSubject(other);
        Assert.AreNotEqual(owner, stranger);
        string resource = Required("TEST_IDENTITY_EXCHANGE_RESOURCE");
        using HttpResponseMessage wrongGroup = await Exchange(assertion, resource, Guid.NewGuid());
        await AssertDeniedExchange(wrongGroup, "invalid_grant");
        using HttpResponseMessage invalid = await Exchange("invalid-test-assertion", resource);
        await AssertDeniedExchange(invalid, "invalid_grant");
        using HttpResponseMessage excessive = await Exchange(assertion, resource, scope: InvoiceMcpDraftRole);
        await AssertDeniedExchange(excessive, "invalid_scope");

        using HttpResponseMessage initial = await Exchange(assertion, resource);
        if (initial.StatusCode != HttpStatusCode.OK)
        {
            await AssertDeniedExchange(initial, "registration_required");
            using HttpResponseMessage saved = await RegisterAsync("Synthetic TEST biller");
            Assert.IsTrue(saved.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
            using HttpResponseMessage retry = await RegisterAsync("Synthetic TEST biller");
            Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
            using HttpResponseMessage conflict = await RegisterAsync("Conflicting TEST biller");
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        using HttpResponseMessage exchange = await Exchange(assertion, resource);
        Assert.AreEqual(HttpStatusCode.OK, exchange.StatusCode);
        Assert.IsTrue(exchange.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await exchange.Content.ReadAsStreamAsync());
        Assert.AreEqual("Bearer", payload.RootElement.GetProperty("token_type").GetString());
        Assert.AreEqual(TokenExchangeProtocol.AccessTokenType, payload.RootElement.GetProperty("issued_token_type").GetString());
        string token = payload.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("No application token was issued.");
        JsonWebToken issued = new(token);
        Assert.AreEqual(resource, issued.GetPayloadValue<string>("NB-InvoicingExchangeResource"));
        Assert.IsTrue(Guid.Parse(issued.GetPayloadValue<string>("NB-IdentitySubject")) == owner);
        Assert.IsTrue(Guid.Parse(issued.GetPayloadValue<string>("NB-IdentityApplication")) == app);

        long invoice = await SeedInvoice(owner, app, String.Empty);
        using HttpResponseMessage owned = await LifecycleRequest(invoice, "status", null, token, owner);
        Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
        using HttpResponseMessage mcp = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", token);
        Assert.AreEqual(HttpStatusCode.Forbidden, mcp.StatusCode);
        long unrelated = await SeedInvoice(stranger, app, String.Empty);
        var before = (await Read(unrelated, stranger)).ETag;
        using HttpResponseMessage read = await LifecycleRequest(unrelated, "status", null, token, stranger);
        Assert.AreEqual(HttpStatusCode.Forbidden, read.StatusCode);
        using HttpResponseMessage edit = await LifecycleRequest(unrelated, "cancel",
            new CancelInvoiceRequest { Operation = Guid.NewGuid(), Reason = "Synthetic TEST denial" }, token, stranger);
        Assert.AreEqual(HttpStatusCode.Forbidden, edit.StatusCode);
        IssueInvoiceRequest request = Request(unrelated);
        request.BillerID = stranger;
        request.Tenant = app;
        using HttpResponseMessage denied = await Post(request, token);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual(before, (await Read(unrelated, stranger)).ETag);

        request = Request(invoice);
        request.BillerID = owner;
        request.Tenant = app;
        using HttpResponseMessage result = await Post(request, token);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(app, (await Read(invoice, owner)).GetGuid(nameof(Invoice.Tenant)));

        async Task<HttpResponseMessage> RegisterAsync(string name)
        {
            using HttpRequestMessage registration = new(HttpMethod.Post, "/biller/registration");
            registration.Headers.Authorization = new AuthenticationHeaderValue("Bearer", assertion);
            registration.Headers.Add("X-Invoicing-Application", app.ToString("D"));
            registration.Content = JsonContent.Create(new
            {
                businessName = name, country = "NZ", currency = "NZD", culture = "en-NZ", timeZone = "Pacific/Auckland"
            });
            return await http.SendAsync(registration);
        }
    }

    private static async Task<HttpResponseMessage> Exchange(string assertion, string resource, Guid? app = null, string? scope = null)
    {
        Dictionary<string, string> parameters = new(TokenExchangeProtocol.CreateParameters(
            Required("TEST_IDENTITY_EXCHANGE_CLIENT_ID"), assertion, resource));
        if (scope != null)
            parameters.Add("scope", scope);
        using HttpRequestMessage request = new(HttpMethod.Post, "/token") { Content = new FormUrlEncodedContent(parameters) };
        if (PublicRegistration)
            request.Headers.Add("X-Invoicing-Application", app?.ToString("D") ?? Required("TEST_IDENTITY_APPLICATION_ID"));
        return await http.SendAsync(request);
    }
}
