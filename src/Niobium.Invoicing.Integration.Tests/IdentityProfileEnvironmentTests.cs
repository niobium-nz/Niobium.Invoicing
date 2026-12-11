using Microsoft.Extensions.Configuration;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public class IdentityProfileEnvironmentTests
{
    private const string Test = "https://test.api.identity.niobium.co.nz";
    private const string Prod = "https://api.identity.niobium.co.nz";

    private static void Validate(string? site, string? marker, string? host, string? endpoint = null, bool cloud = false, string? advertised = null)
    {
        var configuration = new Dictionary<string, string?> {
            ["WEBSITE_SITE_NAME"] = site, ["INVOICING_DEPLOYMENT_ENVIRONMENT"] = marker,
            ["ProfileOptions:ProfileServiceHost"] = host, ["ProfileOptions:ProfileServiceEndpoint"] = endpoint,
            ["WEBSITE_INSTANCE_ID"] = cloud ? "fixture-instance" : null, ["WEBSITE_HOSTNAME"] = advertised
        };
        IdentityProfileEnvironment.Validate(new ConfigurationBuilder().AddInMemoryCollection(configuration).Build());
    }

    [TestMethod]
    [DataRow("niobiuminvoicing-func-test", "test", Test)]
    [DataRow("niobiuminvoicing-func-prod", "prod", Prod)]
    [DataRow("niobiuminvoicing-func-test", null, Test + "/")]
    [DataRow(null, "test", Test)]
    public void Matching_azure_environment_starts(string? site, string? marker, string host)
        => Validate(site, marker, host, "/profile", cloud: true);

    [TestMethod]
    [DataRow("niobiuminvoicing-func-test", "test", Prod)]
    [DataRow("niobiuminvoicing-func-prod", "prod", Test)]
    [DataRow("niobiuminvoicing-func-test", "prod", Prod)]
    [DataRow("niobiuminvoicing-func-test", "test", null)]
    [DataRow("niobiuminvoicing-func-test", "test", "http://127.0.0.1")]
    [DataRow("niobiuminvoicing-func-dev", "dev", Prod)]
    [DataRow("unrecognized-host", "test", Test)]
    [DataRow(null, null, Test)]
    public void Wrong_or_unknown_cloud_target_stops_before_any_call(string? site, string? marker, string? host)
        => Assert.ThrowsExactly<InvalidOperationException>(() => Validate(site, marker, host, cloud: true));

    [TestMethod]
    public async Task Actual_worker_exits_before_Functions_bootstrap_for_a_misrouted_TEST()
    {
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? (Environment.GetEnvironmentVariable("DOTNET_ROOT") is string root
            ? Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet") : "dotnet");
        var start = new System.Diagnostics.ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(IdentityProfileEnvironment).Assembly.Location);
        start.Environment["WEBSITE_SITE_NAME"] = "niobiuminvoicing-func-test";
        start.Environment["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "test";
        start.Environment["PROFILEOPTIONS__PROFILESERVICEHOST"] = Prod;
        using var worker = System.Diagnostics.Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            string diagnostic = await worker.StandardError.ReadToEndAsync(deadline.Token);
            await worker.WaitForExitAsync(deadline.Token);
            Assert.AreEqual(1, worker.ExitCode);
            StringAssert.Contains(diagnostic, "same-environment Identity Profile origin");
        }
        finally
        {
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
        }
    }

    [TestMethod]
    public void Local_mocks_and_loopback_are_supported_without_cloud_credentials()
    {
        Validate(null, null, null);
        Validate(null, null, "http://127.0.0.1:7072", "profile");
        Validate(null, null, "http://localhost:7072", "profile", advertised: "localhost:7071");
        Assert.ThrowsExactly<InvalidOperationException>(() => Validate(null, null, "http://localhost:7072", advertised: "unrecognized.azurewebsites.net"));
        Assert.ThrowsExactly<InvalidOperationException>(() => Validate(null, null, Prod));
        Assert.ThrowsExactly<InvalidOperationException>(() => Validate(null, "test", Test, "/other"));
    }
}
