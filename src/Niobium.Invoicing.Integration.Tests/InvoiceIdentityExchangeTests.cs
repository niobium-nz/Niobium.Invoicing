using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceIdentityExchangeTests
{
    [TestMethod]
    public async Task Exchange_uses_business_binding_for_roles_entitlements_and_issued_identity()
    {
        using Fixture fixture = new();
        Dictionary<string, string> form = fixture.Form();
        // These untrusted inputs and assertion roles must not become authority.
        form["biller"] = Guid.NewGuid().ToString();
        form["tenant"] = Guid.NewGuid().ToString();
        DefaultHttpContext context = await fixture.Invoke(form);
        Assert.AreEqual(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.AreEqual(fixture.Group, fixture.IssuedTenant);
        Assert.AreEqual(fixture.Biller.ToKey(), fixture.IssuedSubject);
        Assert.AreNotEqual(fixture.App, fixture.IssuedTenant);
        CollectionAssert.AreEqual(new[] { "User" }, fixture.IssuedRoles!);
        Assert.IsTrue(fixture.IssuedClaims!.Any(c => c.Key == "IdentitySubject" && c.Value == fixture.Subject.ToString("D")));
        Assert.IsTrue(fixture.IssuedClaims!.Any(c => c.Key == "InvoicingExchangeResource" && c.Value == fixture.Bindings.ExchangeResource));
        fixture.Roles.Verify(r => r.ForBillerAsync(fixture.Group, fixture.Biller, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Descriptor.Verify(d => d.DescribeAsync(fixture.Group, fixture.Biller, "User"), Times.Once);
        Assert.IsFalse(fixture.NextCalled);
        using JsonDocument json = fixture.Response(context);
        Assert.AreEqual("Bearer", json.RootElement.GetProperty("token_type").GetString());
        Assert.AreEqual(TokenExchangeProtocol.AccessTokenType, json.RootElement.GetProperty("issued_token_type").GetString());
        Assert.IsTrue(json.RootElement.GetProperty("expires_in").GetInt64() > 0);
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.AreEqual("no-cache", context.Response.Headers.Pragma.ToString());
        Assert.IsFalse(context.Response.Headers.ContainsKey("Authorization"));
    }

    [TestMethod]
    [DataRow("read", "invoicing.mcp.read", "invoicing.mcp.read")]
    [DataRow("read", "invoicing.mcp.read invoicing.mcp.draft", "invoicing.mcp.read")]
    [DataRow("draft", "invoicing.mcp.read", "invoicing.mcp.read")]
    [DataRow("draft", "invoicing.mcp.read invoicing.mcp.draft", "invoicing.mcp.read invoicing.mcp.draft")]
    [DataRow("unmapped", "invoicing.mcp.read", null)]
    [DataRow("bad-signature", "invoicing.mcp.read", null)]
    [DataRow("challenge", "invoicing.mcp.read", null)]
    [DataRow("unentitled", "invoicing.mcp.read", null)]
    [DataRow("unicode", "invoicing.mcp.read", "invoicing.mcp.read")]
    public async Task Browser_password_sign_in_grants_only_the_approved_mapped_scopes(string scenario, string scopes, string? expected)
    {
        using Fixture fixture = new();
        fixture.Bindings.Bindings[0].MayReadMcp = scenario != "unentitled";
        fixture.Bindings.Bindings[0].MayCreateMcpDrafts = scenario == "draft";
        string account = scenario == "unicode" ? "mātauranga" : "synthetic-account";
        string password = scenario == "unicode" ? "téstpässwórd" : "test-only-password";
        int calls = 0;
        using HttpClient client = new(new IdentityResponse(request =>
        {
            ++calls;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("https://identity.example.invalid/auth", request.RequestUri!.AbsoluteUri);
            Assert.IsTrue(request.Headers.CacheControl?.NoStore == true);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!));
            Assert.AreEqual(fixture.App.ToString("D") + "|" + account + ":PIN:" + password, decoded);

            HttpResponseMessage response = new(scenario == "challenge" ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
            if (scenario == "challenge")
                response.Headers.TryAddWithoutValidation("WWW-Authenticate", "Email synthetic");
            else
                response.Headers.TryAddWithoutValidation("Authorization", "Bearer " + fixture.Assertion(scenario switch
                {
                    "unmapped" => "subject",
                    "bad-signature" => "signature",
                    _ => "valid",
                }));
            return response;
        }))
        {
            BaseAddress = new Uri("https://identity.example.invalid"),
        };
        InvoiceMcpIdentityLogin login = new(client, fixture.Parser,
            new InvoiceIdentityResolver(Microsoft.Extensions.Options.Options.Create(fixture.Bindings)), fixture.ConfiguredIdentity);

        OAuthBusinessGrant? grant = await login.AuthenticateAsync(account, password, scopes, default);
        Assert.AreEqual(1, calls);
        if (expected == null)
        {
            Assert.IsNull(grant);
            return;
        }
        Assert.AreEqual(new OAuthBusinessGrant(fixture.Subject, fixture.Biller, fixture.Group, expected), grant);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("http://identity.example.invalid")]
    public async Task Missing_or_invalid_registered_exchange_resource_denies_without_falling_back(string? resource)
    {
        using Fixture fixture = new();
        fixture.Bindings.ExchangeResource = resource;
        fixture.AssertDenied(await fixture.Invoke(fixture.Form()), "invalid_target");
    }

    [TestMethod]
    public async Task Missing_binding_never_falls_back_to_framework_application_as_tenant_issuance()
    {
        using Fixture fixture = new();
        fixture.Bindings.Bindings = [];
        DefaultHttpContext context = await fixture.Invoke(fixture.Form());
        fixture.AssertDenied(context, "invalid_grant");
    }

    [TestMethod]
    [DataRow("application")]
    [DataRow("subject")]
    [DataRow("issuer")]
    [DataRow("signature")]
    [DataRow("expired")]
    [DataRow("future")]
    [DataRow("algorithm")]
    public async Task Invalid_or_unmapped_assertions_cannot_read_entitlements(string variant)
    {
        using Fixture fixture = new();
        Dictionary<string, string> form = fixture.Form();
        form["subject_token"] = fixture.Assertion(variant);
        DefaultHttpContext context = await fixture.Invoke(form);
        fixture.AssertDenied(context, "invalid_grant");
    }

    [TestMethod]
    [DataRow("client_id", "unknown", "invalid_client")]
    [DataRow("resource", "https://other.example.invalid/api", "invalid_target")]
    [DataRow("scope", "invoicing.mcp.read", "invalid_scope")]
    [DataRow("grant_type", "authorization_code", "unsupported_grant_type")]
    [DataRow("subject_token_type", "urn:ietf:params:oauth:token-type:id_token", "invalid_request")]
    [DataRow("actor_token", "synthetic", "invalid_request")]
    [DataRow("client_secret", "synthetic", "invalid_client")]
    public async Task Unsupported_client_target_or_protocol_cannot_obtain_a_token(string field, string value, string error)
    {
        using Fixture fixture = new();
        Dictionary<string, string> form = fixture.Form();
        form[field] = value;
        fixture.AssertDenied(await fixture.Invoke(form), error);
    }

    [TestMethod]
    [DataRow("GET", "application/x-www-form-urlencoded", 405)]
    [DataRow("POST", "application/json", 400)]
    [DataRow("POST", "application/x-www-form-urlencoded; charset=utf-16", 400)]
    public async Task Invalid_transport_is_rejected_without_side_effects(string method, string contentType, int expected)
    {
        using Fixture fixture = new();
        DefaultHttpContext context = await fixture.Invoke(fixture.Form(), method, contentType);
        Assert.AreEqual(expected, context.Response.StatusCode);
        Assert.IsFalse(fixture.NextCalled);
        Assert.AreEqual(0, fixture.Roles.Invocations.Count);
        Assert.AreEqual(0, fixture.Builder.Invocations.Count);
        if (expected == 405)
            Assert.AreEqual("POST", context.Response.Headers.Allow.ToString());
    }

    [TestMethod]
    public async Task Duplicate_parameters_query_tokens_and_authorization_headers_are_rejected()
    {
        using Fixture fixture = new();
        DefaultHttpContext duplicate = await fixture.Invoke(fixture.Form(), suffix: "&resource=https%3A%2F%2Fother.example.invalid");
        fixture.AssertDenied(duplicate, "invalid_request");
        DefaultHttpContext query = await fixture.Invoke(fixture.Form(), configure: c => c.Request.QueryString = new QueryString("?subject_token=synthetic"));
        fixture.AssertDenied(query, "invalid_request");
        DefaultHttpContext authorization = await fixture.Invoke(fixture.Form(), configure: c => c.Request.Headers.Authorization = "Bearer synthetic");
        fixture.AssertDenied(authorization, "invalid_client");
    }

    [TestMethod]
    public async Task Other_routes_continue_and_an_unintercepted_token_function_fails_closed()
    {
        using Fixture fixture = new();
        _ = await fixture.Invoke(fixture.Form(), configure: c => c.Request.Path = "/mcp");
        Assert.IsTrue(fixture.NextCalled);
        Assert.AreEqual(0, fixture.Builder.Invocations.Count);
        DefaultHttpContext fallback = new();
        IActionResult result = new Placeholder().Auth(fallback.Request);
        Assert.IsInstanceOfType<StatusCodeResult>(result);
        Assert.AreEqual(503, ((StatusCodeResult)result).StatusCode);
        Assert.AreEqual("no-store", fallback.Response.Headers.CacheControl.ToString());
    }

    [TestMethod]
    public void Duplicate_bindings_or_conflicting_business_groups_fail_validation()
    {
        using Fixture fixture = new();
        InvoiceIdentityBinding original = fixture.Bindings.Bindings[0];
        fixture.Bindings.Bindings = [original, original];
        Assert.IsFalse(fixture.Bindings.IsValid());
        fixture.Bindings.Bindings = [original, new InvoiceIdentityBinding
        {
            IdentityApplicationId = fixture.App, IdentitySubjectId = Guid.NewGuid(),
            BillerId = fixture.Biller, ManagementGroupId = Guid.NewGuid(),
        }];
        Assert.IsFalse(fixture.Bindings.IsValid());
        fixture.Bindings.Bindings = [new InvoiceIdentityBinding()];
        Assert.IsFalse(fixture.Bindings.IsValid());
    }

    private sealed class IdentityResponse(Func<HttpRequestMessage, HttpResponseMessage> createResponse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(createResponse(request));
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const string ApiAudience = "Niobium.Invoicing.Client.Test";
        private const string Resource = "https://invoicing.example.invalid/api";
        private const string Issuer = "https://identity.example.invalid";
        private readonly RSA key = RSA.Create(2048);
        private readonly RSA otherKey = RSA.Create(2048);
        private readonly ServiceProvider services = new ServiceCollection().AddOptions().BuildServiceProvider();
        private readonly InvoiceAccessTokenMiddleware middleware;
        public readonly Guid App = Guid.NewGuid();
        public readonly Guid Subject = Guid.NewGuid();
        public readonly Guid Biller = Guid.NewGuid();
        public readonly Guid Group = Guid.NewGuid();
        public readonly Mock<IInvoiceApplicationRoles> Roles = new(MockBehavior.Strict);
        public readonly Mock<IEntitlementDescriptor> Descriptor = new();
        public readonly Mock<ITokenBuilder> Builder = new(MockBehavior.Strict);
        public readonly InvoiceIdentityBindingOptions Bindings;
        public readonly IOptions<IdentityServiceOptions> ConfiguredIdentity;
        public readonly PrincipalParser Parser;
        public Guid IssuedTenant { get; private set; }
        public string? IssuedSubject { get; private set; }
        public string[]? IssuedRoles { get; private set; }
        public KeyValuePair<string, string>[]? IssuedClaims { get; private set; }
        public bool NextCalled { get; private set; }

        public Fixture()
        {
            IdentityServiceOptions options = new()
            {
                IDTokenIssuer = Issuer, IDTokenAudience = App.ToString("D"),
                IDTokenPublicKey = key.ExportSubjectPublicKeyInfoPem(),
                AccessTokenEndpoint = "/token", AccessTokenAudience = ApiAudience,
                TokenExchangeClientIds = ["registered-public-client"], DefaultRole = "User",
            };
            ConfiguredIdentity = Microsoft.Extensions.Options.Options.Create(options);
            Parser = new PrincipalParser(ConfiguredIdentity);
            Bindings = new InvoiceIdentityBindingOptions
            {
                ExchangeResource = Resource,
                Bindings = [new InvoiceIdentityBinding
                {
                    IdentityApplicationId = App, IdentitySubjectId = Subject,
                    BillerId = Biller, ManagementGroupId = Group,
                }],
            };
            Roles.Setup(r => r.ForBillerAsync(Group, Biller, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<string>());
            Descriptor.Setup(d => d.CanDescribe(Group, Biller, "User")).Returns(true);
            Descriptor.Setup(d => d.DescribeAsync(Group, Biller, "User")).ReturnsAsync(Array.Empty<EntitlementDescription>());
            string issued = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://invoicing.example.invalid", Audience = ApiAudience,
                Expires = DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('s', 64))), SecurityAlgorithms.HmacSha256),
            });
            Builder.Setup(b => b.BuildAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IEnumerable<KeyValuePair<string, string>>?>(),
                    It.IsAny<string?>(), It.IsAny<IEnumerable<string>?>()))
                .Callback<Guid, string, IEnumerable<KeyValuePair<string, string>>?, string?, IEnumerable<string>?>((tenant, user, claims, audience, roles) =>
                {
                    IssuedTenant = tenant; IssuedSubject = user; IssuedClaims = claims?.ToArray(); IssuedRoles = roles?.ToArray();
                    Assert.AreEqual(ApiAudience, audience);
                }).ReturnsAsync(issued);
            middleware = new InvoiceAccessTokenMiddleware(Roles.Object,
                new Lazy<IEnumerable<IEntitlementDescriptor>>(() => [Descriptor.Object]), Builder.Object,
                Parser, new InvoiceIdentityResolver(Microsoft.Extensions.Options.Options.Create(Bindings)),
                Microsoft.Extensions.Options.Options.Create(Bindings), ConfiguredIdentity);
        }

        public Dictionary<string, string> Form()
            => TokenExchangeProtocol.CreateParameters("registered-public-client", Assertion(), Resource);

        public string Assertion(string variant = "valid")
        {
            Guid app = variant == "application" ? Guid.NewGuid() : App;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = variant == "issuer" ? "https://other.example.invalid" : Issuer,
                Audience = app.ToString("D"),
                Claims = new Dictionary<string, object>
                {
                    [ClaimTypes.GroupSid] = app.ToString(),
                    [ClaimTypes.Sid] = (variant == "subject" ? Guid.NewGuid() : Subject).ToString(),
                    [ClaimTypes.Role] = "UNTRUSTED-ADMIN",
                },
                IssuedAt = DateTime.UtcNow.AddHours(-1),
                NotBefore = variant == "future" ? DateTime.UtcNow.AddMinutes(10) : DateTime.UtcNow.AddHours(-1),
                Expires = variant == "expired" ? DateTime.UtcNow.AddMinutes(-20) : DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new(new RsaSecurityKey((variant == "signature" ? otherKey : key).ExportParameters(includePrivateParameters: true)) { KeyId = "0" },
                    variant == "algorithm" ? SecurityAlgorithms.RsaSha384 : SecurityAlgorithms.RsaSha256),
            });
        }

        public async Task<DefaultHttpContext> Invoke(Dictionary<string, string> form, string method = "POST",
            string contentType = "application/x-www-form-urlencoded", string suffix = "", Action<DefaultHttpContext>? configure = null)
        {
            using FormUrlEncodedContent body = new(form);
            byte[] bytes = Encoding.UTF8.GetBytes(await body.ReadAsStringAsync() + suffix);
            DefaultHttpContext context = new();
            context.RequestServices = services;
            context.Request.Path = "/token"; context.Request.Method = method; context.Request.ContentType = contentType;
            context.Request.Body = new MemoryStream(bytes); context.Request.ContentLength = bytes.Length;
            context.Response.Body = new MemoryStream();
            configure?.Invoke(context);
            await middleware.InvokeAsync(context, _ => { NextCalled = true; return Task.CompletedTask; });
            return context;
        }

        public JsonDocument Response(DefaultHttpContext context)
        {
            context.Response.Body.Position = 0;
            return JsonDocument.Parse(context.Response.Body);
        }

        public void AssertDenied(DefaultHttpContext context, string expected)
        {
            Assert.AreEqual(400, context.Response.StatusCode);
            using JsonDocument json = Response(context);
            Assert.AreEqual(expected, json.RootElement.GetProperty("error").GetString());
            Assert.IsFalse(NextCalled);
            Assert.AreEqual(0, Roles.Invocations.Count);
            Assert.AreEqual(0, Builder.Invocations.Count);
        }

        public void Dispose()
        {
            key.Dispose(); otherKey.Dispose(); services.Dispose();
        }
    }
}
