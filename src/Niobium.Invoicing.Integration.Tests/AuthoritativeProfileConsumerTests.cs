using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Profile;

namespace Niobium.Invoicing.Integration.Tests;

/// <summary>Credentials-free, actual signed-package HTTP boundary. No real Profile service or store.</summary>
[TestClass]
public sealed class AuthoritativeProfileConsumerTests
{
    private const string ChildMode = "NIOBIUM_PROFILE_RESPONSE_FIXTURE_CHILD";
    private const string HandoffName = "child-handoff";
    private const string ClaimedName = "child-handoff-claimed";
    private sealed record Reply(int Status, string? LegacyMarker = null, bool UnmatchedRoute = false);
    private sealed record Case(Reply Selected, Reply Other, RegistrationStatus Expected)
    {
        public bool ReadsOther => Selected.Status == 404;
    }
    private static readonly Reply missing = new(404);
    private static readonly Reply markedMissing = new(404, "missing");
    private static readonly Reply routeMissing = new(404, UnmatchedRoute: true);
    private static readonly Case[] cases =
    [
        new(missing, missing, RegistrationStatus.Missing),
        new(markedMissing, markedMissing, RegistrationStatus.Missing),
        new(routeMissing, routeMissing, RegistrationStatus.Missing),
        new(new(409, "missing"), missing, RegistrationStatus.Conflict),
        new(new(401), missing, RegistrationStatus.Unavailable),
        new(new(403), missing, RegistrationStatus.Unavailable),
        new(new(503), missing, RegistrationStatus.Unavailable),
        new(missing, new(409), RegistrationStatus.Conflict),
        new(missing, new(403), RegistrationStatus.Unavailable),
        new(missing, new(503), RegistrationStatus.Unavailable),
    ];

