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
    public async Task Deployed_scoped_MCP_OAuth_public_contract_and_refusal()
    {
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
        // Only explicit v2 trigger-only deployed acceptance may run here.
        Assert.AreEqual("trigger-only-v2", Required("TEST_OAUTH_VERIFICATION"));
        Assert.IsFalse(Environment.GetEnvironmentVariable("TEST_ROLLBACK_DRILL") == "true",
            "Legacy interactive rollback proof is not eligible under this contract.");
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

        TestContext.WriteLine("MCP OAuth public discovery and refusal checks passed; no identity login or authorization code requested.");
    }
}
