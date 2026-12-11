using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Primitives;
using Moq;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Invoicing.Server.Authentication;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceOAuthTests
{
    [TestMethod]
    public async Task Exchange_resolves_business_identity_without_reusing_the_application_GUID()
    {
        using Fixture f = new();
        OAuthBusinessGrant grant = await f.Tokens.ExchangeAsync(f.Assertion(), f.Client, f.Settings.Resource,
            InvoiceOAuthOptions.ReadScope + " " + InvoiceOAuthOptions.DraftScope, default);
        Assert.AreEqual(f.Subject, grant.Subject);
        Assert.AreEqual(f.Biller, grant.Biller);
        Assert.AreEqual(f.Group, grant.ManagementGroup);
        Assert.AreNotEqual(f.Settings.IdentityApplicationId, grant.ManagementGroup);
        Assert.AreEqual(InvoiceOAuthOptions.ReadScope, grant.Scope);
        TokenExchangeResponse result = f.Tokens.Issue(grant, f.Client);
        ClaimsPrincipal? principal = await f.Tokens.ValidateAsync(result.AccessToken, default);
        Assert.IsNotNull(principal);
        Assert.AreEqual(f.Biller.ToString(), principal.FindFirstValue(ClaimTypes.Sid));
        Assert.AreEqual(f.Group.ToString(), principal.FindFirstValue(ClaimTypes.GroupSid));
        Assert.AreEqual(f.Subject.ToString(), principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.IsTrue(principal.IsInRole(InvoiceOAuthOptions.ReadScope));
        Assert.IsFalse(principal.IsInRole(InvoiceOAuthOptions.DraftScope));
        Assert.AreEqual(600, result.ExpiresIn);
        f.Settings.Billers[0].AllowedScopes = [InvoiceOAuthOptions.ReadScope, InvoiceOAuthOptions.DraftScope];
        grant = f.Policy.Resolve(f.Subject, f.Client, InvoiceOAuthOptions.ReadScope + " " + InvoiceOAuthOptions.DraftScope);
        principal = await f.Tokens.ValidateAsync(f.Tokens.Issue(grant, f.Client).AccessToken, default);
        Assert.IsTrue(principal!.IsInRole(InvoiceOAuthOptions.DraftScope));
        f.Client.AllowedScopes = [InvoiceOAuthOptions.ReadScope];
        Assert.AreEqual(InvoiceOAuthOptions.ReadScope, f.Policy.Resolve(f.Subject, f.Client, grant.Scope).Scope);
    }

    [TestMethod]
    [DataRow("issuer")]
    [DataRow("audience")]
    [DataRow("application")]
    [DataRow("expired")]
    [DataRow("future")]
    [DataRow("key")]
    [DataRow("algorithm")]
    [DataRow("subject")]
    public async Task Untrusted_identity_assertions_do_not_acquire_a_business_grant(string variant)
    {
        using Fixture f = new();
        InvoiceOAuthException error = await Assert.ThrowsExactlyAsync<InvoiceOAuthException>(() =>
            f.Tokens.ExchangeAsync(f.Assertion(variant), f.Client, f.Settings.Resource, null, default));
        Assert.AreEqual(variant == "subject" ? "access_denied" : "invalid_grant", error.Error);
    }

    [TestMethod]
    [DataRow("issuer")]
    [DataRow("resource")]
    [DataRow("application")]
    [DataRow("endpoint")]
    [DataRow("key")]
    [DataRow("lifetime")]
    [DataRow("clients")]
    [DataRow("duplicate-client")]
    [DataRow("grant")]
    [DataRow("callback")]
    [DataRow("reserved-callback")]
    [DataRow("secret")]
    [DataRow("auth-method")]
    [DataRow("scopes")]
    [DataRow("biller")]
    [DataRow("duplicate-subject")]
    [DataRow("conflicting-group")]
    public void Invalid_configuration_fails_closed(string variant)
    {
        using Fixture f = new();
        Assert.IsTrue(f.Settings.IsValid());
        switch (variant)
        {
            case "issuer": f.Settings.Issuer += "/"; break;
            case "resource": f.Settings.Resource += "/"; break;
            case "application": f.Settings.IdentityApplicationId = Guid.Empty; break;
            case "endpoint": f.Settings.IdentityAuthenticationEndpoint = "http://identity.example.invalid/auth"; break;
            case "key": f.Settings.AccessTokenSigningKey = "not base64"; break;
            case "lifetime": f.Settings.TokenLifetimeSeconds = 3600; break;
            case "clients": f.Settings.Clients = []; break;
            case "duplicate-client": f.Settings.Clients = [f.Client, f.Client]; break;
            case "grant": f.Client.AllowedGrantTypes = ["password"]; break;
            case "callback": f.Client.RedirectUris = []; break;
            case "reserved-callback": f.Client.RedirectUris = [Fixture.Callback + "?code=existing"]; break;
            case "secret": f.Client.SecretHash = Convert.ToBase64String(new byte[32]); break;
            case "auth-method": f.Client.TokenEndpointAuthMethod = "unknown"; break;
            case "scopes": f.Client.AllowedScopes = ["payments.write"]; break;
            case "biller": f.Settings.Billers[0].BillerId = Guid.Empty; break;
            case "duplicate-subject": f.Settings.Billers = [f.Settings.Billers[0], f.Settings.Billers[0]]; break;
            case "conflicting-group": f.Settings.Billers = [f.Settings.Billers[0], new InvoiceOAuthBiller
                { SubjectId = Guid.NewGuid(), BillerId = f.Biller, ManagementGroupId = Guid.NewGuid(), AllowedScopes = [InvoiceOAuthOptions.ReadScope] }]; break;
        }
        Assert.IsFalse(f.Settings.IsValid());
        Assert.ThrowsExactly<InvoiceOAuthException>(() => _ = f.Policy.Settings);
        f.Settings.Enabled = false;
        Assert.IsTrue(f.Settings.IsValid());
    }

    [TestMethod]
    public void Configuration_round_trip_and_policy_reject_unknown_or_unbound_requests()
    {
        using Fixture f = new();
        InvoiceOAuthOptions copy = new();
        copy.Load(null);
        copy.Load(JsonSerializer.Serialize(f.Settings));
        Assert.IsTrue(copy.IsValid());
        Assert.ThrowsExactly<InvalidOperationException>(() => copy.Load("null"));
        Assert.ThrowsExactly<JsonException>(() => copy.Load("not-json"));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Client("unknown", InvoiceOAuthOptions.CodeGrant));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Client(f.Client.ClientId, "refresh_token"));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Resource(f.Settings.Resource + "/"));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Authorization(f.Client, Fixture.Callback + "/", f.Settings.Resource,
            null, "state", Fixture.Challenge, "S256"));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Authorization(f.Client, Fixture.Callback, f.Settings.Resource,
            null, "state", Fixture.Challenge, "plain"));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Authorization(f.Client, Fixture.Callback, f.Settings.Resource,
            null, "", Fixture.Challenge, "S256"));
        foreach (string scope in new[] { "", "unrecognized", "invoicing.mcp.read  invoicing.mcp.draft", "invoicing.mcp.read invoicing.mcp.read" })
            Assert.ThrowsExactly<InvoiceOAuthException>(() => InvoiceOAuthPolicy.ParseScopes(scope));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Resolve(new ClaimsPrincipal(new ClaimsIdentity()), f.Client, null));
        Assert.ThrowsExactly<InvoiceOAuthException>(() => f.Policy.Resolve(f.Subject, f.Client, InvoiceOAuthOptions.DraftScope));
        Assert.IsNull(InvoiceOAuthOptions.DecodeKey(null));
    }

    [TestMethod]
    [DataRow("issuer")]
    [DataRow("audience")]
    [DataRow("multiple-audiences")]
    [DataRow("key")]
    [DataRow("expired")]
    [DataRow("type")]
    [DataRow("subject")]
    [DataRow("biller")]
    [DataRow("group")]
    [DataRow("scope")]
    [DataRow("client")]
    [DataRow("jti")]
    public async Task Mcp_tokens_require_resource_binding_and_current_business_policy(string variant)
    {
        using Fixture f = new();
        Assert.IsNull(await f.Tokens.ValidateAsync(f.AccessToken(variant), default));
        Assert.IsNull(await f.Tokens.ValidateAsync("", default));
        Assert.IsNull(await f.Tokens.ValidateAsync(new string('x', 17000), default));
    }

    [TestMethod]
    public async Task Mcp_tokens_cannot_share_general_API_audience_or_key()
    {
        using Fixture f = new();
        OAuthBusinessGrant grant = f.Policy.Resolve(f.Subject, f.Client, null);
        f.Platform.AccessTokenAudience = f.Settings.Resource;
        Assert.ThrowsExactly<InvalidOperationException>(() => f.Tokens.Issue(grant, f.Client));
        f.Platform.AccessTokenAudience = "general-api";
        f.Settings.AccessTokenSigningKey = Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Platform.AccessTokenSecret!));
        Assert.ThrowsExactly<InvalidOperationException>(() => f.Tokens.Issue(grant, f.Client));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => f.Tokens.ValidateAsync("anything", new CancellationToken(true)));
    }

    [TestMethod]
    [DataRow("none")]
    [DataRow("client_secret_basic")]
    [DataRow("client_secret_post")]
    public async Task Exchange_endpoint_checks_the_registered_client_authentication_method(string method)
    {
        using Fixture f = new();
        f.Client.TokenEndpointAuthMethod = method;
        f.Client.SecretHash = method == "none" ? null : Fixture.SecretHash;
        Dictionary<string, string> parameters = TokenExchangeProtocol.CreateParameters(f.Client.ClientId, f.Assertion(), f.Settings.Resource);
        if (method == "client_secret_post") parameters["client_secret"] = Fixture.Secret;
        DefaultHttpContext context = await Fixture.Form(parameters);
        if (method == "client_secret_basic") context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Client.ClientId + ":" + Fixture.Secret));
        JsonResult response = (JsonResult)await f.Endpoints.InvoiceOAuthToken(context.Request, default);
        TokenExchangeResponse token = (TokenExchangeResponse)response.Value!;
        Assert.IsNotNull(await f.Tokens.ValidateAsync(token.AccessToken, default));
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        if (method != "none")
        {
            if (method == "client_secret_post") parameters["client_secret"] = "wrong";
            context = await Fixture.Form(parameters);
            if (method == "client_secret_basic") context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Client.ClientId + ":wrong"));
            response = (JsonResult)await f.Endpoints.InvoiceOAuthToken(context.Request, default);
            Assert.AreEqual("invalid_client", Fixture.Error(response));
            Assert.AreEqual(method == "client_secret_basic" ? 401 : 400, response.StatusCode);
        }
    }

    [TestMethod]
    [DataRow("get", "invalid_request")]
    [DataRow("content", "invalid_request")]
    [DataRow("query", "invalid_request")]
    [DataRow("duplicate", "invalid_request")]
    [DataRow("oversize", "invalid_request")]
    [DataRow("grant", "unsupported_grant_type")]
    [DataRow("client", "invalid_client")]
    [DataRow("resource", "invalid_target")]
    [DataRow("subject-type", "invalid_request")]
    [DataRow("assertion", "invalid_grant")]
    [DataRow("authentication", "invalid_client")]
    [DataRow("unsupported-authentication", "invalid_client")]
    public async Task Malformed_token_requests_are_OAuth_errors_without_side_effects(string variant, string expected)
    {
        using Fixture f = new();
        Dictionary<string, string> values = TokenExchangeProtocol.CreateParameters(f.Client.ClientId, f.Assertion(), f.Settings.Resource);
        if (variant == "grant") values["grant_type"] = "password";
        if (variant == "client") values["client_id"] = "unknown";
        if (variant == "resource") values["resource"] = "https://another.example.invalid/mcp";
        if (variant == "subject-type") values["subject_token_type"] = "urn:ietf:params:oauth:token-type:id_token";
        if (variant == "assertion") values["subject_token"] = "not-a-token";
        if (variant == "unsupported-authentication") values["client_assertion"] = "unsupported";
        DefaultHttpContext context = await Fixture.Form(values);
        if (variant == "get") context.Request.Method = "GET";
        if (variant == "content") context.Request.ContentType = "application/json";
        if (variant == "query") context.Request.QueryString = new QueryString("?code=extra");
        if (variant == "authentication") context.Request.Headers.Authorization = "Bearer wrong-method";
        if (variant == "duplicate") context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("grant_type=x&grant_type=y"));
        if (variant == "oversize") { context.Request.ContentLength = null; context.Request.Body = new MemoryStream(new byte[65537]); }
        JsonResult response = (JsonResult)await f.Endpoints.InvoiceOAuthToken(context.Request, default);
        Assert.AreEqual(expected, Fixture.Error(response));
        Assert.AreEqual(0, f.Rows.Count);
    }

    [TestMethod]
    public async Task Browser_flow_binds_login_and_single_use_code_to_original_client_resource_and_PKCE()
    {
        using Fixture f = new();
        (string transaction, string secret) = await f.BeginBrowser();
        DefaultHttpContext page = Fixture.Context("GET");
        page.Request.QueryString = QueryString.Create("transaction", transaction);
        page.Request.Headers.Cookie = InvoiceOAuthEndpoints.CookieName(transaction) + "=" + secret;
        ContentResult login = (ContentResult)await f.Endpoints.InvoiceOAuthLogin(page.Request, default);
        StringAssert.Contains(login.Content!, "Niobium Invoicing");
        Assert.AreEqual("DENY", page.Response.Headers["X-Frame-Options"].ToString());
        DefaultHttpContext completion = await f.LoginRequest(transaction, secret);
        RedirectResult callback = (RedirectResult)await f.Endpoints.InvoiceOAuthLogin(completion.Request, default);
        Assert.IsTrue(callback.Url.StartsWith(Fixture.Callback + "?", StringComparison.Ordinal));
        Dictionary<string, StringValues> query = QueryHelpers.ParseQuery(new Uri(callback.Url).Query);
        Assert.AreEqual("original-state", query["state"].ToString());
        Assert.AreEqual(f.Settings.Issuer, query["iss"].ToString());
        Assert.IsFalse(callback.Url.Contains(f.Assertion(), StringComparison.Ordinal));
        string code = query["code"].ToString();
        OAuthTransaction saved = f.Rows.Values.Single();
        Assert.IsFalse(saved.TransactionData.Contains(code, StringComparison.Ordinal));
        Assert.IsFalse(saved.TransactionData.Contains(secret, StringComparison.Ordinal));
        Assert.IsFalse(saved.TransactionData.Contains("synthetic-password", StringComparison.Ordinal));
        Dictionary<string, string> redemption = new()
        {
            ["grant_type"] = InvoiceOAuthOptions.CodeGrant, ["client_id"] = f.Client.ClientId,
            ["code"] = code, ["redirect_uri"] = Fixture.Callback, ["resource"] = f.Settings.Resource,
            ["code_verifier"] = Fixture.Verifier,
        };
        DefaultHttpContext tokenRequest = await Fixture.Form(redemption);
        JsonResult tokenResponse = (JsonResult)await f.Endpoints.InvoiceOAuthToken(tokenRequest.Request, default);
        Assert.IsInstanceOfType<TokenExchangeResponse>(tokenResponse.Value);
        tokenRequest = await Fixture.Form(redemption);
        JsonResult replay = (JsonResult)await f.Endpoints.InvoiceOAuthToken(tokenRequest.Request, default);
        Assert.AreEqual("invalid_grant", Fixture.Error(replay));
        Assert.AreEqual(1, f.Handler.Requests);
        StringAssert.Contains(f.Handler.Credential!, f.Settings.IdentityApplicationId.ToString("D") + "|synthetic-user:synthetic-password");
    }

    [TestMethod]
    public async Task Invalid_callback_and_PKCE_fail_before_storage_or_login()
    {
        using Fixture f = new();
        foreach ((string key, string value) in new[] { ("client_id", "unknown"), ("redirect_uri", Fixture.Callback + "/"),
            ("code_challenge_method", "plain"), ("resource", "https://other.example.invalid/mcp"), ("response_type", "token") })
        {
            DefaultHttpContext context = f.AuthorizationRequest(key, value);
            Assert.IsInstanceOfType<JsonResult>(await f.Endpoints.InvoiceOAuthAuthorize(context.Request, default));
        }
        Assert.AreEqual(0, f.Rows.Count);
        Assert.AreEqual(0, f.Handler.Requests);
    }

    [TestMethod]
    [DataRow("origin")]
    [DataRow("cookie")]
    [DataRow("csrf")]
    [DataRow("expired")]
    public async Task Browser_completion_requires_the_original_transaction_cookie_CSRF_and_origin(string variant)
    {
        using Fixture f = new();
        (string transaction, string secret) = await f.BeginBrowser();
        DefaultHttpContext context = await f.LoginRequest(transaction, secret, variant == "csrf" ? OAuthTransaction.NewHandle() : null);
        if (variant == "origin") context.Request.Headers.Origin = "https://other.example.invalid";
        if (variant == "cookie") context.Request.Headers.Cookie = "";
        if (variant == "expired") f.Clock.Advance(TimeSpan.FromMinutes(11));
        JsonResult response = (JsonResult)await f.Endpoints.InvoiceOAuthLogin(context.Request, default);
        Assert.AreEqual("invalid_request", Fixture.Error(response));
        Assert.AreEqual(0, f.Handler.Requests);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(500)]
    public async Task Identity_failures_never_complete_browser_authorization(int status)
    {
        using Fixture f = new();
        (string transaction, string secret) = await f.BeginBrowser();
        f.Handler.Status = (HttpStatusCode)status;
        DefaultHttpContext context = await f.LoginRequest(transaction, secret);
        IActionResult response = await f.Endpoints.InvoiceOAuthLogin(context.Request, default);
        if (status == 500) Assert.AreEqual("temporarily_unavailable", Fixture.Error((JsonResult)response));
        else Assert.IsInstanceOfType<ContentResult>(response);
        Assert.AreEqual(OAuthTransactionState.Pending, f.Rows.Values.Single().Read().State);
    }

    [TestMethod]
    public async Task Transactions_limit_attempts_reject_binding_changes_and_redeem_once()
    {
        using Fixture f = new();
        OAuthLoginTicket ticket = await f.Transactions.CreateAsync(f.Authorization(), default);
        Assert.IsNull(await f.Transactions.ReadPendingAsync("bad", ticket.BrowserSecret, default));
        Assert.IsNull(await f.Transactions.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, "bad", default));
        Assert.IsNull(await f.Transactions.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, f.Grant(), default));
        Assert.IsNotNull(await f.Transactions.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));
        string? code = await f.Transactions.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, f.Grant(), default);
        Assert.IsNotNull(code);
        Assert.IsNull(await f.Transactions.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, f.Grant(), default));
        foreach ((string client, string callback, string resource, string verifier) in new[]
        {
            ("other", Fixture.Callback, f.Settings.Resource, Fixture.Verifier),
            (f.Client.ClientId, Fixture.Callback + "/", f.Settings.Resource, Fixture.Verifier),
            (f.Client.ClientId, Fixture.Callback, f.Settings.Resource + "/", Fixture.Verifier),
            (f.Client.ClientId, Fixture.Callback, f.Settings.Resource, new string('b', 43)),
            (f.Client.ClientId, Fixture.Callback, f.Settings.Resource, "short"),
        }) Assert.IsNull(await f.Transactions.RedeemAsync(code, client, callback, resource, verifier, default));
        OAuthBusinessGrant?[] grants = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            f.Transactions.RedeemAsync(code, f.Client.ClientId, Fixture.Callback, f.Settings.Resource, Fixture.Verifier, default)));
        Assert.AreEqual(1, grants.Count(grant => grant != null));
        ticket = await f.Transactions.CreateAsync(f.Authorization(), default);
        for (int attempt = 0; attempt < 5; attempt++)
            Assert.IsNotNull(await f.Transactions.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));
        Assert.IsNull(await f.Transactions.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));
        Assert.IsNull(await f.Transactions.ReadPendingAsync(ticket.Transaction, ticket.BrowserSecret, default));
    }

    [TestMethod]
    public async Task Discovery_and_MCP_cutover_reject_the_old_principal_and_accept_only_resource_tokens()
    {
        using Fixture f = new();
        DefaultHttpContext context = Fixture.Context("GET");
        JsonResult metadata = (JsonResult)f.Endpoints.InvoiceOAuthMetadata(context.Request);
        JsonElement document = JsonSerializer.SerializeToElement(metadata.Value);
        Assert.AreEqual(f.Settings.Issuer, document.GetProperty("issuer").GetString());
        Assert.IsTrue(document.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        Assert.IsFalse(document.TryGetProperty("registration_endpoint", out _));
        InvoiceMcp mcp = new(null!, Options.Create(new InvoiceMcpEntraOptions()), Options.Create(f.Settings), f.Tokens);
        JsonResult resource = (JsonResult)mcp.InvoiceMcpProtectedResource(context.Request);
        Assert.AreEqual(f.Settings.Issuer, JsonSerializer.SerializeToElement(resource.Value).GetProperty("authorization_servers")[0].GetString());
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Sid, f.Biller.ToString()), new Claim(ClaimTypes.GroupSid, f.Group.ToString()),
            new Claim(ClaimTypes.Role, InvoiceOAuthOptions.ReadScope)], "old-api"));
        Assert.IsInstanceOfType<UnauthorizedResult>(await mcp.Run(context.Request));
        StringAssert.Contains(context.Response.Headers.WWWAuthenticate.ToString(), "/.well-known/oauth-protected-resource/mcp");
        context.Request.Headers.Authorization = "Bearer " + f.Tokens.Issue(f.Grant(), f.Client).AccessToken;
        Assert.AreEqual(405, ((StatusCodeResult)await mcp.Run(context.Request)).StatusCode);
        Assert.IsTrue(context.User.IsInRole(InvoiceOAuthOptions.ReadScope));
        context.Request.Headers.Origin = "https://untrusted.example.invalid";
        Assert.AreEqual(403, ((StatusCodeResult)await mcp.Run(context.Request)).StatusCode);
        f.Settings.Enabled = false;
        Assert.IsInstanceOfType<NotFoundResult>(f.Endpoints.InvoiceOAuthMetadata(context.Request));
        Assert.IsInstanceOfType<NotFoundResult>(await f.Endpoints.InvoiceOAuthAuthorize(context.Request, default));
        Assert.IsInstanceOfType<NotFoundResult>(await f.Endpoints.InvoiceOAuthLogin(context.Request, default));
    }

    [TestMethod]
    public async Task Legacy_generic_exchange_is_retired_before_the_platform_middleware()
    {
        InvoiceTokenExchangeGuard guard = new(Options.Create(new IdentityServiceOptions { AccessTokenEndpoint = "/token" }));
        DefaultHttpContext context = Fixture.Context("POST");
        context.Request.Path = "/token";
        bool called = false;
        await guard.InvokeAsync(context, _ => { called = true; return Task.CompletedTask; });
        Assert.IsFalse(called);
        Assert.AreEqual(410, context.Response.StatusCode);
        context = Fixture.Context("POST");
        context.Request.Path = "/oauth/token";
        await guard.InvokeAsync(context, _ => { called = true; return Task.CompletedTask; });
        Assert.IsTrue(called);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class Fixture : IDisposable
    {
        public const string Callback = "https://client.example.invalid/callback";
        public const string Verifier = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public static readonly string Challenge = OAuthTransaction.ProofChallenge(Verifier);
        public const string Secret = "synthetic-long-client-secret-used-only-in-tests";
        public static readonly string SecretHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Secret)));
        private readonly RSA rsa = RSA.Create(2048);
        private readonly HttpClient http;
        private readonly Mock<IRepository<OAuthTransaction>> repository = new(MockBehavior.Strict);
        private int version;
        public Guid Subject { get; } = Guid.NewGuid();
        public Guid Biller { get; } = Guid.NewGuid();
        public Guid Group { get; } = Guid.NewGuid();
        public InvoiceOAuthOptions Settings { get; }
        public InvoiceOAuthClient Client => Settings.Clients[0];
        public IdentityServiceOptions Platform { get; }
        public InvoiceOAuthPolicy Policy { get; }
        public InvoiceOAuthTokens Tokens { get; }
        public OAuthTransactionDomain Transactions { get; }
        public InvoiceOAuthEndpoints Endpoints { get; }
        public IdentityHandler Handler { get; }
        public TestClock Clock { get; } = new();
        public Dictionary<string, OAuthTransaction> Rows { get; } = [];

        public Fixture()
        {
            Settings = new InvoiceOAuthOptions
            {
                Enabled = true, Issuer = "https://invoicing.example.invalid", Resource = "https://invoicing.example.invalid/mcp",
                IdentityApplicationId = Guid.NewGuid(), IdentityAuthenticationEndpoint = "https://identity.example.invalid/auth",
                AccessTokenSigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                Clients = [new InvoiceOAuthClient { ClientId = "synthetic-client", RedirectUris = [Callback],
                    AllowedGrantTypes = [InvoiceOAuthOptions.CodeGrant, TokenExchangeProtocol.GrantType],
                    AllowedScopes = [InvoiceOAuthOptions.ReadScope, InvoiceOAuthOptions.DraftScope] }],
                Billers = [new InvoiceOAuthBiller { SubjectId = Subject, BillerId = Biller, ManagementGroupId = Group,
                    AllowedScopes = [InvoiceOAuthOptions.ReadScope] }],
            };
            Platform = new IdentityServiceOptions { IDTokenPublicKey = rsa.ExportSubjectPublicKeyInfoPem(),
                IDTokenIssuer = "https://identity.example.invalid", AccessTokenAudience = "general-api", AccessTokenSecret = new string('s', 64) };
            Policy = new InvoiceOAuthPolicy(Options.Create(Settings));
            Tokens = new InvoiceOAuthTokens(Policy, new PrincipalParser(Options.Create(Platform)), Options.Create(Platform), Clock);
            repository.Setup(repo => repo.CreateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), false, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<OAuthTransaction> entries, bool _, DateTimeOffset? expiry, CancellationToken cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    lock (Rows) foreach (OAuthTransaction entry in entries)
                    {
                        OAuthTransaction saved = Copy(entry);
                        Set(saved, nameof(OAuthTransaction.ETag), (++version).ToString());
                        Rows.Add(saved.HandleDigest, saved);
                    }
                    return entries;
                });
            repository.Setup(repo => repo.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
                .Returns(async (string partition, string id, IList<string>? fields, CancellationToken cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    OAuthTransaction? saved;
                    lock (Rows) saved = Rows.TryGetValue(id, out OAuthTransaction? row) && row.Shard == partition ? Copy(row) : null;
                    await Task.Yield();
                    return saved;
                });
            repository.Setup(repo => repo.UpdateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<OAuthTransaction> entries, bool _, bool merge, CancellationToken cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    lock (Rows) foreach (OAuthTransaction entry in entries)
                    {
                        if (!Rows.TryGetValue(entry.HandleDigest, out OAuthTransaction? current) || current.ETag != entry.ETag)
                            throw new HttpRequestException("Synthetic stale version.", null, HttpStatusCode.PreconditionFailed);
                        OAuthTransaction saved = Copy(entry);
                        Set(saved, nameof(OAuthTransaction.ETag), (++version).ToString());
                        Rows[saved.HandleDigest] = saved;
                    }
                    return entries;
                });
            Transactions = new OAuthTransactionDomain(repository.Object, Clock);
            Handler = new IdentityHandler(() => Assertion());
            http = new HttpClient(Handler);
            Endpoints = new InvoiceOAuthEndpoints(Options.Create(Settings), Policy, Tokens, Transactions, new InvoiceIdentityAuthentication(http, Policy));
        }

        public OAuthBusinessGrant Grant() => Policy.Resolve(Subject, Client, null);
        public OAuthAuthorizationRequest Authorization() => Policy.Authorization(Client, Callback, Settings.Resource, null, "original-state", Challenge, "S256");

        public string Assertion(string variant = "valid")
        {
            using RSA other = RSA.Create(2048);
            DateTime now = DateTime.UtcNow;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = variant == "issuer" ? "https://other.example.invalid" : Platform.IDTokenIssuer,
                Audience = variant == "audience" ? Guid.NewGuid().ToString() : Settings.IdentityApplicationId.ToString(),
                Claims = new Dictionary<string, object>
                {
                    [ClaimTypes.Sid] = variant == "subject" ? Guid.NewGuid().ToString() : Subject.ToString(),
                    [ClaimTypes.GroupSid] = variant == "application" ? Guid.NewGuid().ToString() : Settings.IdentityApplicationId.ToString(),
                },
                IssuedAt = now.AddHours(-1), NotBefore = variant == "future" ? now.AddMinutes(10) : now.AddHours(-1),
                Expires = variant == "expired" ? now.AddMinutes(-10) : now.AddMinutes(10),
                SigningCredentials = new SigningCredentials(new RsaSecurityKey((variant == "key" ? other : rsa).ExportParameters(true)) { KeyId = "0" },
                    variant == "algorithm" ? SecurityAlgorithms.RsaSha384 : SecurityAlgorithms.RsaSha256),
            });
        }

        public string AccessToken(string variant)
        {
            Dictionary<string, object> claims = new()
            {
                ["sub"] = variant == "subject" ? Guid.NewGuid().ToString() : Subject.ToString(),
                [ClaimTypes.Sid] = variant == "biller" ? Guid.NewGuid().ToString() : Biller.ToString(),
                [ClaimTypes.GroupSid] = variant == "group" ? Guid.NewGuid().ToString() : Group.ToString(),
                ["client_id"] = variant == "client" ? "unknown" : Client.ClientId,
                ["scope"] = variant == "scope" ? InvoiceOAuthOptions.ReadScope + " " + InvoiceOAuthOptions.DraftScope : InvoiceOAuthOptions.ReadScope,
                ["jti"] = Guid.NewGuid().ToString(),
            };
            if (variant == "jti") claims.Remove("jti");
            if (variant == "multiple-audiences") claims["aud"] = new[] { Settings.Resource, "https://other.example.invalid/mcp" };
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = variant == "issuer" ? "https://other.example.invalid" : Settings.Issuer,
                Audience = variant == "multiple-audiences" ? null : variant == "audience" ? Settings.Resource + "/" : Settings.Resource,
                TokenType = variant == "type" ? "JWT" : "at+jwt", Claims = claims,
                IssuedAt = DateTime.UtcNow.AddHours(-1), NotBefore = DateTime.UtcNow.AddHours(-1),
                Expires = variant == "expired" ? DateTime.UtcNow.AddMinutes(-2) : DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(variant == "key" ? RandomNumberGenerator.GetBytes(32)
                    : Convert.FromBase64String(Settings.AccessTokenSigningKey)), SecurityAlgorithms.HmacSha256),
            });
        }

        public DefaultHttpContext AuthorizationRequest(string? key = null, string? value = null)
        {
            Dictionary<string, string?> values = new()
            {
                ["client_id"] = Client.ClientId, ["redirect_uri"] = Callback, ["resource"] = Settings.Resource,
                ["response_type"] = "code", ["state"] = "original-state", ["code_challenge"] = Challenge, ["code_challenge_method"] = "S256",
            };
            if (key != null) values[key] = value;
            DefaultHttpContext context = Context("GET");
            context.Request.QueryString = QueryString.Create(values);
            return context;
        }

        public async Task<(string Transaction, string Secret)> BeginBrowser()
        {
            DefaultHttpContext context = AuthorizationRequest();
            RedirectResult result = (RedirectResult)await Endpoints.InvoiceOAuthAuthorize(context.Request, default);
            string transaction = QueryHelpers.ParseQuery(new Uri(result.Url).Query)["transaction"].ToString();
            string cookie = context.Response.Headers.SetCookie.Single()!;
            StringAssert.Contains(cookie, "secure");
            StringAssert.Contains(cookie, "httponly");
            return (transaction, cookie.Split(';')[0].Split('=', 2)[1]);
        }

        public async Task<DefaultHttpContext> LoginRequest(string transaction, string secret, string? csrf = null)
        {
            DefaultHttpContext context = await Form(new Dictionary<string, string>
            {
                ["transaction"] = transaction, ["csrf"] = csrf ?? OAuthTransaction.Csrf(transaction, secret),
                ["username"] = "synthetic-user", ["credential"] = "synthetic-password", ["credential_kind"] = "password", ["action"] = "sign-in",
            });
            context.Request.Headers.Cookie = InvoiceOAuthEndpoints.CookieName(transaction) + "=" + secret;
            context.Request.Headers.Origin = Settings.Issuer;
            return context;
        }

        public static DefaultHttpContext Context(string method)
        {
            DefaultHttpContext context = new();
            context.Request.Method = method;
            context.Response.Body = new MemoryStream();
            context.RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
            return context;
        }

        public static async Task<DefaultHttpContext> Form(Dictionary<string, string> values)
        {
            using FormUrlEncodedContent content = new(values);
            DefaultHttpContext context = Context("POST");
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Body = new MemoryStream(await content.ReadAsByteArrayAsync());
            return context;
        }

        public static string Error(JsonResult result) => JsonSerializer.SerializeToElement(result.Value).GetProperty("error").GetString()!;
        private static OAuthTransaction Copy(OAuthTransaction source)
        {
            OAuthTransaction copy = new();
            foreach (PropertyInfo property in typeof(OAuthTransaction).GetProperties()) property.SetValue(copy, property.GetValue(source));
            return copy;
        }
        private static void Set(OAuthTransaction entry, string property, object value) => typeof(OAuthTransaction).GetProperty(property)!.SetValue(entry, value);
        public void Dispose() { http.Dispose(); rsa.Dispose(); }
    }

    private sealed class IdentityHandler(Func<string> assertion) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Requests { get; private set; }
        public string? Credential { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("identity.example.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Credential = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!));
            Assert.IsFalse(request.Headers.Contains("Cookie"));
            HttpResponseMessage response = new(Status);
            if (Status == HttpStatusCode.OK) response.Headers.TryAddWithoutValidation("Authorization", "Bearer " + assertion());
            return Task.FromResult(response);
        }
    }
}
