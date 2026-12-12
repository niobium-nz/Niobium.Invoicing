using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_scoped_MCP_OAuth_enforces_code_resource_and_biller_binding()
    {
        string? client = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_CLIENT_ID");
        string? publicPilotCommit = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_PUBLIC_PILOT_COMMIT");
        if (String.IsNullOrWhiteSpace(client) && String.IsNullOrWhiteSpace(publicPilotCommit))
        {
            using HttpResponseMessage disabled = await http.GetAsync("/.well-known/oauth-authorization-server");
            Assert.AreEqual(HttpStatusCode.NotFound, disabled.StatusCode, "The TEST authority must remain disabled until its pilot is configured.");
            return;
        }

        const string approvedOrigin = "https://staging.api.invoicing.niobium.co.nz";
        string issuer = String.IsNullOrWhiteSpace(client) ? approvedOrigin : Required("TEST_MCP_OAUTH_ISSUER");
        string resource = String.IsNullOrWhiteSpace(client) ? approvedOrigin + "/mcp" : Required("TEST_MCP_OAUTH_RESOURCE");
        Assert.IsTrue(issuer == approvedOrigin || issuer == approvedOrigin + "/", "The OAuth issuer must use the approved TEST host.");
        Assert.IsTrue(resource == approvedOrigin + "/mcp", "The MCP resource must use the approved TEST host.");
        string expectedCommit = verifiedTestCommit ?? throw new InvalidOperationException("The OAuth pilot requires a verified TEST deployment.");
        if (!String.IsNullOrWhiteSpace(publicPilotCommit))
            Assert.AreEqual(expectedCommit, publicPilotCommit, "Public discovery verification requires the selected deployed commit.");
        using HttpClient oauth = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(approvedOrigin),
            Timeout = http.Timeout,
        };
        using HttpResponseMessage health = await oauth.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using JsonDocument deployed = JsonDocument.Parse(await health.Content.ReadAsStreamAsync());
        Assert.AreEqual(expectedCommit, deployed.RootElement.GetProperty("commit").GetString(), "The OAuth host must report the tested deployment commit.");

        using HttpResponseMessage discovery = await oauth.GetAsync("/.well-known/oauth-authorization-server");
        Assert.AreEqual(HttpStatusCode.OK, discovery.StatusCode);
        using JsonDocument advertised = JsonDocument.Parse(await discovery.Content.ReadAsStreamAsync());
        Assert.IsTrue(advertised.RootElement.GetProperty("issuer").GetString() == issuer);
        Assert.IsTrue(advertised.RootElement.GetProperty("token_endpoint").GetString() == new Uri(new Uri(issuer), "/oauth/token").AbsoluteUri);
        Assert.IsTrue(advertised.RootElement.GetProperty("code_challenge_methods_supported")
            .EnumerateArray().Any(method => method.GetString() == "S256"));
        Assert.IsTrue(advertised.RootElement.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        using HttpResponseMessage protectedResource = await oauth.GetAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.AreEqual(HttpStatusCode.OK, protectedResource.StatusCode);
        using JsonDocument expectedResource = JsonDocument.Parse(await protectedResource.Content.ReadAsStreamAsync());
        Assert.IsTrue(expectedResource.RootElement.GetProperty("resource").GetString() == resource);
        Assert.IsTrue(expectedResource.RootElement.GetProperty("authorization_servers")[0].GetString() == issuer);

        if (String.IsNullOrWhiteSpace(client))
            return;
        Assert.IsTrue(configuredReferenceBiller.HasValue && configuredReferenceBiller == referenceBiller,
            "The OAuth pilot requires the explicitly configured TEST reference biller and invoice.");
        string callback = Required("TEST_MCP_OAUTH_CALLBACK");
        string? secret = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_CLIENT_SECRET");

        string state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        string verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        Dictionary<string, string?> query = new()
        {
            ["client_id"] = client,
            ["redirect_uri"] = "https://unregistered.example.invalid/callback",
            ["resource"] = resource,
            ["scope"] = InvoiceMcpReadRole,
            ["state"] = state,
            ["response_type"] = "code",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        };
        using HttpResponseMessage unregistered = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", query));
        Assert.AreEqual(HttpStatusCode.BadRequest, unregistered.StatusCode);
        Assert.IsNull(unregistered.Headers.Location);
        query["redirect_uri"] = callback;
        using HttpResponseMessage pending = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", query));
        Assert.AreEqual(HttpStatusCode.OK, pending.StatusCode);
        Assert.IsTrue(pending.Headers.CacheControl?.NoStore == true);
        string[] cookies = pending.Headers.GetValues("Set-Cookie").Where(value => value.StartsWith("__Host-invoicing-oauth-", StringComparison.Ordinal)).ToArray();
        Assert.HasCount(1, cookies);
        Assert.IsTrue(cookies[0].Contains("; secure", StringComparison.OrdinalIgnoreCase)
            && cookies[0].Contains("; httponly", StringComparison.OrdinalIgnoreCase));
        string cookie = cookies[0].Split(';', 2)[0];
        string form = await pending.Content.ReadAsStringAsync();
        Dictionary<string, string> login = new()
        {
            ["transaction"] = OAuthFormField(form, "transaction"),
            ["csrf"] = OAuthFormField(form, "csrf"),
        };
        // The cookie guard must deny the request before forwarding credentials to Identity.
        using HttpResponseMessage noCookie = await PostLoginAsync(null, "unused", "unused");
        Assert.AreEqual(HttpStatusCode.Forbidden, noCookie.StatusCode);
        using HttpResponseMessage signedIn = await PostLoginAsync(cookie,
            Required("TEST_MCP_OAUTH_LOGIN_ACCOUNT"), Required("TEST_MCP_OAUTH_LOGIN_PASSWORD"));
        Assert.AreEqual(HttpStatusCode.SeeOther, signedIn.StatusCode);
        Uri destination = signedIn.Headers.Location ?? throw new InvalidOperationException("Missing authorization callback.");
        Uri approved = new(callback);
        Assert.IsTrue(destination.IsAbsoluteUri && destination.GetLeftPart(UriPartial.Path) == approved.GetLeftPart(UriPartial.Path));
        var callbackFields = QueryHelpers.ParseQuery(destination.Query);
        var approvedFields = QueryHelpers.ParseQuery(approved.Query);
        Assert.HasCount(approvedFields.Count + 3, callbackFields);
        Assert.HasCount(1, callbackFields["code"]);
        Assert.IsTrue(callbackFields["state"].ToString() == state && callbackFields["iss"].ToString() == issuer);
        foreach (var field in approvedFields)
            Assert.IsTrue(callbackFields[field.Key].SequenceEqual(field.Value));
        string code = callbackFields["code"].ToString();
        Assert.IsFalse(String.IsNullOrWhiteSpace(code));

        using HttpResponseMessage wrongVerifier = await RedeemAsync(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));
        await AssertDeniedExchange(wrongVerifier, "invalid_grant");
        using HttpResponseMessage wrongResource = await RedeemAsync(verifier, "https://unregistered.example.invalid/mcp");
        await AssertDeniedExchange(wrongResource, "invalid_target");
        using HttpResponseMessage answer = await RedeemAsync(verifier);
        Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode);
        Assert.IsTrue(answer.Headers.CacheControl?.NoStore == true);
        using JsonDocument issued = JsonDocument.Parse(await answer.Content.ReadAsStreamAsync());
        Assert.AreEqual(InvoiceMcpReadRole, issued.RootElement.GetProperty("scope").GetString());
        string bearer = issued.RootElement.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("No scoped token was issued.");
        using HttpResponseMessage replay = await RedeemAsync(verifier);
        await AssertDeniedExchange(replay, "invalid_grant");

        using HttpResponseMessage owned = await ReadStatusAsync(referenceInvoice, bearer, oauth);
        Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
        using JsonDocument ownedStatus = await McpMessage(owned);
        Assert.IsTrue(ownedStatus.RootElement.GetProperty("result").TryGetProperty("structuredContent", out _));

        long foreignInvoice = await SeedInvoice(recipient: String.Empty);
        using HttpResponseMessage foreign = await ReadStatusAsync(foreignInvoice, bearer, oauth);
        Assert.AreEqual(HttpStatusCode.OK, foreign.StatusCode);
        using JsonDocument foreignStatus = await McpMessage(foreign);
        Assert.IsTrue(foreignStatus.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());

        string createDraft = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new
            {
                name = "create_invoice_draft",
                arguments = new
                {
                    draftId = Guid.NewGuid(),
                    draft = new
                    {
                        customerId = Guid.NewGuid(),
                        lines = new[] { new { subject = "Synthetic denied draft", quantity = 1, unitPriceCents = 100 } },
                    },
                },
            },
        });
        using HttpResponseMessage draftDenied = await McpRequest(createDraft, bearer, transport: oauth);
        Assert.AreEqual(HttpStatusCode.OK, draftDenied.StatusCode);
        using JsonDocument draftError = await McpMessage(draftDenied);
        JsonElement draftResult = draftError.RootElement.GetProperty("result");
        Assert.IsTrue(draftResult.GetProperty("isError").GetBoolean());
        Assert.IsTrue(draftResult.GetRawText().Contains("needs permission to create drafts", StringComparison.Ordinal));

        using HttpResponseMessage applicationApi = await LifecycleRequest(referenceInvoice, "status", null, bearer, referenceBiller, oauth);
        Assert.AreEqual(HttpStatusCode.Unauthorized, applicationApi.StatusCode);

        async Task<HttpResponseMessage> PostLoginAsync(string? browserCookie, string account, string password)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, "/oauth/login");
            if (browserCookie != null)
                request.Headers.TryAddWithoutValidation("Cookie", browserCookie);
            request.Content = new FormUrlEncodedContent([.. login, new("account", account), new("password", password)]);
            return await oauth.SendAsync(request);
        }

        async Task<HttpResponseMessage> RedeemAsync(string proof, string? requestedResource = null)
        {
            Dictionary<string, string> values = new()
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = callback,
                ["resource"] = requestedResource ?? resource, ["code_verifier"] = proof,
            };
            using HttpRequestMessage request = new(HttpMethod.Post, "/oauth/token");
            if (String.IsNullOrWhiteSpace(secret))
                values["client_id"] = client;
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(
                    WebUtility.UrlEncode(client) + ":" + WebUtility.UrlEncode(secret))));
            request.Content = new FormUrlEncodedContent(values);
            return await oauth.SendAsync(request);
        }
    }

    private static string OAuthFormField(string html, string name)
    {
        Match field = Regex.Match(html, $"name=\"{name}\" value=\"([A-Za-z0-9_-]{{43}})\"", RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        Assert.IsTrue(field.Success, "Expected an OAuth form field.");
        return field.Groups[1].Value;
    }

    private static Task<HttpResponseMessage> ReadStatusAsync(long invoiceId, string bearer, HttpClient transport) => McpRequest(JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "tools/call",
        @params = new { name = "get_invoice_status", arguments = new { invoiceId } },
    }), bearer, transport: transport);
}
