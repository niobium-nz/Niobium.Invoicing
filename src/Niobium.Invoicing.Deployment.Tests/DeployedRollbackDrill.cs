using System.Diagnostics;
using System.Text.Json;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static async Task ApplyReviewedRollbackAsync()
    {
        await RequireRetainedTestReleaseAsync();
        string root = Required("GITHUB_WORKSPACE");
        string temporary = Required("RUNNER_TEMP");
        string target = Required("TEST_ROLLBACK_TARGET_SOURCE");
        Assert.IsTrue(target.Length == 40 && target.All(c => Char.IsAsciiHexDigit(c)));
        string script = Path.Combine(root, "scripts", "rollback-release.py");
        string report = Path.Combine(temporary, "rollback-verified.json");
        Assert.IsTrue(File.Exists(script) && !File.Exists(report), "Expected the reviewed hosted rollback helper and fresh evidence path.");
        ProcessStartInfo start = new("python3")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("--current-receipt");
        start.ArgumentList.Add(Path.Combine(temporary, "rollback-current.zip"));
        start.ArgumentList.Add("--target-receipt");
        start.ArgumentList.Add(Path.Combine(temporary, "rollback-target.zip"));
        start.ArgumentList.Add("--report");
        start.ArgumentList.Add(report);
        // Keep only the exact existing hosted Azure/AZD identity and reviewed
        // operation context. AZD's saved GitHub federated login reconstructs
        // its credential in each new CLI process; it needs the same ephemeral
        // GitHub request pair, not a new role or a persisted credential.
        // Never pass the synthetic login, user/token, storage fixture or mail secret.
        ReviewedRollbackEnvironment.Restrict(start.Environment);
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the reviewed rollback helper.");
        using CancellationTokenSource budget = new(TimeSpan.FromMinutes(20));
        // Only the helper's sanitized JSON evidence is reported. The raw
        // azd/CLI streams can contain infrastructure information.
        Task stdout = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, budget.Token);
        Task stderr = child.StandardError.BaseStream.CopyToAsync(Stream.Null, budget.Token);
        try
        {
            await child.WaitForExitAsync(budget.Token);
            await Task.WhenAll(stdout, stderr);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
        Assert.AreEqual(0, child.ExitCode, "Reviewed rollback package verification failed; inspect the sanitized workflow evidence.");
        using JsonDocument proof = JsonDocument.Parse(await File.ReadAllBytesAsync(report));
        JsonElement evidence = proof.RootElement;
        Assert.AreEqual("test", evidence.GetProperty("environment").GetString());
        Assert.AreEqual(target, evidence.GetProperty("target").GetString());
        Assert.IsTrue(evidence.GetProperty("verifiedHealth").GetBoolean());
        Assert.IsTrue(evidence.GetProperty("status").GetString() is "package_deployed" or "already_running");
        // This deliberately selected historical rollback differs from ordinary
        // release drift. Rebind class cleanup only after the reviewed native
        // custody helper returned verified health and the complete target tuple
        // agrees with the exact preselected original native receipt.
        using JsonDocument selection = JsonDocument.Parse(Required("ROLLBACK_SELECTION"));
        Assert.AreEqual("test", selection.RootElement.GetProperty("tier").GetString());
        Assert.AreEqual("rollback", selection.RootElement.GetProperty("action").GetString());
        JsonElement selected = selection.RootElement.GetProperty("target");
        using JsonDocument? health = await ReadReleaseHealthAsync();
        Assert.IsNotNull(health);
        TestReleaseIdentity observed = ReadTestRelease(health.RootElement);
        Assert.IsTrue(!observed.Restored && !restoredAdmission && observed.Commit == target &&
            observed.Commit == selected.GetProperty("source").GetString() && observed.Publisher == selected.GetProperty("publisher").GetString() &&
            observed.Run == selected.GetProperty("run").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) &&
            observed.Attempt == selected.GetProperty("attempt").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
            "The selected historical rollback package does not match its complete immutable target provenance.");
        verifiedTestRelease = observed;
    }
}

internal static class ReviewedRollbackEnvironment
{
    private static readonly string[] Allowed =
    [
        "PATH", "HOME", "USERPROFILE", "AZURE_CONFIG_DIR", "AZD_CONFIG_DIR", "RUNNER_TEMP", "GITHUB_ACTIONS", "GITHUB_REF",
        "GITHUB_WORKSPACE", "AZURE_ENV_NAME", "AZURE_RESOURCE_GROUP", "AZURE_SUBSCRIPTION_ID", "AZURE_TENANT_ID",
        "AZURE_LOCATION", "ROLLBACK_SELECTION", "LANG", "LC_ALL", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE",
        "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY",
        "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_URL",
    ];

    internal static void Restrict(IDictionary<string, string?> environment)
    {
        foreach (string key in environment.Keys.Where(key => !Allowed.Contains(key, StringComparer.Ordinal)).ToArray())
            environment.Remove(key);
        // Only verify presence; never include either value in error messages.
        if (!environment.TryGetValue("ACTIONS_ID_TOKEN_REQUEST_TOKEN", out string? requestToken) ||
            String.IsNullOrWhiteSpace(requestToken) ||
            !environment.TryGetValue("ACTIONS_ID_TOKEN_REQUEST_URL", out string? requestUrl) ||
            String.IsNullOrWhiteSpace(requestUrl))
            throw new InvalidOperationException("Reviewed hosted AZD OIDC request context is unavailable.");
    }
}
