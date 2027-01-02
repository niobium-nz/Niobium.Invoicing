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
using Niobium.Database.StorageTable;
using Niobium.Platform;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed partial class InvoiceIdentityExchangeTests
{
    [TestMethod]
    public async Task Exchange_uses_verified_ownership_for_roles_entitlements_and_issued_identity()
    {
        using Fixture fixture = new();
        Dictionary<string, string> form = fixture.Form();
        DefaultHttpContext context = await fixture.Invoke(form);
        Assert.AreEqual(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.AreEqual(fixture.Group, fixture.IssuedTenant);
        Assert.AreEqual(fixture.Biller.ToKey(), fixture.IssuedSubject);
        Assert.AreEqual(fixture.App, fixture.IssuedTenant);
        CollectionAssert.AreEqual(new[] { "User" }, fixture.IssuedRoles!);
        Assert.IsTrue(fixture.IssuedClaims!.Any(c => c.Key == Niobium.Identity.Constants.ApplicationExchangeResourceClaim
            && c.Value == fixture.Bindings.ExchangeResource));
        Assert.IsFalse(fixture.IssuedClaims!.Any(c => c.Key is "IdentitySubject" or "IdentityApplication" or "InvoicingExchangeResource"));
        Assert.AreEqual((fixture.Group.ToString("D"), fixture.Biller.ToString("D")), fixture.RoleReads.Single());
        fixture.Registration.Verify(r => r.CheckAsync(new BillerAccount(fixture.Group, fixture.Biller), It.IsAny<CancellationToken>()), Times.Once);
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
    [DataRow("registered", true)]
    [DataRow("new-user", true)]
    [DataRow("bad-signature", false)]
    [DataRow("other-application", false)]
    [DataRow("challenge", false)]
    [DataRow("unicode", true)]
    [DataRow("space-password", true)]
    [DataRow("duplicate-assertion", false)]
    [DataRow("oversized-assertion", false)]
    [DataRow("whitespace-assertion", false)]
    [DataRow("wrong-scheme", false)]
    public async Task Browser_login_verifies_the_selected_application_and_accepts_any_valid_user(string scenario, bool expected)
    {
        using Fixture fixture = new();
        string account = scenario == "unicode" ? "mātauranga" : "synthetic-account";
        string password = scenario == "unicode" ? "téstpässwórd" : scenario == "space-password" ? "  exact password  " : "test-only-password";
        int calls = 0;
        using HttpClient client = new(new IdentityResponse(request =>
        {
            ++calls;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            TypedRequest(request, fixture.App, "username", account, password);

            HttpResponseMessage response = NoStore(scenario == "challenge" ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
            if (scenario == "challenge")
                response.Content = System.Net.Http.Json.JsonContent.Create(new { method = "authenticator" });
            else
            {
                string assertion = fixture.Assertion(scenario switch
                {
                    "new-user" => "subject",
                    "other-application" => "application",
                    "bad-signature" => "signature",
                    _ => "valid",
                });
                if (scenario == "duplicate-assertion")
                    response.Headers.TryAddWithoutValidation("Authorization", new[] { "Bearer " + assertion, "Bearer " + assertion });
                else
                    response.Headers.TryAddWithoutValidation("Authorization", scenario switch
                    {
                        "oversized-assertion" => "Bearer " + new string('a', 8193),
                        "whitespace-assertion" => "Bearer " + assertion + " extra",
                        "wrong-scheme" => "Basic " + assertion,
                        _ => "Bearer " + assertion,
                    });
            }
            return response;
        }))
        {
            BaseAddress = new Uri("https://identity.example.invalid"),
        };
        InvoiceMcpIdentityLogin login = new(client, fixture.Resolver, fixture.Parser);
        BillerAccount? result = await login.AuthenticateAsync(fixture.App, account, password, default);
        Assert.AreEqual(1, calls);
        if (!expected)
            Assert.IsNull(result);
        else
        {
            Assert.AreEqual(fixture.App, result!.ApplicationId);
            Assert.AreEqual(scenario == "new-user" ? fixture.SecondSubject : fixture.Subject, result.UserId);
        }
    }

    [TestMethod]
    public async Task Email_is_available_on_each_registered_app_and_rejects_unknown_apps()
    {
        using Fixture fixture = new();
        fixture.Bindings.Applications = [fixture.App, fixture.OtherApp];
        int count = 0;
        using HttpClient client = new(new IdentityResponse(request =>
        {
            ++count;
            Guid expected = count == 1 ? fixture.App : fixture.OtherApp;
            TypedRequest(request, expected, "email", "person@example.invalid", null);
            HttpResponseMessage response = NoStore(HttpStatusCode.Accepted);
            response.Content = System.Net.Http.Json.JsonContent.Create(new { method = "email" });
            return response;
        })) { BaseAddress = new Uri("https://identity.example.invalid") };
        InvoiceMcpIdentityLogin login = new(client, fixture.Resolver, fixture.Parser);
        const string email = "person@example.invalid";
        Assert.AreEqual(HttpStatusCode.NotFound, (await login.RequestEmailAsync(Guid.NewGuid(), email, default)).Status);
        Assert.IsNull(await login.VerifyEmailAsync(Guid.NewGuid(), email, "012345", default));
        Assert.IsNull(await login.VerifyEmailAsync(fixture.OtherApp, email, "1234567", default));
        Assert.AreEqual(0, count);
        foreach (var app in fixture.Bindings.Applications)
            Assert.AreEqual(new EmailRequest(HttpStatusCode.Accepted, true), await login.RequestEmailAsync(app, email, default));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    [DataRow("duplicate")]
    [DataRow("extra-field")]
    [DataRow("oversized")]
    [DataRow("non-json")]
    [DataRow("empty")]
    public async Task Shared_email_challenge_receipt_rejects_unbounded_or_ambiguous_responses(string variant)
    {
        using Fixture fixture = new();
        string json = variant switch
        {
            "duplicate" => """{"method":"email","method":"email"}""",
            "extra-field" => """{"method":"email","extra":true}""",
            "oversized" => """{"method":"email"}""" + new string(' ', 2048),
            "empty" => """{"method":""}""",
            _ => """{"method":"email"}""",
        };
        int calls = 0;
        using HttpClient client = new(new IdentityResponse(_ =>
        {
            ++calls;
            HttpResponseMessage response = NoStore(HttpStatusCode.Accepted);
            response.Content = new StringContent(json, Encoding.UTF8, variant == "non-json" ? "text/plain" : "application/json");
            return response;
        })) { BaseAddress = new Uri("https://identity.example.invalid") };
        InvoiceMcpIdentityLogin login = new(client, fixture.Resolver, fixture.Parser);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await login.RequestEmailAsync(fixture.App, "bad|mail@invalid", default)).Status);
        Assert.AreEqual(0, calls);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await login.RequestEmailAsync(fixture.App, "person@example.invalid", default)).Status);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task Shared_email_redeems_only_the_selected_registered_application()
    {
        using Fixture fixture = new();
        fixture.Bindings.Applications = [fixture.App, fixture.OtherApp];
        const string email = "person@example.invalid", code = "012345";
        int calls = 0;
        using HttpClient client = new(new IdentityResponse(request =>
        {
            Guid expected = ++calls == 1 ? fixture.App : fixture.OtherApp;
            TypedRequest(request, expected, "email", email, code);
            HttpResponseMessage response = NoStore(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("Authorization", "Bearer " + fixture.Assertion(calls == 2 ? "second" : "valid"));
            return response;
        })) { BaseAddress = new Uri("https://identity.example.invalid") };
        InvoiceMcpIdentityLogin login = new(client, fixture.Resolver, fixture.Parser);
        Assert.IsNull(await login.VerifyEmailAsync(Guid.NewGuid(), email, code, default));
        Assert.IsNull(await login.VerifyEmailAsync(fixture.App, "bad|mail@invalid", code, default));
        Assert.AreEqual(0, calls);
        BillerAccount? first = await login.VerifyEmailAsync(fixture.App, email, code, default);
        Assert.AreEqual(fixture.App, first!.ApplicationId);
        Assert.AreEqual(fixture.Subject, first.UserId);
        BillerAccount? second = await login.VerifyEmailAsync(fixture.OtherApp, email, code, default);
        Assert.AreEqual(fixture.OtherApp, second!.ApplicationId);
        Assert.AreEqual(fixture.SecondSubject, second.UserId);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    [DataRow("denied")]
    [DataRow("throttled")]
    [DataRow("rejected")]
    [DataRow("no-store-missing")]
    [DataRow("body-present")]
    [DataRow("wrong-application")]
    public async Task Typed_email_failures_never_resolve_a_biller(string scenario)
    {
        using Fixture fixture = new();
        int calls = 0;
        using HttpClient client = new(new IdentityResponse(request =>
        {
            ++calls;
            TypedRequest(request, fixture.App, "email", "person@example.invalid", "012345");
            HttpResponseMessage response = NoStore(scenario switch
            {
                "denied" => HttpStatusCode.Forbidden,
                "throttled" => HttpStatusCode.TooManyRequests,
                "rejected" => HttpStatusCode.Unauthorized,
                _ => HttpStatusCode.OK,
            });
            if (response.StatusCode == HttpStatusCode.OK)
                response.Headers.TryAddWithoutValidation("Authorization", "Bearer " +
                    fixture.Assertion(scenario == "wrong-application" ? "application" : "valid"));
            if (scenario == "no-store-missing")
                response.Headers.CacheControl = null;
            if (scenario == "body-present")
                response.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            return response;
        })) { BaseAddress = new Uri("https://identity.example.invalid") };
        InvoiceMcpIdentityLogin login = new(client, fixture.Resolver, fixture.Parser);
        foreach (string invalid in new[] { "12345", "1234567", "12345678", "１２３４５６" })
            Assert.IsNull(await login.VerifyEmailAsync(fixture.App, "person@example.invalid", invalid, default));
        Assert.AreEqual(0, calls);
        Assert.IsNull(await login.VerifyEmailAsync(fixture.App, "person@example.invalid", "012345", default));
        Assert.AreEqual(1, calls);
    }

    private static HttpResponseMessage NoStore(HttpStatusCode status)
    {
        HttpResponseMessage response = new(status);
        response.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
        return response;
    }

    private static void TypedRequest(HttpRequestMessage request, Guid application, string kind, string identity, string? credential)
    {
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.AreEqual($"https://identity.example.invalid/applications/{application:D}/auth", request.RequestUri!.AbsoluteUri);
        Assert.IsTrue(request.Headers.CacheControl?.NoStore == true);
        Assert.IsNull(request.Headers.Authorization);
        Assert.AreEqual("application/json", request.Content!.Headers.ContentType!.MediaType);
        using JsonDocument json = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        Assert.AreEqual(1, json.RootElement.EnumerateObject().Count());
        JsonElement entries = json.RootElement.GetProperty("logins");
        Assert.AreEqual(1, entries.GetArrayLength());
        JsonElement entry = entries[0];
        Assert.AreEqual(credential == null ? 2 : 3, entry.EnumerateObject().Count());
        Assert.AreEqual(kind, entry.GetProperty("loginKind").GetString());
        Assert.AreEqual(identity, entry.GetProperty("identity").GetString());
        if (credential == null)
            Assert.IsFalse(entry.TryGetProperty("credential", out _));
        else
            Assert.AreEqual(credential, entry.GetProperty("credential").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Shared_subject_error_modes_preserve_registration_and_distinguish_bad_selector(bool rfc)
    {
        using Fixture fixture = new();
        fixture.ConfiguredIdentity.Value.UseRfc8693SubjectTokenErrors = rfc;
        Dictionary<string, string> form = fixture.Form();
        form["subject_token"] = fixture.Assertion("signature");
        DefaultHttpContext invalid = await fixture.Invoke(form);
        fixture.AssertDenied(invalid, rfc ? TokenExchangeErrorCodes.InvalidRequest : TokenExchangeErrorCodes.InvalidGrant);
        using (JsonDocument body = fixture.Response(invalid))
        {
            bool hasReason = body.RootElement.TryGetProperty("niobium_error_reason", out JsonElement reason);
            if (rfc)
            {
                Assert.IsTrue(hasReason);
                Assert.AreEqual(TokenExchangeErrorReasons.InvalidSubjectToken, reason.GetString());
            }
            else
                Assert.IsFalse(hasReason);
        }
        DefaultHttpContext unregistered = await fixture.Invoke(fixture.Form(), configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = Guid.NewGuid().ToString("D"));
        fixture.AssertDenied(unregistered, rfc ? TokenExchangeErrorCodes.InvalidRequest : TokenExchangeErrorCodes.InvalidGrant);
        using (JsonDocument body = fixture.Response(unregistered))
            Assert.IsFalse(body.RootElement.TryGetProperty("niobium_error_reason", out _));
        DefaultHttpContext duplicate = await fixture.Invoke(fixture.Form(), configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = new Microsoft.Extensions.Primitives.StringValues(
                [fixture.App.ToString("D"), fixture.App.ToString("D")]));
        fixture.AssertDenied(duplicate, rfc ? TokenExchangeErrorCodes.InvalidRequest : TokenExchangeErrorCodes.InvalidGrant);
        using (JsonDocument body = fixture.Response(duplicate))
            Assert.IsFalse(body.RootElement.TryGetProperty("niobium_error_reason", out _));
        Dictionary<string, string> oversizedForm = fixture.Form();
        oversizedForm["subject_token"] = new string('a', 8193);
        DefaultHttpContext oversized = await fixture.Invoke(oversizedForm);
        fixture.AssertDenied(oversized, rfc ? TokenExchangeErrorCodes.InvalidRequest : TokenExchangeErrorCodes.InvalidGrant);
        using (JsonDocument body = fixture.Response(oversized))
            Assert.IsFalse(body.RootElement.TryGetProperty("niobium_error_reason", out _));

        fixture.Registration.Setup(r => r.CheckAsync(It.IsAny<BillerAccount>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RegistrationStatus.Missing);
        fixture.AssertDenied(await fixture.Invoke(fixture.Form()), TokenExchangeErrorCodes.RegistrationRequired);
        fixture.Registration.Setup(r => r.CheckAsync(It.IsAny<BillerAccount>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RegistrationStatus.Unavailable);
        fixture.AssertDenied(await fixture.Invoke(fixture.Form()), TokenExchangeErrorCodes.TemporarilyUnavailable, 503);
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
    public async Task Missing_registration_never_falls_back_to_framework_issuance()
    {
        using Fixture fixture = new();
        fixture.Bindings.Applications = [];
        DefaultHttpContext context = await fixture.Invoke(fixture.Form());
        fixture.AssertDenied(context, "invalid_grant");
    }

    [TestMethod]
    [DataRow("application")]
    [DataRow("issuer")]
    [DataRow("signature")]
    [DataRow("expired")]
    [DataRow("future")]
    [DataRow("algorithm")]
    public async Task Invalid_assertions_cannot_read_entitlements(string variant)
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
    [DataRow("biller", "spoof", "invalid_request")]
    [DataRow("tenant", "spoof", "invalid_request")]
    [DataRow("ManagementGroupID", "spoof", "invalid_request")]
    [DataRow("application", "spoof", "invalid_request")]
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
        Assert.AreEqual(0, fixture.RoleReads.Count);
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
    public void Empty_or_duplicated_application_identifiers_fail_validation()
    {
        using Fixture fixture = new();
        fixture.Bindings.Applications = [fixture.App, fixture.App];
        Assert.IsFalse(fixture.Bindings.IsValid());
        fixture.Bindings.Applications = [Guid.Empty];
        Assert.IsFalse(fixture.Bindings.IsValid());
    }

    [TestMethod]
    public async Task Application_selection_is_mandatory_with_multiple_groups_and_cannot_override_signed_claims()
    {
        using Fixture fixture = new();
        fixture.Bindings.Applications = [fixture.App, fixture.OtherApp];
        fixture.AssertDenied(await fixture.Invoke(fixture.Form()), "invalid_grant");
        fixture.AssertDenied(await fixture.Invoke(fixture.Form(), configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = fixture.OtherApp.ToString()), "invalid_grant");
        fixture.AssertDenied(await fixture.Invoke(fixture.Form(), configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = Guid.NewGuid().ToString()), "invalid_grant");
        Dictionary<string, string> second = fixture.Form();
        second["subject_token"] = fixture.Assertion("second");
        var response = await fixture.Invoke(second, configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = fixture.OtherApp.ToString());
        Assert.AreEqual(200, response.Response.StatusCode);
        Assert.AreEqual(fixture.OtherApp, fixture.IssuedTenant);
        Assert.AreEqual(fixture.SecondSubject.ToKey(), fixture.IssuedSubject);
        var first = await fixture.Invoke(fixture.Form(), configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = fixture.App.ToString());
        Assert.AreEqual(200, first.Response.StatusCode);
        Assert.AreEqual(fixture.App, fixture.IssuedTenant);
        Assert.AreEqual(fixture.Subject.ToKey(), fixture.IssuedSubject);
    }

    [TestMethod]
    public async Task A_second_user_can_register_and_exchange_without_configuration_changes()
    {
        using Fixture fixture = new();
        var form = fixture.Form();
        form["subject_token"] = fixture.Assertion("subject");
        var account = new BillerAccount(fixture.App, fixture.SecondSubject);
        fixture.Registration.Setup(r => r.CheckAsync(account, It.IsAny<CancellationToken>())).ReturnsAsync(RegistrationStatus.Missing);
        fixture.AssertDenied(await fixture.Invoke(form), "registration_required");
        fixture.Registration.Setup(r => r.CheckAsync(account, It.IsAny<CancellationToken>())).ReturnsAsync(RegistrationStatus.Active);
        var response = await fixture.Invoke(form);
        Assert.AreEqual(200, response.Response.StatusCode);
        Assert.AreEqual(fixture.SecondSubject.ToKey(), fixture.IssuedSubject);
        Assert.AreEqual((fixture.App.ToString("D"), fixture.SecondSubject.ToString("D")), fixture.RoleReads.Single());
    }

    [TestMethod]
    [DataRow(RegistrationStatus.Unavailable, 503, "temporarily_unavailable")]
    [DataRow(RegistrationStatus.Missing, 400, "registration_required")]
    [DataRow(RegistrationStatus.Conflict, 400, "invalid_grant")]
    [DataRow(RegistrationStatus.Invalid, 400, "invalid_grant")]
    [DataRow(RegistrationStatus.Created, 400, "invalid_grant")]
    public async Task Registration_outcomes_are_mapped_without_role_reads_or_issuance(RegistrationStatus registration, int status, string error)
    {
        using Fixture fixture = new();
        fixture.Registration.Setup(r => r.CheckAsync(new BillerAccount(fixture.App, fixture.Subject), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registration);
        DefaultHttpContext response = await fixture.Invoke(fixture.Form());
        fixture.AssertDenied(response, error, status);
        fixture.Registration.Verify(r => r.CheckAsync(new BillerAccount(fixture.App, fixture.Subject), It.IsAny<CancellationToken>()), Times.Once);
        Assert.AreEqual(0, fixture.Descriptor.Invocations.Count);
        Assert.AreEqual("no-store", response.Response.Headers.CacheControl.ToString());
    }

    [TestMethod]
    public async Task Invoicing_registration_options_cannot_be_overridden_by_an_untrusted_header_or_generic_defaults()
    {
        using Fixture fixture = new();
        fixture.Bindings.Applications = [fixture.App, fixture.App];
        fixture.AssertDenied(await fixture.Invoke(fixture.Form()), "invalid_grant");
        fixture.Bindings.Applications = [fixture.App];
        fixture.AssertDenied(await fixture.Invoke(fixture.Form(), configure: c =>
            c.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = new Microsoft.Extensions.Primitives.StringValues([fixture.App.ToString("D"), fixture.App.ToString("D")])), "invalid_grant");
        var form = fixture.Form();
        form["subject_token"] = new string('x', 8193);
        fixture.AssertDenied(await fixture.Invoke(form), "invalid_grant");
    }

    private sealed class IdentityResponse(Func<HttpRequestMessage, HttpResponseMessage> createResponse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(createResponse(request));
        }
    }

    private sealed class EmptyRoleRepository<T>(List<(string Partition, string Row)> reads) : IRepository<T>
    {
        public Task<T?> RetrieveAsync(string partitionKey, string rowKey, IList<string>? fields = null, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual("Role", typeof(T).Name);
            Assert.IsNull(fields);
            cancellationToken.ThrowIfCancellationRequested();
            reads.Add((partitionKey, rowKey));
            return Task.FromResult<T?>(default);
        }

        public Task<bool> ExistsAsync(string partitionKey, string rowKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<T>> CreateAsync(IEnumerable<T> entities, bool replaceIfExist = false, DateTimeOffset? expiry = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<T>> UpdateAsync(IEnumerable<T> entities, bool preconditionCheck = true, bool mergeIfExists = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(IEnumerable<T> entities, bool preconditionCheck = true, bool successIfNotExist = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<EntityBag<T>> GetAsync(int limit, string? continuationToken = null, IList<string>? fields = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<EntityBag<T>> GetAsync(string partitionKey, int limit, string? continuationToken = null, IList<string>? fields = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> GetAsync(IList<string>? fields = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> GetAsync(string partitionKey, IList<string>? fields = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal sealed class Fixture : IDisposable
    {
        private const string ApiAudience = "Niobium.Invoicing.Client.Test";
        private const string Resource = "https://invoicing.example.invalid/api";
        private const string Issuer = "https://identity.example.invalid";
        private readonly RSA key = RSA.Create(2048);
        private readonly RSA otherKey = RSA.Create(2048);
        private readonly ServiceProvider services;
        private readonly IMiddleware middleware;
        public readonly Guid App = Guid.NewGuid();
        public readonly Guid Subject = Guid.NewGuid();
        public Guid Biller => Subject;
        public Guid Group => App;
        public readonly Guid SecondSubject = Guid.NewGuid();
        public readonly Guid OtherApp = Guid.NewGuid();
        public readonly Mock<IBillerRegistration> Registration = new(MockBehavior.Strict);
        public readonly InvoiceIdentityResolver Resolver;
        public readonly List<(string Partition, string Row)> RoleReads = [];
        public readonly Mock<IEntitlementDescriptor> Descriptor = new();
        public readonly Mock<ITokenBuilder> Builder = new(MockBehavior.Strict);
        public readonly InvoiceIdentityOptions Bindings;
        public readonly IOptions<IdentityServiceOptions> ConfiguredIdentity;
        public readonly PrincipalParser Parser;
        public Guid IssuedTenant { get; private set; }
        public string? IssuedSubject { get; private set; }
        public string[]? IssuedRoles { get; private set; }
        public KeyValuePair<string, string>[]? IssuedClaims { get; private set; }
        public bool NextCalled { get; private set; }

        public Fixture(IAzureTableClientFactory? roleStore = null, bool includeIncidentDescriptor = false)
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
            Bindings = new InvoiceIdentityOptions
            {
                ExchangeResource = Resource,
                Applications = [App],
            };
            Resolver = new InvoiceIdentityResolver(Microsoft.Extensions.Options.Options.Create(Bindings), Parser);
            Registration.Setup(r => r.CheckAsync(It.IsAny<BillerAccount>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(RegistrationStatus.Active);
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
            // Use the real package middleware and the real Invoicing registration adapter.
            // The framework's Role model remains internal; the local boundary tests use an
            // open-generic empty repository spy, and the storage test uses the actual Table adapter.
            IServiceCollection registrations = new ServiceCollection().AddOptions().AddLogging()
                .AddSingleton(ConfiguredIdentity).AddSingleton(Microsoft.Extensions.Options.Options.Create(Bindings))
                .AddSingleton(Parser).AddSingleton(Builder.Object).AddSingleton(Registration.Object)
                .AddSingleton(Descriptor.Object).AddTransient(typeof(Lazy<>), typeof(LazyWrapper<>))
                .AddInvoicingTokenExchange();
            if (includeIncidentDescriptor)
                registrations.AddSingleton<IEntitlementDescriptor, InvoiceOperationsEntitlementDescriptor>();
            if (roleStore == null)
            {
                registrations.AddSingleton(RoleReads);
                registrations.AddTransient(typeof(IRepository<>), typeof(EmptyRoleRepository<>));
            }
            else
            {
                registrations.AddSingleton(roleStore);
                registrations.AddTransient(typeof(IRepository<>), typeof(CloudTableRepository<>));
            }
            services = registrations.BuildServiceProvider();
            Type shared = typeof(IdentityServiceOptions).Assembly.GetType("Niobium.Platform.Identity.AccessTokenMiddleware", throwOnError: true)!;
            middleware = (IMiddleware)ActivatorUtilities.CreateInstance(services, shared);
        }

        public Dictionary<string, string> Form()
            => TokenExchangeProtocol.CreateParameters("registered-public-client", Assertion(), Resource);

        public string Assertion(string variant = "valid")
        {
            Guid app = variant == "application" ? Guid.NewGuid() : variant == "second" ? OtherApp : App;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = variant == "issuer" ? "https://other.example.invalid" : Issuer,
                Audience = app.ToString("D"),
                Claims = new Dictionary<string, object>
                {
                    [ClaimTypes.GroupSid] = app.ToString(),
                    [ClaimTypes.Sid] = (variant is "subject" or "second" ? SecondSubject : Subject).ToString(),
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
            // Tests deliberately mutate the registry to exercise each configuration; production
            // uses the same registered configuration action once when options are resolved.
            foreach (var configuration in services.GetServices<IConfigureOptions<IdentityServiceOptions>>())
                configuration.Configure(ConfiguredIdentity.Value);
            await middleware.InvokeAsync(context, _ => { NextCalled = true; return Task.CompletedTask; });
            return context;
        }

        public JsonDocument Response(DefaultHttpContext context)
        {
            context.Response.Body.Position = 0;
            return JsonDocument.Parse(context.Response.Body);
        }

        public void AssertDenied(DefaultHttpContext context, string expected, int status = 400)
        {
            Assert.AreEqual(status, context.Response.StatusCode);
            using JsonDocument json = Response(context);
            Assert.AreEqual(expected, json.RootElement.GetProperty("error").GetString());
            Assert.IsFalse(NextCalled);
            Assert.AreEqual(0, RoleReads.Count);
            Assert.AreEqual(0, Builder.Invocations.Count);
        }

        public void Dispose()
        {
            key.Dispose(); otherKey.Dispose(); services.Dispose();
        }
    }
}
