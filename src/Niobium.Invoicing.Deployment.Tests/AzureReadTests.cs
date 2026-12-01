using System.Diagnostics;

namespace Niobium.Invoicing.Deployment.Tests;

[TestClass]
public sealed class AzureReadTests
{
    [TestMethod]
    public async Task Cli_read_deadline_returns_a_retryable_transport_failure_without_partial_output()
    {
        (int code, string output, string reason) = await DeployedInvoiceTests.RunAzureReadAsync(
            WaitingCommand(), TimeSpan.FromMilliseconds(150), CancellationToken.None);

        Assert.AreNotEqual(0, code);
        Assert.AreEqual(string.Empty, output);
        Assert.AreEqual("transport-read-failed", reason);
    }

    [TestMethod]
    public async Task Cli_read_preserves_caller_cancellation()
    {
        using CancellationTokenSource caller = new();
        Task<(int Code, string Value, string Reason)> read = DeployedInvoiceTests.RunAzureReadAsync(
            WaitingCommand(), TimeSpan.FromSeconds(10), caller.Token);
        caller.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => read);
    }

    private static ProcessStartInfo WaitingCommand()
    {
        bool windows = OperatingSystem.IsWindows();
        ProcessStartInfo start = new(windows ? "powershell.exe" : "/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string[] arguments = windows
            ? ["-NoProfile", "-NonInteractive", "-Command", "Write-Output synthetic-output; Start-Sleep -Seconds 30"]
            : ["-c", "printf 'synthetic-output\n'; exec sleep 30"];
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }
}
