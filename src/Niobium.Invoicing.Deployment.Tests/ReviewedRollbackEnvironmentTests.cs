namespace Niobium.Invoicing.Deployment.Tests;

/// <summary>Credential-free test of the actual child-process boundary, not a live login.</summary>
[TestClass]
public sealed class ReviewedRollbackEnvironmentTests
{
    [TestMethod]
    public void Retains_existing_hosted_federation_context_and_strips_all_application_credentials()
    {
        Dictionary<string, string?> fixture = new(StringComparer.Ordinal)
        {
            ["PATH"] = "fictional-path",
            ["AZD_CONFIG_DIR"] = "fictional-azd-configuration",
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/main",
            ["ROLLBACK_SELECTION"] = "fictional reviewed selection",
            ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "synthetic-request-context",
            ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://fictional-identity.example.invalid/token",
            ["TEST_MCP_OAUTH_CLIENT_SECRET"] = "not-a-real-secret",
            ["TEST_STORAGE_KEY"] = "not-a-real-key",
            ["AZURE_CLIENT_SECRET"] = "not-a-real-secret",
            ["MCP_OAUTH_CLIENT_SECRET"] = "not-a-real-secret",
            ["GITHUB_TOKEN"] = "not-a-real-token",
            ["ACTIONS_ID_TOKEN_REQUEST_TOKEN_EXTRA"] = "not-a-real-token",
        };
        ReviewedRollbackEnvironment.Restrict(fixture);
        CollectionAssert.AreEquivalent(new[]
        {
            "PATH", "AZD_CONFIG_DIR", "GITHUB_ACTIONS", "GITHUB_REF", "ROLLBACK_SELECTION",
            "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_URL",
        }, fixture.Keys.ToArray());
        Assert.AreEqual("synthetic-request-context", fixture["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]);
        Assert.AreEqual("https://fictional-identity.example.invalid/token", fixture["ACTIONS_ID_TOKEN_REQUEST_URL"]);
        Assert.AreEqual("fictional-azd-configuration", fixture["AZD_CONFIG_DIR"]);
    }

    [TestMethod]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_TOKEN", null)]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_TOKEN", " ")]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_URL", null)]
    [DataRow("ACTIONS_ID_TOKEN_REQUEST_URL", " ")]
    public void Refuses_missing_federation_context_without_exposing_credentials(string missing, string? value)
    {
        Dictionary<string, string?> fixture = new(StringComparer.Ordinal)
        {
            ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "synthetic-request-context",
            ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://fictional-identity.example.invalid/token",
            ["TEST_MCP_OAUTH_CLIENT_SECRET"] = "not-a-real-secret",
        };
        if (value == null) fixture.Remove(missing);
        else fixture[missing] = value;
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            ReviewedRollbackEnvironment.Restrict(fixture));
        Assert.AreEqual("Reviewed hosted AZD OIDC request context is unavailable.", error.Message);
        Assert.IsFalse(fixture.ContainsKey("TEST_MCP_OAUTH_CLIENT_SECRET"));
    }
}
