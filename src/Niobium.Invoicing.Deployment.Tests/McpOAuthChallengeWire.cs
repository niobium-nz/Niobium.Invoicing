using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Niobium.Invoicing.Deployment.Tests;

// Transitional independent deployment verifier. Older reviewed main revisions
// have the existing tool-result permission refusal; the new runtime explicitly
// declares the separate HTTP OAuth-challenge contract. No publisher definition
// or business wire/persistence version changes are needed for this transition.
internal static class McpOAuthChallengeWire
{
    internal const string Metadata = "https://test.api.invoicing.niobium.co.nz/.well-known/oauth-protected-resource/mcp";
    private static readonly Regex ParameterPattern = new("(?:^|,)\\s*(?<name>[A-Za-z_]+)=\"(?<value>[^\"]*)\"\\s*(?=,|$)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool Select(JsonElement health)
    {
        if (!health.TryGetProperty("mcpOAuthChallengeVersion", out JsonElement version))
            return false;
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int value) || value != 1)
            throw new InvalidOperationException("Unsupported MCP OAuth challenge contract.");
        return true;
    }

    internal static IReadOnlyDictionary<string, string> Fields(HttpResponseMessage response)
    {
        AuthenticationHeaderValue header = response.Headers.WwwAuthenticate.Single();
        Assert.AreEqual("Bearer", header.Scheme);
        Assert.IsNotNull(header.Parameter);
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (Match match in ParameterPattern.Matches(header.Parameter))
            Assert.IsTrue(fields.TryAdd(match.Groups["name"].Value, match.Groups["value"].Value), "Duplicate challenge parameter.");
        return fields;
    }

    internal static void AssertAuthentication(HttpResponseMessage response, bool invalidPresentedToken, bool transportChallenges)
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        IReadOnlyDictionary<string, string> fields = Fields(response);
        Assert.AreEqual(Metadata, fields["resource_metadata"]);
        if (invalidPresentedToken && transportChallenges)
            Assert.AreEqual("invalid_token", fields["error"]);
        else
            Assert.IsFalse(fields.ContainsKey("error"), "A missing credential is not an invalid token.");
    }

    internal static void AssertStepUp(HttpResponseMessage response, string bearer, string requiredScope)
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        IReadOnlyDictionary<string, string> fields = Fields(response);
        Assert.AreEqual(Metadata, fields["resource_metadata"]);
        Assert.AreEqual("insufficient_scope", fields["error"]);
        string[] actual = fields["scope"].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string granted = new JsonWebToken(bearer).GetPayloadValue<string>("scope");
        string[] expected = granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(requiredScope)
            .Distinct(StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEquivalent(expected, actual, "Step-up must preserve the existing grant and identify precisely the additional permission.");
        Assert.AreEqual(expected.Length, actual.Length, "Duplicate scopes in challenge.");
    }

    internal static void AssertDisallowed(HttpResponseMessage response)
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        Assert.IsFalse(response.Headers.WwwAuthenticate.Any(header => header.Parameter?.Contains("insufficient_scope", StringComparison.Ordinal) == true),
            "Do not invite a registered client to request a permission the server cannot grant.");
    }
}
