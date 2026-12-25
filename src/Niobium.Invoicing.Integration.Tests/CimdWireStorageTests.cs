using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class OAuthTransactionStorageTests
{
    private sealed class SyntheticClientMetadata(RSA key, string kid) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RSAParameters publicKey = key.ExportParameters(false);
            string? url = request.RequestUri?.AbsoluteUri;
            Assert.IsTrue(url is ChatGptCimd.ClientId or ChatGptCimd.KeySet);
            object response = url == ChatGptCimd.ClientId ? new
            {
                client_id = ChatGptCimd.ClientId,
                redirect_uris = new[] { ChatGptCimd.Callback },
                jwks_uri = ChatGptCimd.KeySet,
                token_endpoint_auth_method = "private_key_jwt",
                token_endpoint_auth_methods_supported = new[] { "none", "private_key_jwt" },
                token_endpoint_auth_signing_alg = "RS256",
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" },
            } : new
            {
                keys = new[] { new
                {
                    kty = "RSA", kid, alg = "RS256", use = "sig",
                    n = CimdBase64(publicKey.Modulus!),
                    e = CimdBase64(publicKey.Exponent!),
                } },
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static string CimdBase64(byte[] input)
        => Convert.ToBase64String(input).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string SignClientAssertion(RSA key, string kid, TestClock clock, string id, string audience)
    {
        string header = CimdBase64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid, typ = "JWT" }));
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        string payload = CimdBase64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = ChatGptCimd.ClientId, sub = ChatGptCimd.ClientId, aud = audience, jti = id, iat = now, exp = now + 120,
        }));
        string compact = header + "." + payload;
        return compact + "." + CimdBase64(key.SignData(Encoding.ASCII.GetBytes(compact), HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
    }

    [TestMethod]
    public async Task Signed_CIMD_code_refresh_and_revoke_require_fresh_proof_and_keep_the_same_consent_across_key_rotation()
    {
        const string issuer = OAuthChatGptSignedClient.TestIssuer;
        const string resource = issuer + "/mcp";
        const string scope = InvoiceMcpScopePolicy.Read;
        string verifier = new('q', 43);
        TestClock clock = new();
        Guid biller = Guid.NewGuid(), application = Guid.NewGuid();
        using RSA initial = RSA.Create(2048);
        using RSA replacement = RSA.Create(2048);
        TableServiceClient service = LocalStore();
        string table = "CimdWire" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            OAuthTransactionDomain Domain() => new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = table }, clock);
            OAuthTransactionDomain first = Domain(), second = Domain();
            using OAuthChatGptSignedClient firstAuthority = new(issuer, first, clock,
                new HttpClient(new SyntheticClientMetadata(initial, "first")));
            using OAuthChatGptSignedClient secondAuthority = new(issuer, second, clock,
                new HttpClient(new SyntheticClientMetadata(replacement, "second")));
            OAuthClientRegistration signed = new()
            {
                ClientId = OAuthChatGptSignedClient.ClientId, Type = OAuthClientType.ChatGptClientMetadataDocument,
                RedirectUris = [OAuthChatGptSignedClient.RedirectUri],
                AllowedScopes = scope + " " + InvoiceMcpScopePolicy.Draft,
            };
            OAuthClientRegistration existing = new()
            {
                ClientId = "existing-private-client", Type = OAuthClientType.Confidential,
                RedirectUris = ["https://old-client.example.invalid/callback"],
                AllowedScopes = scope, ClientSecretSha256 = new string('a', 64),
            };
            OAuthAuthorizationCodeFlow flow = new(first, resource, [signed, existing], 10, firstAuthority);
            OAuthAuthorizationCodeFlow nextFlow = new(second, resource, [signed, existing], 10, secondAuthority);
            Assert.IsTrue(flow.SupportsClientIdMetadataDocument);
            Assert.IsTrue(flow.SupportsRefresh);
            Assert.ThrowsExactly<ArgumentException>(() => new OAuthAuthorizationCodeFlow(first, resource, [signed, existing], 33, firstAuthority));
            Assert.ThrowsExactly<ArgumentException>(() => new OAuthAuthorizationCodeFlow(first, resource, [signed], 10));
            Assert.ThrowsExactly<ArgumentException>(() => new OAuthAuthorizationCodeFlow(first, "https://prod.example.invalid/mcp",
                [signed], 10, firstAuthority));

            InvoiceMcpOAuthTokenService tokens = new(issuer, resource, RandomNumberGenerator.GetBytes(32), 300, clock, [application]);
            DefaultHttpContext discoveryContext = new();
            JsonResult document = (JsonResult)new InvoiceMcpOAuthDiscovery(new InvoiceMcpOAuthMetadata(flow, tokens))
                .InvoiceMcpOAuthAuthorizationServer(discoveryContext.Request);
            JsonElement metadata = JsonSerializer.SerializeToElement(document.Value);
            Assert.IsTrue(metadata.GetProperty("client_id_metadata_document_supported").GetBoolean());
            Assert.IsTrue(metadata.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
            CollectionAssert.AreEquivalent(new[] { "private_key_jwt", "client_secret_basic", "client_secret_post" },
                metadata.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(v => v.GetString()).ToArray());
            CollectionAssert.AreEqual(new[] { "RS256" }, metadata.GetProperty("token_endpoint_auth_signing_alg_values_supported")
                .EnumerateArray().Select(v => v.GetString()).ToArray());
            JsonElement legacyMetadata = JsonSerializer.SerializeToElement(new InvoiceMcpOAuthMetadata(
                new OAuthAuthorizationCodeFlow(first, resource, [existing], 10), tokens).AuthorizationServer());
            Assert.IsFalse(legacyMetadata.TryGetProperty("client_id_metadata_document_supported", out _));

            var authorization = new OAuthAuthorizationRequest(signed.ClientId, signed.RedirectUris[0], resource, scope, "synthetic-state",
                ComputeS256Challenge(verifier));
            Assert.IsFalse((await flow.BeginAsync(authorization with { RedirectUri = "https://unapproved.example.invalid" },
                "code", "S256", default)).MayRedirect);
            OAuthLoginTicket? login = (await flow.BeginAsync(authorization, "code", "S256", default)).Ticket;
            Assert.IsNotNull(login);
            OAuthLoginAttempt? attempt = await first.BeginLoginAttemptAsync(login.Transaction, login.BrowserSecret, login.Csrf, default, application);
            Assert.IsNotNull(attempt);
            string? code = await first.AuthorizeAsync(login.Transaction, login.BrowserSecret, new(biller, biller, application, scope),
                attempt.Number, default);
            Assert.IsNotNull(code);

            Mock<IBillerRegistration> registration = new(MockBehavior.Strict);
            registration.Setup(p => p.CheckAsync(new BillerAccount(application, biller), It.IsAny<CancellationToken>()))
                .ReturnsAsync(RegistrationStatus.Active);
            InvoiceMcpOAuthToken endpoint = new(flow, tokens, registration.Object);
            InvoiceMcpOAuthToken next = new(nextFlow, tokens, registration.Object);
            Dictionary<string, string> request = new(StringComparer.Ordinal)
            {
                ["grant_type"] = "authorization_code", ["client_id"] = signed.ClientId, ["code"] = code,
                ["redirect_uri"] = signed.RedirectUris[0], ["resource"] = resource, ["code_verifier"] = verifier,
            };
            Error(await PostAsync(endpoint, request), "invalid_client");
            request["client_assertion_type"] = ChatGptCimd.AssertionType;
            Error(await PostAsync(endpoint, request), "invalid_request");
            request["client_assertion"] = SignClientAssertion(initial, "first", clock, "code-invalid-pkce", issuer);
            Error(await PostAsync(endpoint, [.. request, new("client_secret", "synthetic")]), "invalid_request");
            Error(await PostAsync(endpoint, [.. request, new("client_assertion", request["client_assertion"])]), "invalid_request");
            Error(await PostAsync(endpoint, request.Where(x => x.Key != "client_id"), basic: "Basic Zm9vOmJhcg=="), "invalid_request");
            request["code_verifier"] = new string('r', 43);
            Error(await PostAsync(endpoint, request), "invalid_grant");
            request["code_verifier"] = verifier;
            Error(await PostAsync(endpoint, request), "invalid_client"); // same assertion already consumed
            request["client_assertion"] = SignClientAssertion(initial, "first", clock, "code-fresh", issuer + "/oauth/token");
            request.Remove("client_id"); // the signed subject selects the single known CIMD client
            InvoiceMcpAccessToken issued = Token(await PostAsync(endpoint, request));
            Assert.IsNotNull(issued.RefreshToken);
            Assert.AreEqual(scope, issued.Scope);
            Assert.IsNotNull(await tokens.AuthenticateAsync(issued.AccessToken));
            Error(await PostAsync(endpoint, request), "invalid_client");

            Dictionary<string, string> refresh = new(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token", ["client_id"] = signed.ClientId,
                ["refresh_token"] = issued.RefreshToken, ["resource"] = resource,
                ["client_assertion_type"] = ChatGptCimd.AssertionType,
                ["client_assertion"] = SignClientAssertion(replacement, "second", clock, "renew-fresh", issuer),
            };
            // Independent worker and new published key; original family binding
            // survives, old consent does not grow with client capabilities.
            clock.Advance(TimeSpan.FromSeconds(1));
            InvoiceMcpAccessToken renewed = Token(await PostAsync(next, refresh));
            Assert.IsNotNull(renewed.RefreshToken);
            Assert.AreEqual(scope, renewed.Scope);
            Assert.AreNotEqual(issued.RefreshToken, renewed.RefreshToken);
            Error(await PostAsync(next, refresh), "invalid_client");
            refresh["refresh_token"] = renewed.RefreshToken;
            refresh["scope"] = scope + " " + InvoiceMcpScopePolicy.Draft;
            refresh["client_assertion"] = SignClientAssertion(replacement, "second", clock, "renew-broader", issuer);
            Error(await PostAsync(next, refresh), "invalid_scope");

            Dictionary<string, string> revoke = new(StringComparer.Ordinal)
            {
                ["client_id"] = signed.ClientId, ["token"] = renewed.RefreshToken,
                ["client_assertion_type"] = ChatGptCimd.AssertionType,
                ["client_assertion"] = SignClientAssertion(replacement, "second", clock, "wrong-audience", issuer + "/oauth/token"),
            };
            Error(await PostAsync(next, revoke, revoke: true), "invalid_client");
            revoke["client_assertion"] = SignClientAssertion(replacement, "second", clock, "revoke-fresh", issuer + "/oauth/revoke");
            Assert.IsInstanceOfType<OkResult>(await PostAsync(next, revoke, revoke: true));
            Error(await PostAsync(next, revoke, revoke: true), "invalid_client");
            refresh.Remove("scope");
            refresh["client_assertion"] = SignClientAssertion(replacement, "second", clock, "revoked-family", issuer);
            Error(await PostAsync(next, refresh), "invalid_grant");

            static InvoiceMcpAccessToken Token(IActionResult result)
            {
                Assert.IsInstanceOfType<JsonResult>(result);
                JsonResult json = (JsonResult)result;
                Assert.IsNull(json.StatusCode);
                Assert.IsInstanceOfType<InvoiceMcpAccessToken>(json.Value);
                return (InvoiceMcpAccessToken)json.Value!;
            }

            static void Error(IActionResult result, string expected)
            {
                Assert.IsInstanceOfType<JsonResult>(result);
                JsonResult json = (JsonResult)result;
                Assert.AreEqual(400, json.StatusCode);
                Assert.AreEqual(expected, JsonSerializer.SerializeToElement(json.Value).GetProperty("error").GetString());
            }

            static async Task<IActionResult> PostAsync(InvoiceMcpOAuthToken target, IEnumerable<KeyValuePair<string, string>> fields,
                bool revoke = false, string? basic = null)
            {
                using FormUrlEncodedContent content = new(fields);
                using Stream body = await content.ReadAsStreamAsync();
                DefaultHttpContext context = new();
                context.Request.Method = "POST";
                context.Request.ContentType = content.Headers.ContentType!.ToString();
                context.Request.ContentLength = content.Headers.ContentLength;
                context.Request.Body = body;
                if (basic != null)
                    context.Request.Headers.Authorization = basic;
                IActionResult answer = revoke ? await target.InvoiceMcpOAuthRevoke(context.Request, default)
                    : await target.Run(context.Request, default);
                Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
                return answer;
            }
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }
}
