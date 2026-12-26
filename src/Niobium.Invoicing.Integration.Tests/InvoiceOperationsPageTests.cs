using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Niobium.Identity;
using Niobium.Invoicing.Server;
using Niobium.Invoicing.Operations;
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
    private const string Email = "operator@example.invalid", Code = "12345678", Assertion = "synthetic-identity-assertion";
    private static readonly Guid App = Guid.NewGuid(), OtherApp = Guid.NewGuid(), Operator = Guid.NewGuid(), Challenge = Guid.NewGuid();

    private static IConfigurationRoot Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "test",
        ["ProfileOptions:ProfileServiceHost"] = Identity
    }).Build();
    private static InvoiceIdentityOptions InvoiceSettings() => new() { Applications = [App, OtherApp], ExchangeResource = Resource };
    private static IdentityServiceOptions SharedSettings() => new()
    {
        TokenExchangeClientIds = [Client],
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
        InvoiceIdentityOptions? bindings = null, IdentityServiceOptions? shared = null, bool administrationEnabled = false)
    {
        var identity = Microsoft.Extensions.Options.Options.Create(shared ?? SharedSettings());
        return new(configuration ?? Configuration(), Microsoft.Extensions.Options.Options.Create(bindings ?? InvoiceSettings()),
            identity, factory, new PrincipalParser(identity), new InvoiceOperatorAdministrationMode(administrationEnabled));
    }
    private static string Bearer(bool role = true, Guid? group = null, bool admin = false)
    {
        IdentityServiceOptions settings = SharedSettings();
        Guid bound = group ?? App;
        List<Claim> claims =
        [
            new(ClaimTypes.Sid, Operator.ToString("D")),
            new(ClaimTypes.GroupSid, bound.ToString("D")),
            new(ClaimTypes.Role, admin ? InvoiceOperationsRoles.Admin : role ? InvoiceOperationsEntitlementDescriptor.Role : "User"),
            new(Niobium.Identity.Constants.ApplicationExchangeResourceClaim, Resource)
        ];
        if (role && !admin)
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
        factory.Setup(x => x.CreateClient(InvoiceOperationsPage.HttpClientName)).Returns(() => new HttpClient(new Transport(send)));
        return factory.Object;
    }

    [TestMethod]
    public async Task Operations_page_reuses_shared_email_and_exchange_to_return_only_authorized_real_signed_access_bearer()
    {
        string bearer = Bearer();
        int calls = 0;
        InvoiceOperationsPage page = Page(Factory(async request =>
        {
            ++calls;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.IsTrue(request.Headers.CacheControl?.NoStore);
            if (calls == 1)
            {
                Assert.AreEqual($"{Identity}/applications/{App:D}/email-challenges", request.RequestUri!.AbsoluteUri);
                using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.AreEqual(Email, body.RootElement.GetProperty("email").GetString());
                return new(HttpStatusCode.Accepted)
                {
                    Content = JsonContent.Create(new
                    {
                        challengeId = Challenge
                    })
                };
            }
            if (calls == 2)
            {
                Assert.AreEqual(Identity + "/auth", request.RequestUri!.AbsoluteUri);
                Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
                Assert.AreEqual($"{App:D}|{Email}:EMAIL:{Challenge:N}:{Code}", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
                HttpResponseMessage response = new(HttpStatusCode.OK);
                response.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Assertion);
                return response;
            }
            Assert.AreEqual(Origin + "/token", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(App.ToString("D"), request.Headers.GetValues(InvoiceIdentityResolver.ApplicationHeader).Single());
            Assert.AreEqual("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
            Dictionary<string, string> form = (await request.Content!.ReadAsStringAsync()).Split('&').Select(x => x.Split('=', 2))
                .ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
            Assert.AreEqual(Client, form["client_id"]);
            Assert.AreEqual(Resource, form["resource"]);
            Assert.AreEqual(Assertion, form["subject_token"]);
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
        Assert.AreEqual(Challenge, JsonSerializer.SerializeToElement(challenge.Value).GetProperty("challengeId").GetGuid());
        HttpRequest finish = Request(new OperationsVerification(App, Email, Challenge, Code));
        JsonResult result = (JsonResult)await page.InvoiceOperationsPageSession(finish, default);
        JsonElement json = JsonSerializer.SerializeToElement(result.Value);
        Assert.AreEqual(bearer, json.GetProperty("accessToken").GetString());
        Assert.HasCount(1, json.EnumerateObject().ToArray());
        Assert.IsFalse(json.GetRawText().Contains(Assertion));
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
                HttpResponseMessage result = new(HttpStatusCode.OK);
                result.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Assertion);
                return Task.FromResult(result);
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
        HttpRequest request = Request(new OperationsVerification(App, Email, Challenge, Code));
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
                Assert.AreEqual(Identity + "/auth", request.RequestUri!.AbsoluteUri);
                HttpResponseMessage result = new(HttpStatusCode.OK);
                result.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Assertion);
                return Task.FromResult(result);
            }
            Assert.AreEqual(Origin + "/token", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = JsonContent.Create(new TokenExchangeError { Error = error, Reason = reason })
            });
        }));
        HttpRequest request = Request(new OperationsVerification(App, Email, Challenge, Code));
        Assert.AreEqual(expected, ((StatusCodeResult)await page.InvoiceOperationsPageSession(request, default)).StatusCode);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(0L, request.HttpContext.Response.Body.Length);
        Assert.AreEqual(0, request.HttpContext.Response.Headers.SetCookie.Count);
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
        Assert.IsInstanceOfType<BadRequestResult>(await page.InvoiceOperationsPageSession(Request(new OperationsVerification(App, Email, Challenge, "123")), default));
        transport.VerifyNoOtherCalls();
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

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Administration_session_requires_separate_role_and_does_not_imply_read_only_incident_access(
        bool read, bool admin)
    {
        int calls = 0;
        string bearer = Bearer(read, admin: admin);
        InvoiceOperationsPage page = Page(Factory(_ =>
        {
            if (++calls % 2 == 1)
            {
                HttpResponseMessage assertion = new(HttpStatusCode.OK);
                assertion.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Assertion);
                return Task.FromResult(assertion);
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
        }), administrationEnabled: true);
        var input = new OperationsVerification(App, Email, Challenge, Code);
        IActionResult adminSession = await page.InvoiceEntitlementsPageSession(Request(input), default);
        IActionResult incidentSession = await page.InvoiceOperationsPageSession(Request(input), default);
        if (admin)
            Assert.IsInstanceOfType<JsonResult>(adminSession);
        else
            Assert.AreEqual(403, ((StatusCodeResult)adminSession).StatusCode);
        if (read)
            Assert.IsInstanceOfType<JsonResult>(incidentSession);
        else
            Assert.AreEqual(403, ((StatusCodeResult)incidentSession).StatusCode);
        Assert.AreEqual(4, calls);
        var context = new DefaultHttpContext();
        ContentResult html = (ContentResult)page.InvoiceEntitlementsPageHtml(context.Request);
        StringAssert.Contains(html.Content, "Operator access");
        StringAssert.Contains(html.Content, "/operations/page.js");
        StringAssert.Contains(html.Content, "id=\"entitlement-admin\"");
        Assert.IsFalse(html.Content!.Contains("https://", StringComparison.Ordinal));
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        StringAssert.Contains(context.Response.Headers["Content-Security-Policy"].ToString(), "form-action 'none'");
    }

    [TestMethod]
    public async Task Disabled_administration_page_and_session_never_exchange_credentials()
    {
        Mock<IHttpClientFactory> transport = new(MockBehavior.Strict);
        InvoiceOperationsPage page = Page(transport.Object);
        var context = new DefaultHttpContext();
        Assert.IsInstanceOfType<NotFoundResult>(page.InvoiceEntitlementsPageHtml(context.Request));
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.IsInstanceOfType<NotFoundResult>(await page.InvoiceEntitlementsPageSession(
            Request(new OperationsVerification(App, Email, Challenge, Code)), default));
        transport.VerifyNoOtherCalls();
    }
}
