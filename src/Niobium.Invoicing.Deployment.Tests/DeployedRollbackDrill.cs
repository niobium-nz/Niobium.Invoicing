using System.Diagnostics;
using System.Text.Json;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static async Task ApplyReviewedRollbackAsync()
    {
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
        // The rollback helper needs the existing hosted Azure/azd login only.
        // Never send the synthetic login, access or refresh token, storage
        // credential, mail fixture, or deployment secret to the subprocess.
        string[] allow =
        [
            "PATH", "HOME", "USERPROFILE", "AZURE_CONFIG_DIR", "AZD_CONFIG_DIR", "RUNNER_TEMP", "GITHUB_ACTIONS", "GITHUB_REF",
            "GITHUB_WORKSPACE", "AZURE_ENV_NAME", "AZURE_RESOURCE_GROUP", "AZURE_SUBSCRIPTION_ID", "AZURE_TENANT_ID",
            "AZURE_LOCATION", "ROLLBACK_SELECTION", "LANG", "LC_ALL", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE",
            "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY",
        ];
        foreach (string key in start.Environment.Keys.Where(key => !allow.Contains(key, StringComparer.Ordinal)).ToArray())
            start.Environment.Remove(key);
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
    }
}
