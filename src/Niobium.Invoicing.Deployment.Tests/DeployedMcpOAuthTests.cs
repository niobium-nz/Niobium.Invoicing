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
        string mode = Required("TEST_MCP_OAUTH_ACCESS");
        Assert.IsTrue(mode is "disabled" or "read" or "read-draft");
        string signedSetting = Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_SIGNED_CHATGPT") ?? "false";
        Assert.IsTrue(signedSetting is "false" or "true");
        bool signedClient = signedSetting == "true";
        Assert.IsFalse(signedClient && mode == "disabled");
        string[] workflow = (Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_WORKFLOW_PERMISSIONS") ?? String.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
        (string Permission, string[] Tools)[] supportedWorkflow =
        [
            ("directory", [McpBilleeWire.Selected.List, McpBilleeWire.Selected.Get, "list_invoices", "get_invoice", "preview_invoice_issue"]),
            (McpBilleeWire.Selected.Permission, [McpBilleeWire.Selected.Create, McpBilleeWire.Selected.Update, McpBilleeWire.Selected.Disable]),
            ("issue", ["issue_invoice"]),
        ];
        Assert.IsTrue(workflow.SequenceEqual(supportedWorkflow.Select(entry => entry.Permission).Where(workflow.Contains)));
        Assert.IsTrue(mode != "disabled" || workflow.Length == 0);
        string verification = Required("TEST_OAUTH_VERIFICATION");
        bool rollbackDrill = Environment.GetEnvironmentVariable("TEST_ROLLBACK_DRILL") == "true";
        if (rollbackDrill)
        {
            Assert.IsTrue(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/heads/main" &&
                Environment.GetEnvironmentVariable("AZURE_ENV_NAME") == "test" &&
                Environment.GetEnvironmentVariable("TEST_ENVIRONMENT") == "test" &&
                verification == "interactive" && mode != "disabled", "Rollback continuity is a reviewed hosted synthetic TEST-only drill.");
        }
        Assert.IsTrue(verification is "interactive" or "discovery");
        Assert.AreEqual(verification == "interactive" && mode != "disabled", !String.IsNullOrWhiteSpace(client));
        // Pin the public destination independently of deployment inputs before using any credentials.
        const string approvedOrigin = "https://test.api.invoicing.niobium.co.nz";
        const string resource = approvedOrigin + "/mcp";
        string expectedCommit = verifiedTestCommit ?? throw new InvalidOperationException("OAuth verification requires a verified TEST deployment.");
        using HttpClient oauth = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(approvedOrigin),
            Timeout = http.Timeout,
        };
        using HttpResponseMessage health = await oauth.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using JsonDocument deployed = JsonDocument.Parse(await health.Content.ReadAsStreamAsync());
        Assert.AreEqual(expectedCommit, deployed.RootElement.GetProperty("commit").GetString(), "The OAuth host must report the tested deployment commit.");
        McpBilleeWire.Selected.AssertDeployed(deployed.RootElement);
        bool transportChallenges = McpOAuthChallengeWire.Select(deployed.RootElement);
        Assert.IsTrue(transportChallenges, "This runtime candidate must declare MCP OAuth HTTP challenge version 1.");

        if (mode == "disabled")
        {
            const string discoveryPath = "/.well-known/oauth-authorization-server";
            using HttpResponseMessage disabled = await http.GetAsync(discoveryPath);
            using HttpResponseMessage publicDiscovery = await oauth.GetAsync(discoveryPath);
            Assert.AreEqual(HttpStatusCode.NotFound, disabled.StatusCode, "The TEST authority must match the disabled policy.");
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
        McpOAuthChallengeWire.AssertAuthentication(challenge, invalidPresentedToken: false, transportChallenges);
        using HttpResponseMessage invalidBearer = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            "invalid-synthetic-access-token", transport: oauth);
        McpOAuthChallengeWire.AssertAuthentication(invalidBearer, invalidPresentedToken: true, transportChallenges);
        AuthenticationHeaderValue bearerChallenge = challenge.Headers.WwwAuthenticate.Single();
        Assert.AreEqual("Bearer", bearerChallenge.Scheme);
        Assert.IsNotNull(bearerChallenge.Parameter);
        string metadata = approvedOrigin + "/.well-known/oauth-protected-resource/mcp";
        Assert.IsTrue(bearerChallenge.Parameter.Contains($"resource_metadata=\"{metadata}\"", StringComparison.Ordinal));
        string scopes = mode == "read" || signedClient ? InvoiceMcpReadRole : InvoiceMcpReadRole + " " + InvoiceMcpDraftRole;
        Assert.IsTrue(bearerChallenge.Parameter.Contains($"scope=\"{scopes}\"", StringComparison.Ordinal));

        using HttpResponseMessage discovery = await oauth.GetAsync("/.well-known/oauth-authorization-server");
        Assert.AreEqual(HttpStatusCode.OK, discovery.StatusCode);
        using JsonDocument advertised = JsonDocument.Parse(await discovery.Content.ReadAsStreamAsync());
        Assert.IsTrue(advertised.RootElement.GetProperty("issuer").GetString() == approvedOrigin);
        Assert.AreEqual(approvedOrigin + "/oauth/authorize", advertised.RootElement.GetProperty("authorization_endpoint").GetString());
        Assert.IsTrue(advertised.RootElement.GetProperty("token_endpoint").GetString() == approvedOrigin + "/oauth/token");
        Assert.AreEqual(approvedOrigin + "/oauth/revoke", advertised.RootElement.GetProperty("revocation_endpoint").GetString());
        Assert.IsTrue(advertised.RootElement.GetProperty("grant_types_supported")
            .EnumerateArray().Any(grant => grant.GetString() == "refresh_token"));
        Assert.IsTrue(advertised.RootElement.GetProperty("code_challenge_methods_supported")
            .EnumerateArray().Any(method => method.GetString() == "S256"));
        Assert.IsTrue(advertised.RootElement.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        string?[] authentication = advertised.RootElement.GetProperty("token_endpoint_auth_methods_supported")
            .EnumerateArray().Select(method => method.GetString()).ToArray();
        Assert.IsTrue(authentication.Contains("client_secret_basic", StringComparer.Ordinal));
        Assert.IsTrue(authentication.Contains("client_secret_post", StringComparer.Ordinal));
        Assert.AreEqual(signedClient, advertised.RootElement.TryGetProperty("client_id_metadata_document_supported", out JsonElement cimd));
        Assert.AreEqual(signedClient, authentication.Contains("private_key_jwt", StringComparer.Ordinal));
        if (signedClient)
        {
            Assert.IsTrue(cimd.GetBoolean());
            Assert.AreEqual("RS256", advertised.RootElement.GetProperty("token_endpoint_auth_signing_alg_values_supported")[0].GetString());
            using FormUrlEncodedContent invalidSigned = new(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = "https://chatgpt.com/oauth/client.json",
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = "invalid-synthetic-assertion",
                ["refresh_token"] = "invalid-synthetic-refresh",
                ["resource"] = resource,
            });
            await RequireRetainedTestReleaseAsync();
            using HttpResponseMessage refusedSigned = await oauth.PostAsync("/oauth/token", invalidSigned);
            Assert.AreEqual(HttpStatusCode.BadRequest, refusedSigned.StatusCode);
            using JsonDocument refused = JsonDocument.Parse(await refusedSigned.Content.ReadAsStreamAsync());
            Assert.AreEqual("invalid_client", refused.RootElement.GetProperty("error").GetString());
        }
        using HttpResponseMessage protectedResource = await oauth.GetAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.AreEqual(HttpStatusCode.OK, protectedResource.StatusCode);
        using JsonDocument expectedResource = JsonDocument.Parse(await protectedResource.Content.ReadAsStreamAsync());
        Assert.IsTrue(expectedResource.RootElement.GetProperty("resource").GetString() == resource);
        Assert.IsTrue(expectedResource.RootElement.GetProperty("authorization_servers")[0].GetString() == approvedOrigin);

        string[] requestedWorkflowScopes = workflow.Select(permission => "invoicing.mcp." + permission).ToArray();
        string[] knownWorkflowScopes = ["invoicing.mcp.directory", "invoicing.mcp.customers", "invoicing.mcp.billees", "invoicing.mcp.issue"];
        foreach (JsonElement document in new[] { advertised.RootElement, expectedResource.RootElement })
        {
            string?[] expanded = document.GetProperty("scopes_supported").EnumerateArray().Select(value => value.GetString())
                .Where(value => knownWorkflowScopes.Contains(value, StringComparer.Ordinal)).ToArray();
            CollectionAssert.AreEqual(requestedWorkflowScopes, expanded);
        }

        if (String.IsNullOrWhiteSpace(client))
        {
            TestContext.WriteLine("MCP OAuth public discovery verified without client credentials.");
            return;
        }
        var first = await VerifyBrowserAsync(await RegistrationFixture.StartAsync(FirstApplication), verifyWorkflow: true);
        if (rollbackDrill)
            return;
        if (mode == "read-draft" || workflow.Contains("directory"))
            await VerifyBrowserAsync(await RegistrationFixture.StartAsync(FirstApplication), first);
        if (OtherApplication is Guid second)
            await VerifyBrowserAsync(await RegistrationFixture.StartAsync(second));

        async Task<(Guid User, string ReadToken, string? DirectoryToken)> VerifyBrowserAsync(RegistrationFixture fixture,
            (Guid User, string ReadToken, string? DirectoryToken)? otherAccount = null, bool verifyWorkflow = false)
        {
            string callback = Required("TEST_MCP_OAUTH_CALLBACK");
            string secret = Required("TEST_MCP_OAUTH_CLIENT_SECRET");
            Guid application = fixture.Application;
            string business = "Synthetic TEST biller " + Guid.NewGuid().ToString("N");

            string verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            Dictionary<string, string?> query = AuthorizeQuery(verifier, InvoiceMcpReadRole);
            query["redirect_uri"] = "https://unregistered.example.invalid/callback";
            await RequireRetainedTestReleaseAsync();
            using HttpResponseMessage unregistered = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", query));
            Assert.AreEqual(HttpStatusCode.BadRequest, unregistered.StatusCode);
            Assert.IsNull(unregistered.Headers.Location);
            query["redirect_uri"] = callback;
            string code = await SignInAsync(query, checkMissingCookie: true, browserCompletion: true);
            Guid owner = fixture.User;
            Assert.IsTrue(otherAccount?.User != owner);

            using HttpResponseMessage wrongVerifier = await RedeemAsync(code, Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));
            await AssertDeniedExchange(wrongVerifier, "invalid_grant");
            using HttpResponseMessage wrongResource = await RedeemAsync(code, verifier, "https://unregistered.example.invalid/mcp");
            await AssertDeniedExchange(wrongResource, "invalid_target");
            using HttpResponseMessage answer = await RedeemAsync(code, verifier);
            string original = await ExpectOAuthTokenAsync(answer, InvoiceMcpReadRole, revokeAfter: false);
            string refresh = await ReadRefreshAsync(answer);
            if (rollbackDrill)
            {
                // Keep the *original* authorized refresh family entirely in
                // this process. It must renew on the restored binary without
                // sign-in, not be replaced by a newly created post-rollback grant.
                string retained = refresh;
                try
                {
                    long retainedInvoice = await SeedInvoice(owner, application, String.Empty);
                    using HttpResponseMessage before = await ReadStatusAsync(retainedInvoice, original, oauth);
                    Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);
                    using JsonDocument originalStatus = await McpMessage(before);
                    JsonElement expectedStatus = originalStatus.RootElement.GetProperty("result").GetProperty("structuredContent").Clone();
                    await ApplyReviewedRollbackAsync();
                    using HttpResponseMessage restored = await RefreshAsync(retained);
                    string restoredBearer = await ExpectOAuthTokenAsync(restored, InvoiceMcpReadRole, revokeAfter: false);
                    retained = await ReadRefreshAsync(restored);
                    JsonWebToken restoredIdentity = new(restoredBearer);
                    Assert.IsTrue(Guid.Parse(restoredIdentity.Subject) == owner &&
                        Guid.Parse(restoredIdentity.GetPayloadValue<string>("biller")) == owner &&
                        Guid.Parse(restoredIdentity.GetPayloadValue<string>("management_group")) == application);
                    using HttpResponseMessage after = await ReadStatusAsync(retainedInvoice, restoredBearer, oauth);
                    Assert.AreEqual(HttpStatusCode.OK, after.StatusCode);
                    using JsonDocument restoredStatus = await McpMessage(after);
                    Assert.IsTrue(JsonElement.DeepEquals(expectedStatus,
                        restoredStatus.RootElement.GetProperty("result").GetProperty("structuredContent")),
                        "The same saved synthetic invoice must remain readable with the original refreshed consent.");
                    TestContext.WriteLine("Restored exact package; the pre-rollback synthetic OAuth family renewed without sign-in and the same owned invoice status matched.");
                    return (owner, restoredBearer, null);
                }
                finally
                {
                    // Only the synthetic family just created here, never a
                    // real user or the entire OAuth transaction table.
                    using HttpResponseMessage removed = await SendClientAsync("/oauth/revoke", new()
                    {
                        ["token"] = retained, ["token_type_hint"] = "refresh_token",
                    });
                    Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode, "Synthetic rollback grant cleanup must be verified.");
                    using HttpResponseMessage denied = await RefreshAsync(retained);
                    await AssertDeniedExchange(denied, "invalid_grant");
                }
            }
            using HttpResponseMessage increase = await RefreshAsync(refresh, InvoiceMcpReadRole + " " + InvoiceMcpDraftRole);
            await AssertDeniedExchange(increase, "invalid_scope");
            foreach (string permission in requestedWorkflowScopes)
            {
                using HttpResponseMessage escalated = await RefreshAsync(refresh, InvoiceMcpReadRole + " " + permission);
                await AssertDeniedExchange(escalated, "invalid_scope");
            }
            using HttpResponseMessage renewed = await RefreshAsync(refresh);
            string bearer = await ExpectOAuthTokenAsync(renewed, InvoiceMcpReadRole, revokeAfter: false);
            string replacement = await ReadRefreshAsync(renewed);
            Assert.IsTrue(original != bearer && refresh != replacement, "Refresh must replace both credentials.");
            using HttpResponseMessage duplicate = await RefreshAsync(refresh);
            await AssertDeniedExchange(duplicate, "invalid_grant");
            using HttpResponseMessage revoked = await RefreshAsync(replacement);
            await AssertDeniedExchange(revoked, "invalid_grant");
            TestContext.WriteLine("MCP refresh rotated the read grant, blocked escalation and revoked the family on replay.");
            using HttpResponseMessage replay = await RedeemAsync(code, verifier);
            await AssertDeniedExchange(replay, "invalid_grant");

            JsonWebToken readToken = new(bearer);
            Assert.IsTrue(Guid.Parse(readToken.Subject) == owner && Guid.Parse(readToken.GetPayloadValue<string>("biller")) == owner);
            Assert.IsTrue(Guid.Parse(readToken.GetPayloadValue<string>("management_group")) == application);
            long ownedInvoice = await SeedInvoice(owner, application, String.Empty);
            using HttpResponseMessage owned = await ReadStatusAsync(ownedInvoice, bearer, oauth);
            Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
            using JsonDocument ownedStatus = await McpMessage(owned);
            Assert.IsTrue(ownedStatus.RootElement.GetProperty("result").TryGetProperty("structuredContent", out _));

            TableEntity reference = await Read(ownedInvoice, owner);
            Guid group = reference.GetGuid(nameof(Invoice.Tenant)) ?? Guid.Empty;
            Assert.AreNotEqual(Guid.Empty, group, "The configured TEST reference requires a management group.");
            string? currency = reference.GetString(nameof(Invoice.GrandTotalCurrency));
            Assert.IsTrue(currency is "NZD" or "AUD", "The TEST reference requires a supported currency.");
            Guid other = (await SecondUser.Value).User;
            long foreignBiller = await SeedInvoice(issuer: other, group: group, recipient: String.Empty);
            long foreignGroup = await SeedInvoice(issuer: owner, group: Guid.NewGuid(), recipient: String.Empty);
            foreach (long unrelated in new[] { foreignBiller, foreignGroup })
            {
                using HttpResponseMessage foreign = await ReadStatusAsync(unrelated, bearer, oauth);
                Assert.AreEqual(HttpStatusCode.OK, foreign.StatusCode);
                using JsonDocument foreignStatus = await McpMessage(foreign);
                JsonElement denied = foreignStatus.RootElement.GetProperty("result");
                Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
                Assert.IsFalse(denied.TryGetProperty("structuredContent", out _));
            }

            using HttpResponseMessage applicationApi = await LifecycleRequest(ownedInvoice, "status", null, bearer, owner, oauth);
            Assert.AreEqual(HttpStatusCode.Unauthorized, applicationApi.StatusCode);

            bool exercisingWorkflow = verifyWorkflow && workflow.Length > 0;
            // A first account proving the scoped MCP journey uses its five-code budget on
            // interactive client sign-ins, not a redundant backend application exchange.
            // The dedicated exchange test and non-workflow browser account(s) still prove
            // legacy first issuance independently. No service limits or grants are changed.
            if (!exercisingWorkflow)
            {
                string applicationToken = await ExchangeRegisteredAsync(fixture);
                await VerifyFirstIssueAsync(owner, application, applicationToken, business);
            }

            string? ownDirectory = null;
            if (exercisingWorkflow)
            {
                Dictionary<string, string> grants = new(StringComparer.Ordinal);
                // Request each grant independently so another allowed scope cannot hide
                // an accidental permission implication.
                foreach ((string permission, string[] tools) in supportedWorkflow)
                {
                    string scope = InvoiceMcpReadRole + " invoicing.mcp." + permission;
                    string workflowVerifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
                    var workflowQuery = AuthorizeQuery(workflowVerifier, scope);
                    if (!workflow.Contains(permission))
                    {
                        await RequireRetainedTestReleaseAsync();
                        using HttpResponseMessage refusal = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", workflowQuery));
                        Assert.AreEqual(HttpStatusCode.SeeOther, refusal.StatusCode);
                        Assert.IsNotNull(refusal.Headers.Location);
                        Assert.AreEqual("invalid_scope", QueryHelpers.ParseQuery(refusal.Headers.Location.Query)["error"].ToString());
                        continue;
                    }
                    string workflowCode = await SignInAsync(workflowQuery, checkMissingCookie: false);
                    using HttpResponseMessage workflowAnswer = await RedeemAsync(workflowCode, workflowVerifier);
                    string granted = await ExpectOAuthTokenAsync(workflowAnswer, scope);
                    Assert.AreEqual(owner, Guid.Parse(new JsonWebToken(granted).Subject));
                    await VerifyMcpToolsAsync(granted, oauth, ["get_invoice_status", "preview_invoice_draft", "get_invoice_draft", .. tools]);
                    grants.Add(permission, granted);
                }
                grants.TryGetValue("directory", out ownDirectory);
                await VerifyMcpWorkflowAsync(owner, application, bearer, grants, oauth, transportChallenges);
                TestContext.WriteLine("Explicit MCP workflow grants and discovery verified; legacy credentials retain their original tools.");
            }

            if (otherAccount is { DirectoryToken: not null } firstDirectory)
            {
                string scope = InvoiceMcpReadRole + " invoicing.mcp.directory";
                string directoryVerifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
                string directoryCode = await SignInAsync(AuthorizeQuery(directoryVerifier, scope), checkMissingCookie: false);
                using HttpResponseMessage directoryAnswer = await RedeemAsync(directoryCode, directoryVerifier);
                string directoryBearer = await ExpectOAuthTokenAsync(directoryAnswer, scope);
                JsonWebToken directoryToken = new(directoryBearer);
                Assert.AreEqual(owner, Guid.Parse(directoryToken.Subject));
                Assert.AreEqual(application, Guid.Parse(directoryToken.GetPayloadValue<string>("management_group")));
                await VerifyMcpOwnerParityAsync(firstDirectory.User, firstDirectory.DirectoryToken, owner, directoryBearer,
                    application, oauth);
            }

            string draftScope = InvoiceMcpReadRole + " " + InvoiceMcpDraftRole;
            string draftVerifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            if (mode == "read")
            {
                var excessive = AuthorizeQuery(draftVerifier, draftScope);
                await RequireRetainedTestReleaseAsync();
                using HttpResponseMessage refusal = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", excessive));
                Assert.AreEqual(HttpStatusCode.SeeOther, refusal.StatusCode);
                Assert.IsNotNull(refusal.Headers.Location);
                Assert.AreEqual("invalid_scope", QueryHelpers.ParseQuery(refusal.Headers.Location.Query)["error"].ToString());
                if (transportChallenges)
                {
                    using HttpResponseMessage disallowed = await McpRequest(
                        """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"create_invoice_draft","arguments":{}}}""",
                        bearer, transport: oauth);
                    McpOAuthChallengeWire.AssertDisallowed(disallowed);
                }
                await VerifyMcpToolsAsync(bearer, oauth, "get_invoice_status", "preview_invoice_draft", "get_invoice_draft");
                await VerifyReadOnlyPreviewAsync(owner, bearer, oauth);
                string retryVerifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
                string retryCode = await SignInAsync(AuthorizeQuery(retryVerifier, InvoiceMcpReadRole), checkMissingCookie: false, browserCompletion: true);
                using HttpResponseMessage retry = await RedeemAsync(retryCode, retryVerifier);
                string retryBearer = await ExpectOAuthTokenAsync(retry, InvoiceMcpReadRole);
                Assert.AreEqual(owner, Guid.Parse(new JsonWebToken(retryBearer).Subject));
                TestContext.WriteLine("MCP OAuth interactive read-only sign-in verified. Draft scope was refused.");
                return (owner, bearer, ownDirectory);
            }
            string draftCode = await SignInAsync(AuthorizeQuery(draftVerifier, draftScope), checkMissingCookie: false, browserCompletion: true);
            using HttpResponseMessage draftAnswer = await RedeemAsync(draftCode, draftVerifier);
            string draftBearer = await ExpectOAuthTokenAsync(draftAnswer, draftScope);
            Assert.IsTrue(Guid.TryParse(new JsonWebToken(draftBearer).Subject, out Guid subject) && subject == owner,
                "Each grant must identify the independently authenticated Identity account.");
            await VerifyMcpDraftAsync(owner, group, owner, bearer, draftBearer, oauth, currency, otherAccount?.ReadToken, transportChallenges);
            TestContext.WriteLine("MCP OAuth sign-in, code redemption, ownership and all four scoped tools verified with the registered TEST client.");

            return (owner, bearer, ownDirectory);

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

            async Task<string> SignInAsync(Dictionary<string, string?> authorization, bool checkMissingCookie, bool browserCompletion = false)
            {
                await RequireRetainedTestReleaseAsync();
                using HttpResponseMessage pending = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", authorization));
                Assert.AreEqual(HttpStatusCode.OK, pending.StatusCode);
                Assert.IsTrue(pending.Headers.CacheControl?.NoStore == true);
                string[] cookies = pending.Headers.GetValues("Set-Cookie")
                    .Where(value => value.StartsWith("__Host-invoicing-oauth-", StringComparison.Ordinal)).ToArray();
                Assert.HasCount(1, cookies);
                Assert.IsTrue(cookies[0].Contains("; secure", StringComparison.OrdinalIgnoreCase)
                    && cookies[0].Contains("; httponly", StringComparison.OrdinalIgnoreCase));
                string form = await pending.Content.ReadAsStringAsync();
                Assert.IsTrue(form.Contains("finish connecting", StringComparison.Ordinal));
                Dictionary<string, string> login = new()
                {
                    ["transaction"] = OAuthFormField(form, "transaction"),
                    ["csrf"] = OAuthFormField(form, "csrf"),
                };
                if (OtherApplication.HasValue)
                    login["application"] = application.ToString("D");
                if (checkMissingCookie)
                {
                    using HttpResponseMessage noCookie = await PostLoginAsync(new(login)
                    {
                        ["account"] = "unused", ["password"] = "unused",
                    }, null);
                    Assert.AreEqual(HttpStatusCode.Forbidden, noCookie.StatusCode);
                }
                fixture.AddEmail(login);
                using HttpResponseMessage emailStep = await PostLoginAsync(login, cookies[0].Split(';', 2)[0]);
                Assert.AreEqual(HttpStatusCode.OK, emailStep.StatusCode);
                string page = await emailStep.Content.ReadAsStringAsync();
                Assert.IsTrue(page.Contains("Verify your email", StringComparison.Ordinal)
                    && page.Contains("No email is sent in TEST", StringComparison.Ordinal)
                    && login["transaction"] == OAuthFormField(page, "transaction")
                    && login["csrf"] == OAuthFormField(page, "csrf"), "Email verification must preserve the browser transaction.");
                await fixture.AddCodeAsync(login);
                using HttpResponseMessage signedIn = await PostLoginAsync(login, cookies[0].Split(';', 2)[0], browserCompletion);
                Assert.AreEqual(checkMissingCookie || browserCompletion ? HttpStatusCode.OK : HttpStatusCode.SeeOther, signedIn.StatusCode,
                    "A fresh account must register once. The second sign-in must skip the form.");
                await fixture.ConfirmRedemptionAsync();
                using HttpResponseMessage? registered = checkMissingCookie
                    ? await RegisterAsync(signedIn, cookies[0].Split(';', 2)[0], browserCompletion) : null;
                HttpResponseMessage completed = registered ?? signedIn;
                Uri destination;
                if (browserCompletion)
                {
                    Assert.AreEqual(HttpStatusCode.OK, completed.StatusCode);
                    Assert.IsNull(completed.Headers.Location);
                    Assert.AreEqual("text/html", completed.Content.Headers.ContentType?.MediaType);
                    Assert.IsTrue(completed.Headers.CacheControl?.NoStore == true);
                    Assert.IsTrue(completed.Headers.TryGetValues("Referrer-Policy", out var referrer) && referrer.Single() == "no-referrer");
                    string completion = await completed.Content.ReadAsStringAsync();
                    Assert.IsTrue(completion.Contains("Signed in successfully", StringComparison.Ordinal)
                        && completion.Contains("finish connecting", StringComparison.Ordinal)
                        && completion.Contains("Continue to ", StringComparison.Ordinal)
                        && !completion.Contains("<script", StringComparison.OrdinalIgnoreCase)
                        && !completion.Contains("http-equiv", StringComparison.OrdinalIgnoreCase));
                    // Extract the actual HTML link without contacting the third-party callback
                    // or logging any of its parameters. Redeem exactly as the existing client.
                    Match link = Regex.Match(completion, """<a class="continue" rel="noreferrer" href="([^"]+)">""",
                        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                    Assert.IsTrue(link.Success, "Missing browser completion action.");
                    destination = new Uri(WebUtility.HtmlDecode(link.Groups[1].Value));
                    TestContext.WriteLine("Browser sign-in confirmation and exact registered callback received.");
                }
                else
                {
                    Assert.AreEqual(HttpStatusCode.SeeOther, completed.StatusCode);
                    destination = completed.Headers.Location ?? throw new InvalidOperationException("Missing authorization callback.");
                }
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

            async Task<HttpResponseMessage> RegisterAsync(HttpResponseMessage pending, string cookie, bool browserCompletion)
            {
                string form = await pending.Content.ReadAsStringAsync();
                Assert.IsTrue(form.Contains("Register as a biller", StringComparison.Ordinal));
                await RequireRetainedTestReleaseAsync();
                using HttpRequestMessage request = new(HttpMethod.Post, "/oauth/register");
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
                if (browserCompletion)
                    request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["transaction"] = OAuthFormField(form, "transaction"), ["csrf"] = OAuthFormField(form, "csrf"),
                    ["action"] = "save", ["BusinessName"] = business, ["Culture"] = "en-NZ",
                    ["TimeZone"] = "Pacific/Auckland", ["Country"] = "NZ", ["Currency"] = "NZD",
                });
                return await oauth.SendAsync(request);
            }

            async Task<HttpResponseMessage> PostLoginAsync(Dictionary<string, string> login, string? browserCookie, bool browserCompletion = false)
            {
                await RequireRetainedTestReleaseAsync();
                using HttpRequestMessage request = new(HttpMethod.Post, "/oauth/login");
                if (browserCookie != null)
                    request.Headers.TryAddWithoutValidation("Cookie", browserCookie);
                if (browserCompletion)
                    request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                request.Content = new FormUrlEncodedContent(login);
                return await oauth.SendAsync(request);
            }

            async Task<string> ExpectOAuthTokenAsync(HttpResponseMessage response, string scope, bool revokeAfter = true)
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
                using JsonDocument token = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                Assert.AreEqual(scope, token.RootElement.GetProperty("scope").GetString());
                if (revokeAfter)
                {
                    string current = await ReadRefreshAsync(response);
                    using HttpResponseMessage revoke = await SendClientAsync("/oauth/revoke", new()
                    {
                        ["token"] = current, ["token_type_hint"] = "refresh_token",
                    });
                    Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode);
                    using HttpResponseMessage denied = await RefreshAsync(current);
                    await AssertDeniedExchange(denied, "invalid_grant");
                }
                return token.RootElement.GetProperty("access_token").GetString()
                    ?? throw new InvalidOperationException("No scoped token was issued.");
            }

            static async Task<string> ReadRefreshAsync(HttpResponseMessage response)
            {
                using JsonDocument token = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                string? value = token.RootElement.GetProperty("refresh_token").GetString();
                Assert.IsFalse(String.IsNullOrWhiteSpace(value));
                return value;
            }

            async Task<HttpResponseMessage> RedeemAsync(string authorizationCode, string proof, string? requestedResource = null)
            {
                Dictionary<string, string> values = new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = authorizationCode, ["redirect_uri"] = callback,
                    ["resource"] = requestedResource ?? resource, ["code_verifier"] = proof,
                };
                return await SendClientAsync("/oauth/token", values);
            }

            Task<HttpResponseMessage> RefreshAsync(string token, string? scope = null)
            {
                Dictionary<string, string> values = new()
                {
                    ["grant_type"] = "refresh_token", ["refresh_token"] = token,
                };
                if (scope != null)
                    values["scope"] = scope;
                return SendClientAsync("/oauth/token", values);
            }

            async Task<HttpResponseMessage> SendClientAsync(string path, Dictionary<string, string> values)
            {
                // Exact already-created synthetic family revocation remains a
                // separate credential-safety cleanup on the pinned TEST origin;
                // no new token issuance after a latched release drift.
                if (path != "/oauth/revoke") await RequireRetainedTestReleaseAsync();
                using HttpRequestMessage request = new(HttpMethod.Post, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(
                        WebUtility.UrlEncode(client) + ":" + WebUtility.UrlEncode(secret))));
                request.Content = new FormUrlEncodedContent(values);
                return await oauth.SendAsync(request);
            }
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
