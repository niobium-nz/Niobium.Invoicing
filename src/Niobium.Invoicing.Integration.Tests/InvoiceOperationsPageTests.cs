using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Niobium.Identity;
using Niobium.Invoicing.Server;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceOperationsPageTests
{
    private const string Origin = "https://test.api.invoicing.niobium.co.nz";
    private const string Identity = "https://test.api.identity.niobium.co.nz";
    private const string Resource = Origin + "/api";
    private const string Client = "synthetic-eligible-public-client";
    private const string Secret = "synthetic-operations-token-secret-not-used-in-deployed-environments";
    private const string Email = "operator@example.invalid", Code = "012345", AssertionIssuer = "https://synthetic-identity.example.invalid";
    private static readonly Guid App = Guid.NewGuid(), OtherApp = Guid.NewGuid(), Operator = Guid.NewGuid();
    private static readonly RSA AssertionKey = RSA.Create(2048);
    private static readonly string AssertionPublicKey = AssertionKey.ExportSubjectPublicKeyInfoPem();

    private static IConfigurationRoot Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "test",
        ["ProfileOptions:ProfileServiceHost"] = Identity
    }).Build();
    private static InvoiceIdentityOptions InvoiceSettings() => new() { Applications = [App, OtherApp], ExchangeResource = Resource };
    private static IdentityServiceOptions SharedSettings() => new()
    {
        TokenExchangeClientIds = [Client],
        IDTokenIssuer = AssertionIssuer,
        IDTokenPublicKey = AssertionPublicKey,
        AccessTokenSecret = Secret,
        AccessTokenIssuer = "https://synthetic-issuer.example.invalid",
        AccessTokenAudience = "synthetic-access",
    };
    private static HttpRequest Request<T>(T input, string origin = Origin, string site = "same-origin")
    {
        DefaultHttpContext context = new();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(input, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        context.Request.Method = "POST";
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/json";
        context.Request.Headers.Origin = origin;
        context.Request.Headers["Sec-Fetch-Site"] = site;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();
        return context.Request;
    }
    private static InvoiceOperationsPage Page(IHttpClientFactory factory, IConfiguration? configuration = null,
        InvoiceIdentityOptions? bindings = null, IdentityServiceOptions? shared = null)
    {
        var identity = Microsoft.Extensions.Options.Options.Create(shared ?? SharedSettings());
        return new(configuration ?? Configuration(), Microsoft.Extensions.Options.Options.Create(bindings ?? InvoiceSettings()),
            identity, factory, new PrincipalParser(identity));
    }
    private static string Assertion(Guid? application = null, bool wrongSignature = false)
    {
        Guid app = application ?? App;
        using RSA wrongKey = RSA.Create(2048);
        lock (AssertionKey)
        {
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = AssertionIssuer, Audience = app.ToString("D"), Expires = DateTime.UtcNow.AddMinutes(10),
                Subject = new ClaimsIdentity([new Claim(ClaimTypes.Sid, Operator.ToString("D")),
                    new Claim(ClaimTypes.GroupSid, app.ToString("D")), new Claim(ClaimTypes.Role,"User")]),
                SigningCredentials = new(new RsaSecurityKey(wrongSignature ? wrongKey : AssertionKey), SecurityAlgorithms.RsaSha256),
            });
        }
    }

    private static HttpResponseMessage NoStore(HttpStatusCode status)
        => new(status) { Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } } };

    private static HttpResponseMessage VerifiedAssertion(string assertion)
    {
        HttpResponseMessage response = NoStore(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Authorization", "Bearer " + assertion);
        return response;
    }

    private static async Task CheckTypedRequest(HttpRequestMessage request, string? code)
    {
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.AreEqual($"{Identity}/applications/{App:D}/auth",request.RequestUri!.AbsoluteUri);
        Assert.IsTrue(request.Headers.CacheControl?.NoStore);
        Assert.IsNull(request.Headers.Authorization);
        Assert.AreEqual("application/json",request.Content!.Headers.ContentType!.MediaType);
        using JsonDocument body = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
        Assert.AreEqual(1,body.RootElement.EnumerateObject().Count());
        JsonElement entries = body.RootElement.GetProperty("logins");
        Assert.AreEqual(1,entries.GetArrayLength());
        JsonElement entry = entries[0];
        Assert.AreEqual(code == null ? 2 : 3,entry.EnumerateObject().Count());
        Assert.AreEqual("email",entry.GetProperty("loginKind").GetString());
        Assert.AreEqual(Email,entry.GetProperty("identity").GetString());
        if (code == null)
            Assert.IsFalse(entry.TryGetProperty("credential",out _));
        else
            Assert.AreEqual(code,entry.GetProperty("credential").GetString());
    }

    private static string Bearer(bool role = true, Guid? group = null)
    {
        IdentityServiceOptions settings = SharedSettings();
        Guid bound = group ?? App;
        List<Claim> claims =
        [
            new(ClaimTypes.Sid, Operator.ToString("D")),
            new(ClaimTypes.GroupSid, bound.ToString("D")),
            new(ClaimTypes.Role, role ? InvoiceOperationsEntitlementDescriptor.Role : "User"),
            new(Niobium.Identity.Constants.ApplicationExchangeResourceClaim, Resource)
        ];
        if (role)
            claims.Add(new(InvoiceOperationsEntitlementDescriptor.ClaimType(bound), "READ"));
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = settings.AccessTokenIssuer,
            Audience = settings.AccessTokenAudience,
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)), SecurityAlgorithms.HmacSha256)
        });
    }
    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }
    private static IHttpClientFactory Factory(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
    {
        Mock<IHttpClientFactory> factory = new(MockBehavior.Strict);
        factory.Setup(x => x.CreateClient(InvoiceOperationsPage.HttpClientName)).Returns(() => new HttpClient(new Transport(request =>
        {
            Assert.AreEqual(Origin + "/token",request.RequestUri!.AbsoluteUri);
            return send(request);
        })));
        factory.Setup(x => x.CreateClient(InvoiceOperationsPage.CredentialHttpClientName)).Returns(() => new HttpClient(new Transport(request =>
        {
            Assert.AreEqual($"{Identity}/applications/{App:D}/auth",request.RequestUri!.AbsoluteUri);
            return send(request);
        })));
        return factory.Object;
    }

    [TestMethod]
    public async Task Operations_page_reuses_shared_email_and_exchange_to_return_only_authorized_real_signed_access_bearer()
    {
        string bearer = Bearer(), assertion = Assertion();
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(async request =>
        {
            ++calls;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.IsTrue(request.Headers.CacheControl?.NoStore);
            if (calls == 1)
            {
                await CheckTypedRequest(request,null);
                HttpResponseMessage response = NoStore(HttpStatusCode.Accepted);
                response.Content = JsonContent.Create(new { method = "email" });
                return response;
            }
            if (calls == 2)
            {
                await CheckTypedRequest(request,Code);
                return VerifiedAssertion(assertion);
            }
            Assert.AreEqual(Origin + "/token", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(App.ToString("D"), request.Headers.GetValues(InvoiceIdentityResolver.ApplicationHeader).Single());
            Assert.AreEqual("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
            Dictionary<string, string> form = (await request.Content!.ReadAsStringAsync()).Split('&').Select(x => x.Split('=', 2))
                .ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
            Assert.AreEqual(Client, form["client_id"]);
            Assert.AreEqual(Resource, form["resource"]);
            Assert.AreEqual(assertion, form["subject_token"]);
            Assert.AreEqual("urn:ietf:params:oauth:grant-type:token-exchange", form["grant_type"]);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    access_token = bearer,
                    token_type = "Bearer",
                    issued_token_type = "urn:ietf:params:oauth:token-type:access_token",
                    expires_in = 600
                })
            };
        }));
        HttpRequest start = Request(new OperationsChallenge(App, Email));
        JsonResult challenge = (JsonResult)await page.InvoiceOperationsPageChallenge(start, default);
        Assert.AreEqual(202, challenge.StatusCode);
        JsonElement delivery = JsonSerializer.SerializeToElement(challenge.Value);
        Assert.AreEqual(1,delivery.EnumerateObject().Count());
        Assert.IsTrue(delivery.GetProperty("deliveryAccepted").GetBoolean());
        HttpRequest finish = Request(new OperationsVerification(App, Email, Code));
        JsonResult result = (JsonResult)await page.InvoiceOperationsPageSession(finish, default);
        JsonElement json = JsonSerializer.SerializeToElement(result.Value);
        Assert.AreEqual(bearer, json.GetProperty("accessToken").GetString());
        Assert.HasCount(1, json.EnumerateObject().ToArray());
        Assert.IsFalse(json.GetRawText().Contains(assertion));
        Assert.AreEqual(3, calls);
        Assert.AreEqual("no-store", finish.HttpContext.Response.Headers.CacheControl.ToString());
        Assert.AreEqual(0, finish.HttpContext.Response.Headers.SetCookie.Count);
    }

    [TestMethod]
    [DataRow("ordinary")]
    [DataRow("wrong-group")]
    [DataRow("bad-signature")]
    public async Task Operations_page_never_returns_an_ordinary_or_wrong_application_bearer(string scenario)
    {
        string bearer = scenario switch
        {
            "ordinary" => Bearer(false),
            "wrong-group" => Bearer(group: OtherApp),
            _ => Bearer() + "invalid"
        };
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(request =>
        {
            if (++calls == 1)
            {
                return Task.FromResult(VerifiedAssertion(Assertion()));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    access_token = bearer,
                    token_type = "Bearer",
                    issued_token_type = "urn:ietf:params:oauth:token-type:access_token",
                    expires_in = 600
                })
            });
        }));
        HttpRequest request = Request(new OperationsVerification(App, Email, Code));
        Assert.AreEqual(403, ((StatusCodeResult)await page.InvoiceOperationsPageSession(request, default)).StatusCode);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(0L, request.HttpContext.Response.Body.Length);
    }

    [TestMethod]
    [DataRow("invalid_grant", null, 400, 403)]
    [DataRow("invalid_request", "invalid_subject_token", 400, 403)]
    [DataRow("registration_required", null, 400, 403)]
    [DataRow("temporarily_unavailable", null, 503, 503)]
    public async Task Operations_page_keeps_exchange_denial_and_retry_categories(string error, string? reason, int status, int expected)
    {
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(request =>
        {
            if (++calls == 1)
            {
                Assert.AreEqual($"{Identity}/applications/{App:D}/auth", request.RequestUri!.AbsoluteUri);
                return Task.FromResult(VerifiedAssertion(Assertion()));
            }
            Assert.AreEqual(Origin + "/token", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = JsonContent.Create(new TokenExchangeError { Error = error, Reason = reason })
            });
        }));
        HttpRequest request = Request(new OperationsVerification(App, Email, Code));
        Assert.AreEqual(expected, ((StatusCodeResult)await page.InvoiceOperationsPageSession(request, default)).StatusCode);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(0L, request.HttpContext.Response.Body.Length);
        Assert.AreEqual(0, request.HttpContext.Response.Headers.SetCookie.Count);
    }

    [TestMethod]
    [DataRow("malformed",503)]
    [DataRow("no-store",503)]
    [DataRow("prompt",503)]
    [DataRow("throttled",429)]
    public async Task Operations_delivery_only_accepts_exact_shared_typed_receipt(string scenario,int expected)
    {
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(async request =>
        {
            calls++;
            await CheckTypedRequest(request,null);
            HttpResponseMessage response = NoStore(scenario == "throttled" ? HttpStatusCode.TooManyRequests : HttpStatusCode.Accepted);
            response.Content = JsonContent.Create(new { method = scenario == "prompt" ? "authenticator" : "email" });
            if (scenario == "malformed")
                response.Content = JsonContent.Create(new { method = "email", challengeId = Guid.NewGuid() });
            if (scenario == "no-store")
                response.Headers.CacheControl = null;
            return response;
        }));
        IActionResult result = await page.InvoiceOperationsPageChallenge(Request(new OperationsChallenge(App,Email)),default);
        Assert.AreEqual(expected,((StatusCodeResult)result).StatusCode);
        Assert.AreEqual(1,calls);
    }

    [TestMethod]
    [DataRow("bad-signature",503)]
    [DataRow("wrong-app",503)]
    [DataRow("no-store",503)]
    [DataRow("body-present",503)]
    [DataRow("rejected",401)]
    [DataRow("denied",401)]
    [DataRow("throttled",429)]
    public async Task Operations_verification_refusal_never_reaches_exchange(string scenario,int expected)
    {
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(async request =>
        {
            calls++;
            await CheckTypedRequest(request,Code);
            HttpResponseMessage response = scenario switch
            {
                "rejected" => NoStore(HttpStatusCode.Unauthorized),
                "denied" => NoStore(HttpStatusCode.Forbidden),
                "throttled" => NoStore(HttpStatusCode.TooManyRequests),
                _ => VerifiedAssertion(Assertion(scenario == "wrong-app" ? OtherApp : App,scenario == "bad-signature")),
            };
            if (scenario == "no-store")
                response.Headers.CacheControl = null;
            if (scenario == "body-present")
                response.Content = JsonContent.Create(new { unexpected = true });
            return response;
        }));
        IActionResult result = await page.InvoiceOperationsPageSession(Request(new OperationsVerification(App,Email,Code)),default);
        Assert.AreEqual(expected,((StatusCodeResult)result).StatusCode);
        Assert.AreEqual(1,calls);
    }

    [TestMethod]
    public async Task Operations_credential_transport_does_not_retry_an_unsafe_Post()
    {
        ServiceCollection services = [];
        services.AddInvoiceOperations();
        var probe = new UnavailableCredentialProbe();
        services.AddHttpClient(InvoiceOperationsPage.CredentialHttpClientName).AddHttpMessageHandler(() => probe);
        using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = factory.CreateClient(InvoiceOperationsPage.CredentialHttpClientName);
        // Even an erroneous handler configuration can only address loopback.
        using var request = new HttpRequestMessage(HttpMethod.Post,"https://127.0.0.1/applications/fixture/auth");
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable,response.StatusCode);
        Assert.AreEqual(1,probe.Calls);
        using HttpClient exchange = factory.CreateClient(InvoiceOperationsPage.HttpClientName);
        Assert.AreEqual(TimeSpan.FromSeconds(30),exchange.Timeout);
    }

    private sealed class UnavailableCredentialProbe : DelegatingHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Calls++;
            Assert.IsTrue(request.RequestUri!.IsLoopback);
            Assert.AreEqual(HttpMethod.Post,request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [TestMethod]
    public async Task Operations_caller_cancellation_does_not_start_exchange()
    {
        using CancellationTokenSource cancellation = new();
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(async request =>
        {
            calls++;
            await CheckTypedRequest(request,Code);
            cancellation.Cancel();
            return VerifiedAssertion(Assertion());
        }));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await page.InvoiceOperationsPageSession(Request(new OperationsVerification(App,Email,Code)),cancellation.Token));
        Assert.AreEqual(1,calls);
    }

    [TestMethod]
    public async Task Operations_page_declines_cross_origin_unknown_app_and_invalid_inputs_before_any_identity_request()
    {
        Mock<IHttpClientFactory> transport = new(MockBehavior.Strict);
        InvoiceOperationsPage page = Page(transport.Object);
        foreach (HttpRequest request in new[] { Request(new OperationsChallenge(App, Email), "https://unrelated.example.invalid"),
            Request(new OperationsChallenge(App, Email), Origin, "cross-site"), Request(new OperationsChallenge(App, Email), "null") })
            Assert.AreEqual(403, ((StatusCodeResult)await page.InvoiceOperationsPageChallenge(request, default)).StatusCode);
        foreach (var input in new[] { new OperationsChallenge(Guid.NewGuid(), Email), new OperationsChallenge(App, "bad|email@invalid"), new OperationsChallenge(App, "bad") })
            Assert.IsInstanceOfType<BadRequestResult>(await page.InvoiceOperationsPageChallenge(Request(input), default));
        Assert.IsInstanceOfType<BadRequestResult>(await page.InvoiceOperationsPageSession(Request(new OperationsVerification(App, Email, "123")), default));
        foreach (string code in new[] { "12345", "1234567", "12345678", "１２３４５６" })
            Assert.IsInstanceOfType<BadRequestResult>(await page.InvoiceOperationsPageSession(Request(new OperationsVerification(App,Email,code)),default));
        Assert.IsInstanceOfType<BadRequestResult>(await page.InvoiceOperationsPageSession(Request(new { application = App,email = Email,challenge = Guid.NewGuid(),code = Code }),default));
        transport.VerifyNoOtherCalls();
    }

    [TestMethod]
    public void Operations_html_uses_same_ordinary_mailbox_copy_without_changing_existing_public_config()
    {
        Mock<IHttpClientFactory> transport = new(MockBehavior.Strict);
        DefaultHttpContext context = new();
        (string? Hint, string Expected)[] cases =
        [
            ("operator-assisted", "Check your email for a six-digit code. It expires in ten minutes."),
            ("check-mailbox", "Check your email for a six-digit code. It expires in ten minutes."),
            ("<unexpected-display-value>", "Check your email for a six-digit code. It expires in ten minutes."),
            (null, "Check your email for a six-digit code. It expires in ten minutes."),
        ];
        foreach ((string? hint, string expected) in cases)
        {
            IConfigurationRoot configuration = Configuration();
            configuration["InvoiceVerificationPresentation:Hint"] = hint;
            InvoiceOperationsPage page = Page(transport.Object, configuration);
            ContentResult html = (ContentResult)page.InvoiceOperationsPageHtml(context.Request);
            StringAssert.Contains(html.Content, $"data-verification-instruction=\"{expected}\"");
            Assert.IsFalse(html.Content!.Contains("<unexpected-display-value>", StringComparison.Ordinal));
            JsonElement response = JsonSerializer.SerializeToElement(((JsonResult)page
                .InvoiceOperationsPageConfiguration(context.Request)).Value);
            Assert.HasCount(2, response.EnumerateObject().ToArray());
            Assert.IsTrue(response.GetProperty("isTest").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, response.GetProperty("application").ValueKind);
        }
    }

    [TestMethod]
    public void Operations_page_packages_static_assets_and_only_exposes_public_config_for_exact_tier_and_registration()
    {
        Mock<IHttpClientFactory> transport = new(MockBehavior.Strict);
        InvoiceOperationsPage page = Page(transport.Object);
        DefaultHttpContext context = new();
        ContentResult html = (ContentResult)page.InvoiceOperationsPageHtml(context.Request);
        StringAssert.Contains(html.Content, "/operations/page.js");
        StringAssert.Contains(html.Content, "Read-only incident diagnosis");
        Assert.IsFalse(html.Content!.Contains("https://", StringComparison.Ordinal));
        StringAssert.Contains(context.Response.Headers["Content-Security-Policy"].ToString(), "form-action 'none'");
        ContentResult script = (ContentResult)page.InvoiceOperationsPageScript(context.Request);
        Assert.IsFalse(script.Content!.Contains("localStorage", StringComparison.Ordinal));
        Assert.IsFalse(script.Content.Contains("sessionStorage", StringComparison.Ordinal));
        Assert.IsFalse(script.Content.Contains("innerHTML", StringComparison.Ordinal));
        Assert.IsNotNull(((ContentResult)page.InvoiceOperationsPageStyle(context.Request)).Content);
        JsonElement publicConfig = JsonSerializer.SerializeToElement(((JsonResult)page.InvoiceOperationsPageConfiguration(context.Request)).Value);
        Assert.HasCount(2, publicConfig.EnumerateObject().ToArray());
        Assert.IsTrue(publicConfig.GetProperty("isTest").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, publicConfig.GetProperty("application").ValueKind);
        Assert.IsFalse(publicConfig.GetRawText().Contains(OtherApp.ToString("D")));
        InvoiceIdentityOptions single = InvoiceSettings();
        single.Applications = [App];
        JsonElement singleConfig = JsonSerializer.SerializeToElement(((JsonResult)Page(transport.Object, bindings: single).InvoiceOperationsPageConfiguration(context.Request)).Value);
        Assert.AreEqual(App, singleConfig.GetProperty("application").GetGuid());
        Assert.IsFalse(publicConfig.GetRawText().Contains(Secret));
        IConfigurationRoot configuration = Configuration();
        configuration["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "prod";
        Assert.AreEqual(503, ((StatusCodeResult)Page(transport.Object, configuration).InvoiceOperationsPageConfiguration(context.Request)).StatusCode);
        IdentityServiceOptions missing = SharedSettings();
        missing.TokenExchangeClientIds = [];
        Assert.AreEqual(503, ((StatusCodeResult)Page(transport.Object, shared: missing).InvoiceOperationsPageConfiguration(context.Request)).StatusCode);
        IdentityServiceOptions ambiguous = SharedSettings();
        ambiguous.TokenExchangeClientIds = [Client, "other"];
        Assert.AreEqual(503, ((StatusCodeResult)Page(transport.Object, shared: ambiguous).InvoiceOperationsPageConfiguration(context.Request)).StatusCode);
        configuration = Configuration();
        configuration["InvoiceOperations:PublicClientId"] = Client;
        Assert.IsInstanceOfType<JsonResult>(Page(transport.Object, configuration, shared: ambiguous).InvoiceOperationsPageConfiguration(context.Request));
        transport.VerifyNoOtherCalls();
    }
}
