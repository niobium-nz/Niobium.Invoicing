using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Niobium.Invoicing.Deployment.Tests;

[TestClass]
public sealed class McpOAuthChallengeWireTests
{
    [TestMethod]
    [DataRow("{}", false)]
    [DataRow("{\"mcpOAuthChallengeVersion\":1}", true)]
    public void Selects_declared_transport_challenge_contract(string document, bool expected)
    {
        using JsonDocument health = JsonDocument.Parse(document);
        Assert.AreEqual(expected, McpOAuthChallengeWire.Select(health.RootElement));
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("2")]
    [DataRow("\"1\"")]
    [DataRow("true")]
    [DataRow("null")]
    public void Rejects_unknown_challenge_contract(string version)
    {
        using JsonDocument health = JsonDocument.Parse("{\"mcpOAuthChallengeVersion\":" + version + "}");
        Assert.ThrowsExactly<InvalidOperationException>(() => McpOAuthChallengeWire.Select(health.RootElement));
    }

    [TestMethod]
    public void Distinguishes_absent_invalid_and_disallowed_credentials()
    {
        using var missing = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        missing.Headers.CacheControl = new() { NoStore = true };
        missing.Headers.WwwAuthenticate.ParseAdd($"Bearer resource_metadata=\"{McpOAuthChallengeWire.Metadata}\", scope=\"invoicing.mcp.read\"");
        McpOAuthChallengeWire.AssertAuthentication(missing, invalidPresentedToken: false, transportChallenges: true);
        McpOAuthChallengeWire.AssertAuthentication(missing, invalidPresentedToken: true, transportChallenges: false);

        using var invalid = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        invalid.Headers.CacheControl = new() { NoStore = true };
        invalid.Headers.WwwAuthenticate.ParseAdd($"Bearer error=\"invalid_token\", resource_metadata=\"{McpOAuthChallengeWire.Metadata}\"");
        McpOAuthChallengeWire.AssertAuthentication(invalid, invalidPresentedToken: true, transportChallenges: true);

        using var denied = new HttpResponseMessage(HttpStatusCode.Forbidden);
        denied.Headers.CacheControl = new() { NoStore = true };
        McpOAuthChallengeWire.AssertDisallowed(denied);
    }

    [TestMethod]
    public void Step_up_preserves_the_grant_and_exact_missing_scope()
    {
        string token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            SigningCredentials = new(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)), SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object> { ["scope"] = "invoicing.mcp.read invoicing.mcp.draft" },
        });
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        response.Headers.CacheControl = new() { NoStore = true };
        response.Headers.WwwAuthenticate.ParseAdd($"Bearer error=\"insufficient_scope\", scope=\"invoicing.mcp.read invoicing.mcp.draft invoicing.mcp.directory\", resource_metadata=\"{McpOAuthChallengeWire.Metadata}\"");
        McpOAuthChallengeWire.AssertStepUp(response, token, "invoicing.mcp.directory");
    }

}
