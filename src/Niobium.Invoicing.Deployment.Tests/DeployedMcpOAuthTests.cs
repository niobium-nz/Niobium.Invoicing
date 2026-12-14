using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Data.Tables;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_scoped_MCP_OAuth_enforces_code_resource_and_biller_binding()
    {
        string? client = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_CLIENT_ID");
        string? publicPilotCommit = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_PUBLIC_PILOT_COMMIT");
        // Pin the public destination independently of deployment inputs before using any credentials.
        const string approvedOrigin = "https://test.api.invoicing.niobium.co.nz";
        const string resource = approvedOrigin + "/mcp";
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

        if (String.IsNullOrWhiteSpace(client) && String.IsNullOrWhiteSpace(publicPilotCommit))
        {
            const string discoveryPath = "/.well-known/oauth-authorization-server";
            using HttpResponseMessage disabled = await http.GetAsync(discoveryPath);
            using HttpResponseMessage publicDiscovery = await oauth.GetAsync(discoveryPath);
            Assert.AreEqual(HttpStatusCode.NotFound, disabled.StatusCode, "The TEST authority must remain disabled until its pilot is configured.");
            Assert.AreEqual(HttpStatusCode.NotFound, publicDiscovery.StatusCode, "Public TEST discovery must also be disabled.");
            using HttpResponseMessage resourceDiscovery = await oauth.GetAsync("/.well-known/oauth-protected-resource/mcp");
            Assert.AreEqual(HttpStatusCode.NotFound, resourceDiscovery.StatusCode, "Disabled OAuth must not advertise a legacy provider.");
            Assert.IsTrue(publicDiscovery.Headers.CacheControl?.NoStore == true);
            Assert.IsTrue(resourceDiscovery.Headers.CacheControl?.NoStore == true);
            using HttpResponseMessage anonymous = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", null, transport: oauth);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.AreEqual("Bearer", anonymous.Headers.WwwAuthenticate.Single().ToString());
            TestContext.WriteLine("MCP OAuth authority disabled. Discovery returned HTTP 404.");
            return;
        }

        using HttpResponseMessage challenge = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", null, transport: oauth);
        Assert.AreEqual(HttpStatusCode.Unauthorized, challenge.StatusCode);
        AuthenticationHeaderValue bearerChallenge = challenge.Headers.WwwAuthenticate.Single();
        Assert.AreEqual("Bearer", bearerChallenge.Scheme);
        Assert.IsNotNull(bearerChallenge.Parameter);
        string metadata = approvedOrigin + "/.well-known/oauth-protected-resource/mcp";
        Assert.IsTrue(bearerChallenge.Parameter.Contains($"resource_metadata=\"{metadata}\"", StringComparison.Ordinal));
        Assert.IsTrue(bearerChallenge.Parameter.Contains($"scope=\"{InvoiceMcpReadRole} {InvoiceMcpDraftRole}\"", StringComparison.Ordinal));

        using HttpResponseMessage discovery = await oauth.GetAsync("/.well-known/oauth-authorization-server");
        Assert.AreEqual(HttpStatusCode.OK, discovery.StatusCode);
        using JsonDocument advertised = JsonDocument.Parse(await discovery.Content.ReadAsStreamAsync());
        Assert.IsTrue(advertised.RootElement.GetProperty("issuer").GetString() == approvedOrigin);
        Assert.AreEqual(approvedOrigin + "/oauth/authorize", advertised.RootElement.GetProperty("authorization_endpoint").GetString());
        Assert.IsTrue(advertised.RootElement.GetProperty("token_endpoint").GetString() == approvedOrigin + "/oauth/token");
        Assert.IsTrue(advertised.RootElement.GetProperty("code_challenge_methods_supported")
            .EnumerateArray().Any(method => method.GetString() == "S256"));
        Assert.IsTrue(advertised.RootElement.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        using HttpResponseMessage protectedResource = await oauth.GetAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.AreEqual(HttpStatusCode.OK, protectedResource.StatusCode);
        using JsonDocument expectedResource = JsonDocument.Parse(await protectedResource.Content.ReadAsStreamAsync());
        Assert.IsTrue(expectedResource.RootElement.GetProperty("resource").GetString() == resource);
        Assert.IsTrue(expectedResource.RootElement.GetProperty("authorization_servers")[0].GetString() == approvedOrigin);

        if (String.IsNullOrWhiteSpace(client))
        {
            TestContext.WriteLine("MCP OAuth public discovery verified without client credentials.");
            return;
        }
        Assert.IsTrue(configuredReferenceBiller.HasValue && configuredReferenceBiller == referenceBiller,
            "The OAuth pilot requires the explicitly configured TEST reference biller and invoice.");
        string callback = Required("TEST_MCP_OAUTH_CALLBACK");
        string? secret = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_CLIENT_SECRET");

        string verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        Dictionary<string, string?> query = AuthorizeQuery(verifier, InvoiceMcpReadRole);
        query["redirect_uri"] = "https://unregistered.example.invalid/callback";
        using HttpResponseMessage unregistered = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", query));
        Assert.AreEqual(HttpStatusCode.BadRequest, unregistered.StatusCode);
        Assert.IsNull(unregistered.Headers.Location);
        query["redirect_uri"] = callback;
        string code = await SignInAsync(query, checkMissingCookie: true);

        using HttpResponseMessage wrongVerifier = await RedeemAsync(code, Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));
        await AssertDeniedExchange(wrongVerifier, "invalid_grant");
        using HttpResponseMessage wrongResource = await RedeemAsync(code, verifier, "https://unregistered.example.invalid/mcp");
        await AssertDeniedExchange(wrongResource, "invalid_target");
        using HttpResponseMessage answer = await RedeemAsync(code, verifier);
        string bearer = await ExpectOAuthTokenAsync(answer, InvoiceMcpReadRole);
        using HttpResponseMessage replay = await RedeemAsync(code, verifier);
        await AssertDeniedExchange(replay, "invalid_grant");

        using HttpResponseMessage owned = await ReadStatusAsync(referenceInvoice, bearer, oauth);
        Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
        using JsonDocument ownedStatus = await McpMessage(owned);
        Assert.IsTrue(ownedStatus.RootElement.GetProperty("result").TryGetProperty("structuredContent", out _));

        TableEntity reference = await Read(referenceInvoice, referenceBiller);
        Guid group = reference.GetGuid(nameof(Invoice.Tenant)) ?? Guid.Empty;
        Assert.AreNotEqual(Guid.Empty, group, "The configured TEST reference requires a management group.");
        string? currency = reference.GetString(nameof(Invoice.GrandTotalCurrency));
        Assert.IsTrue(currency is "NZD" or "AUD", "The TEST reference requires a supported currency.");
        long foreignBiller = await SeedInvoice(issuer: Guid.NewGuid(), group: group, recipient: String.Empty);
        long foreignGroup = await SeedInvoice(issuer: referenceBiller, group: Guid.NewGuid(), recipient: String.Empty);
        foreach (long unrelated in new[] { foreignBiller, foreignGroup })
        {
            using HttpResponseMessage foreign = await ReadStatusAsync(unrelated, bearer, oauth);
            Assert.AreEqual(HttpStatusCode.OK, foreign.StatusCode);
            using JsonDocument foreignStatus = await McpMessage(foreign);
            JsonElement denied = foreignStatus.RootElement.GetProperty("result");
            Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
            Assert.IsFalse(denied.TryGetProperty("structuredContent", out _));
        }

        using HttpResponseMessage applicationApi = await LifecycleRequest(referenceInvoice, "status", null, bearer, referenceBiller, oauth);
        Assert.AreEqual(HttpStatusCode.Unauthorized, applicationApi.StatusCode);

        string draftScope = InvoiceMcpReadRole + " " + InvoiceMcpDraftRole;
        string draftVerifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        string draftCode = await SignInAsync(AuthorizeQuery(draftVerifier, draftScope), checkMissingCookie: false);
        using HttpResponseMessage draftAnswer = await RedeemAsync(draftCode, draftVerifier);
        string draftBearer = await ExpectOAuthTokenAsync(draftAnswer, draftScope);
        JsonWebToken mapped = new(Required("TEST_IDENTITY_MAPPED_ASSERTION"));
        Assert.IsTrue(mapped.TryGetPayloadValue(ClaimTypes.Sid, out string? identitySubject));
        Assert.IsTrue(Guid.TryParse(identitySubject, out Guid actor) && actor != Guid.Empty,
            "The mapped Identity assertion must identify the test account.");
        foreach (string accessToken in new[] { bearer, draftBearer })
        {
            Assert.IsTrue(Guid.TryParse(new JsonWebToken(accessToken).Subject, out Guid subject) && subject == actor,
                "Each grant must identify the independently authenticated Identity account.");
        }
        await VerifyMcpDraftAsync(referenceBiller, group, actor, bearer, draftBearer, oauth, currency);
        TestContext.WriteLine("MCP OAuth sign-in, code redemption, ownership and all four scoped tools verified with the registered TEST client.");

        Dictionary<string, string?> AuthorizeQuery(string proof, string scope) => new()
        {
            ["client_id"] = client,
            ["redirect_uri"] = callback,
            ["resource"] = resource,
            ["scope"] = scope,
            ["state"] = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
            ["response_type"] = "code",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(proof))),
            ["code_challenge_method"] = "S256",
        };

        async Task<string> SignInAsync(Dictionary<string, string?> authorization, bool checkMissingCookie)
        {
            using HttpResponseMessage pending = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", authorization));
            Assert.AreEqual(HttpStatusCode.OK, pending.StatusCode);
            Assert.IsTrue(pending.Headers.CacheControl?.NoStore == true);
            string[] cookies = pending.Headers.GetValues("Set-Cookie")
                .Where(value => value.StartsWith("__Host-invoicing-oauth-", StringComparison.Ordinal)).ToArray();
            Assert.HasCount(1, cookies);
            Assert.IsTrue(cookies[0].Contains("; secure", StringComparison.OrdinalIgnoreCase)
                && cookies[0].Contains("; httponly", StringComparison.OrdinalIgnoreCase));
            string form = await pending.Content.ReadAsStringAsync();
            Dictionary<string, string> login = new()
            {
                ["transaction"] = OAuthFormField(form, "transaction"),
                ["csrf"] = OAuthFormField(form, "csrf"),
            };
            if (checkMissingCookie)
            {
                using HttpResponseMessage noCookie = await PostLoginAsync(login, null, "unused", "unused");
                Assert.AreEqual(HttpStatusCode.Forbidden, noCookie.StatusCode);
            }
            using HttpResponseMessage signedIn = await PostLoginAsync(login, cookies[0].Split(';', 2)[0],
                Required("TEST_MCP_OAUTH_LOGIN_ACCOUNT"), Required("TEST_MCP_OAUTH_LOGIN_PASSWORD"));
            Assert.AreEqual(HttpStatusCode.SeeOther, signedIn.StatusCode);
            Uri destination = signedIn.Headers.Location ?? throw new InvalidOperationException("Missing authorization callback.");
            Uri approved = new(callback);
            Assert.IsTrue(destination.IsAbsoluteUri && destination.GetLeftPart(UriPartial.Path) == approved.GetLeftPart(UriPartial.Path));
            var callbackFields = QueryHelpers.ParseQuery(destination.Query);
            var approvedFields = QueryHelpers.ParseQuery(approved.Query);
            Assert.HasCount(approvedFields.Count + 3, callbackFields);
            Assert.HasCount(1, callbackFields["code"]);
            Assert.IsTrue(callbackFields["state"].ToString() == authorization["state"] && callbackFields["iss"].ToString() == approvedOrigin);
            foreach (var field in approvedFields)
                Assert.IsTrue(callbackFields[field.Key].SequenceEqual(field.Value));
            string authorizationCode = callbackFields["code"].ToString();
            Assert.IsFalse(String.IsNullOrWhiteSpace(authorizationCode));
            return authorizationCode;
        }

        async Task<HttpResponseMessage> PostLoginAsync(Dictionary<string, string> login, string? browserCookie, string account, string password)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, "/oauth/login");
            if (browserCookie != null)
                request.Headers.TryAddWithoutValidation("Cookie", browserCookie);
            request.Content = new FormUrlEncodedContent([.. login, new("account", account), new("password", password)]);
            return await oauth.SendAsync(request);
        }

        async Task<HttpResponseMessage> RedeemAsync(string authorizationCode, string proof, string? requestedResource = null)
        {
            Dictionary<string, string> values = new()
            {
                ["grant_type"] = "authorization_code", ["code"] = authorizationCode, ["redirect_uri"] = callback,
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

    private static async Task<string> ExpectOAuthTokenAsync(HttpResponseMessage response, string scope)
    {
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        using JsonDocument token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.AreEqual(scope, token.RootElement.GetProperty("scope").GetString());
        return token.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("No scoped token was issued.");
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