    [TestMethod]
    public async Task Signed_authoritative_Profile_responses_reach_existing_read_only_registration_with_no_writes()
    {
        // Only the dedicated test child has fixture certificate trust. Never
        // alter the parent test runner's trust store or TLS validation.
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The isolated OpenSSL trust fixture runs on the native Ubuntu verifier.");
        if (Environment.GetEnvironmentVariable(ChildMode) is string mode)
        {
            Assert.IsTrue(mode == "1" && Console.IsInputRedirected,
                "The fixture child must receive a dedicated private handoff, not ambient configuration.");
            string privateHome = Environment.GetEnvironmentVariable("HOME") ?? "";
            string trustDirectory = Path.Combine(privateHome, "roots");
            Assert.IsTrue(Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") == privateHome
                && Environment.GetEnvironmentVariable("SSL_CERT_DIR") == trustDirectory
                && Environment.GetEnvironmentVariable("SSL_CERT_FILE") == Path.Combine(trustDirectory, "fixture-root.pem"),
                "Only the dedicated child's private fixture trust is allowed.");
            using CancellationTokenSource handoffDeadline = new(TimeSpan.FromSeconds(5));
            string childOrigin = await ClaimChildHandoffAsync(privateHome, Console.In, handoffDeadline.Token);
            await ExerciseConsumerAsync(childOrigin);
            return;
        }

        using RSA rootKey = RSA.Create(2048);
        CertificateRequest rootRequest = new("CN=Synthetic Profile Fixture Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 root = rootRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        using RSA serverKey = RSA.Create(2048);
        CertificateRequest serverRequest = new("CN=127.0.0.1", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder san = new();
        san.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(san.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using X509Certificate2 publicServer = serverRequest.Create(root, now.AddMinutes(-1), now.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
        using X509Certificate2 server = publicServer.CopyWithPrivateKey(serverKey);

        DirectoryInfo privateDirectory = Directory.CreateTempSubdirectory("profile-response-fixture-");
        try
        {
            string trustDirectory = Directory.CreateDirectory(Path.Combine(privateDirectory.FullName, "roots")).FullName;
            string rootFile = Path.Combine(trustDirectory, "fixture-root.pem");
            await File.WriteAllTextAsync(rootFile, root.ExportCertificatePem());
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(server)));
            await using WebApplication fixture = builder.Build();
            ConcurrentQueue<string> observed = new();
            fixture.Use(async (context, next) =>
            {
                observed.Enqueue(context.Request.Method + " " + context.Request.Path + context.Request.QueryString);
                await next(context);
            });
            List<string> expected = [];
            for (int index = 0; index < cases.Length; index++)
            {
                (BillerAccount account, Guid other) = Accounts(index);
                AddRoute(fixture, PathFor(account), cases[index].Selected);
                expected.Add("GET " + PathFor(account));
                if (cases[index].ReadsOther)
                {
                    BillerAccount otherAccount = new(other, account.UserId);
                    AddRoute(fixture, PathFor(otherAccount), cases[index].Other);
                    expected.Add("GET " + PathFor(otherAccount));
                }
            }
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(90));
            await fixture.StartAsync(deadline.Token);
            try
            {
                await RunIsolatedChildAsync(fixture.Urls.Single(), rootFile, privateDirectory.FullName, deadline.Token);
                Assert.IsTrue(File.Exists(Path.Combine(privateDirectory.FullName, ClaimedName))
                    && !File.Exists(Path.Combine(privateDirectory.FullName, HandoffName)),
                    "The dedicated child must consume exactly one parent-owned handoff.");
                CollectionAssert.AreEqual(expected.ToArray(), observed.ToArray(),
                    "Only the expected exact GETs, including the other-app checks, may reach the synthetic service.");
            }
            finally
            {
                using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
                await fixture.StopAsync(stop.Token);
            }
        }
        finally
        {
            privateDirectory.Delete(recursive: true);
        }
    }

    private static (BillerAccount, Guid) Accounts(int index)
    {
        Guid Key(int offset) => new(3 * index + offset, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
        return (new BillerAccount(Key(1), Key(3)), Key(2));
    }
    private static string PathFor(BillerAccount account) => $"/profile/{account.ApplicationId:D}/{account.UserId:D}";

    private static void AddRoute(WebApplication fixture, string path, Reply reply)
    {
        // Missing route exercises the real hosted fixture's ordinary 404; no
        // response marker, body or freshness metadata is needed for absence.
        if (reply.UnmatchedRoute) return;
        fixture.MapGet(path, async context =>
        {
            context.Response.StatusCode = reply.Status;
            if (reply.LegacyMarker != null)
                context.Response.Headers["Niobium-Profile"] = reply.LegacyMarker;
            context.Response.Headers.Age = "5";
            context.Response.ContentType = "text/html";
            await context.Response.WriteAsync("<p>Fictional fixture response</p>");
        });
    }

    [TestMethod]
    public async Task Fixture_child_requires_a_fresh_matching_single_use_handoff_before_any_http()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("The private Linux fixture handoff is exercised on the native Ubuntu verifier.");
        DirectoryInfo privateDirectory = Directory.CreateTempSubdirectory("profile-response-fixture-");
        try
        {
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string handoff = Path.Combine(privateDirectory.FullName, HandoffName);
            const string origin = "https://127.0.0.1:1";
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ClaimChildHandoffAsync(privateDirectory.FullName, new StringReader(nonce), CancellationToken.None));
            await File.WriteAllLinesAsync(handoff, [nonce, origin]);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ClaimChildHandoffAsync(privateDirectory.FullName, new StringReader(""), CancellationToken.None));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ClaimChildHandoffAsync(privateDirectory.FullName, new StringReader(new string('0', 64)), CancellationToken.None));
            Assert.IsTrue(File.Exists(handoff));
            Assert.AreEqual(origin, await ClaimChildHandoffAsync(privateDirectory.FullName, new StringReader(nonce), CancellationToken.None));
            Assert.IsFalse(File.Exists(handoff));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ClaimChildHandoffAsync(privateDirectory.FullName, new StringReader(nonce), CancellationToken.None));
        }
        finally
        {
            privateDirectory.Delete(recursive: true);
        }
    }

    private static async Task<string> ClaimChildHandoffAsync(string privateDirectory, TextReader parentInput, CancellationToken cancellationToken)
    {
        // The origin is not selectable through ambient environment. A fresh
        // parent-owned private directory and matching nonce on the dedicated
        // redirected input must agree before the child can open any HTTP client.
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(privateDirectory)
            || !Path.GetFileName(privateDirectory).StartsWith("profile-response-fixture-", StringComparison.Ordinal)
            || !Directory.Exists(privateDirectory) || new DirectoryInfo(privateDirectory).LinkTarget != null
            || File.GetUnixFileMode(privateDirectory) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new InvalidOperationException("The private fixture directory is unavailable.");
        string handoff = Path.Combine(privateDirectory, HandoffName);
        string claimed = Path.Combine(privateDirectory, ClaimedName);
        FileInfo file = new(handoff);
        if (!file.Exists || file.LinkTarget != null || file.Length > 512 || File.Exists(claimed))
            throw new InvalidOperationException("A fresh private fixture handoff is required.");
        string[] values = await File.ReadAllLinesAsync(handoff, cancellationToken);
        string? supplied = await parentInput.ReadLineAsync(cancellationToken);
        if (values.Length != 2 || supplied?.Length != 64 || !supplied.All(Uri.IsHexDigit)
            || !string.Equals(values[0], supplied, StringComparison.Ordinal))
            throw new InvalidOperationException("The dedicated fixture handoff did not match.");
        // A second claimant cannot replace an already-consumed handoff.
        File.Move(handoff, claimed, overwrite: false);
        return values[1];
    }

    private static async Task RunIsolatedChildAsync(string origin, string rootFile, string privateDirectory, CancellationToken cancellationToken)
    {
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await File.WriteAllLinesAsync(Path.Combine(privateDirectory, HandoffName), [nonce, origin], cancellationToken);
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? (Environment.GetEnvironmentVariable("DOTNET_ROOT") is string sdk
            ? Path.Combine(sdk, "dotnet") : Environment.ProcessPath is string process && Path.GetFileName(process) == "dotnet" ? process : "dotnet");
        ProcessStartInfo start = new(dotnet)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(AuthoritativeProfileConsumerTests).Assembly.Location);
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add($"FullyQualifiedName={typeof(AuthoritativeProfileConsumerTests).FullName}.{nameof(Signed_authoritative_Profile_responses_reach_existing_read_only_registration_with_no_writes)}");
        start.ArgumentList.Add("--results-directory");
        start.ArgumentList.Add(privateDirectory);
        start.Environment.Clear();
        start.Environment["PATH"] = Path.GetDirectoryName(dotnet) is string directory && directory.Length > 0
            ? directory + ":/usr/bin:/bin" : Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        start.Environment["HOME"] = privateDirectory;
        start.Environment["DOTNET_CLI_HOME"] = privateDirectory;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["SSL_CERT_FILE"] = rootFile;
        start.Environment["SSL_CERT_DIR"] = Path.GetDirectoryName(rootFile)!;
        start.Environment[ChildMode] = "1";
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated fixture child.");
        try
        {
            Task<string> stdout = child.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderr = child.StandardError.ReadToEndAsync(cancellationToken);
            await child.StandardInput.WriteLineAsync(nonce.AsMemory(), cancellationToken);
            await child.StandardInput.FlushAsync(cancellationToken);
            child.StandardInput.Close();
            await child.WaitForExitAsync(cancellationToken);
            string output = await stdout;
            string errors = await stderr;
            Assert.AreEqual(0, child.ExitCode, "The credential-free HTTPS fixture child did not pass. " + output + errors);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                await child.WaitForExitAsync(cleanup.Token);
            }
        }
    }

    private static async Task ExerciseConsumerAsync(string origin)
    {
        Assert.IsTrue(Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) && uri.Scheme == "https"
            && uri.Host == "127.0.0.1" && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0
            && uri.Query.Length == 0 && uri.Fragment.Length == 0, "Only an isolated HTTPS loopback origin is allowed.");
        ServiceCollection services = new();
        // Public production composition; no private handler seam, no TLS bypass.
        services.AddProfile(options =>
        {
            options.ProfileServiceHost = origin;
            options.ProfileServiceEndpoint = "/profile";
            options.AuthoritativeTimeout = TimeSpan.FromSeconds(5);
        }, testMode: true);
        using ServiceProvider provider = services.BuildServiceProvider();
        FixtureProfile profile = new(provider.GetRequiredService<IHttpClientFactory>(), provider.GetRequiredService<IOptions<ProfileOptions>>(),
            provider.GetRequiredService<AuthoritativeProfileTransport>());
        BillingProfiles billing = new(profile);
        for (int index = 0; index < cases.Length; index++)
        {
            (BillerAccount account, Guid other) = Accounts(index);
            Mock<IRepository<BillerHome>> homes = new(MockBehavior.Strict);
            homes.Setup(r => r.RetrieveAsync(BillerHome.For(account).UserPrefix, BillerHome.BuildRowKey(account.UserId), null,
                It.IsAny<CancellationToken>())).ReturnsAsync((BillerHome?)null);
            BillerRegistrationDomain domain = new(billing, homes.Object, [account.ApplicationId, other]);
            Assert.AreEqual(cases[index].Expected, await domain.CheckAsync(account, CancellationToken.None), $"Fictional response case {index}.");
            homes.Verify(r => r.RetrieveAsync(BillerHome.For(account).UserPrefix, BillerHome.BuildRowKey(account.UserId), null,
                It.IsAny<CancellationToken>()), cases[index].ReadsOther ? Times.Once : Times.Never);
            homes.VerifyNoOtherCalls();
        }
    }

    private sealed class FixtureProfile(IHttpClientFactory factory, IOptions<ProfileOptions> options, AuthoritativeProfileTransport transport)
        : GenericProfileService<Biller>(factory, options, NullLogger<GenericProfileService<Biller>>.Instance, transport)
    {
        // The fixture serves invented responses only. No token source or
        // credential is configured; the production authoritative transport
        // still owns and validates its HTTPS client.
        protected override Task<HttpClient?> ConfigureHttpClientAsync(HttpClient client, CancellationToken cancellationToken)
            => Task.FromResult<HttpClient?>(client);
    }
}
