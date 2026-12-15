using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static Guid FirstApplication => Guid.ParseExact(Required("TEST_IDENTITY_APPLICATION_ID"), "D");

    private static Guid OtherApplication
    {
        get
        {
            Guid second = Guid.ParseExact(Required("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS").Split(',')[0].Trim(), "D");
            Assert.IsTrue(second != FirstApplication && second != Guid.Empty);
            return second;
        }
    }

    /// <summary>Generated per verification process. No shared Identity passwords or preselected users.</summary>
    private sealed class RegistrationFixture
    {
        private readonly string name = "ci-" + Guid.NewGuid().ToString("N");
        private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        internal Guid Application { get; }
        internal Guid User { get; private set; }

        private RegistrationFixture(Guid application) => Application = application;

        private static HttpClient Client()
        {
            Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
            Assert.IsTrue(!String.IsNullOrWhiteSpace(verifiedTestCommit)
                && verifiedTestCommit == Required("TEST_EXPECTED_COMMIT"), "Check the exact TEST deployment before creating fixtures.");
            return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri("https://test.api.identity.niobium.co.nz"),
                Timeout = TimeSpan.FromSeconds(25),
            };
        }

        internal static async Task<RegistrationFixture> CreateAsync(Guid app)
        {
            Assert.IsTrue(app != Guid.Empty && (app == FirstApplication || app == OtherApplication));
            using HttpClient client = Client();
            RegistrationFixture account = new(app);
            using HttpResponseMessage created = await client.PostAsJsonAsync($"/applications/{app:D}/accounts",
                new { username = account.name, password = account.password });
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, "A new, dedicated TEST account is required.");
            Assert.IsTrue(created.Headers.CacheControl?.NoStore == true);
            await account.AssertionAsync();
            // Keep only non-secret synthetic record IDs for the Identity operator's retention review.
            Directory.CreateDirectory("artifacts/deployed");
            await File.AppendAllTextAsync("artifacts/deployed/synthetic-registration-ids.jsonl",
                JsonSerializer.Serialize(new { application = app, user = account.User, created = DateTimeOffset.UtcNow }) + "\n");
            return account;
        }

        internal async Task<string> AssertionAsync()
        {
            using HttpClient client = Client();
            using HttpRequestMessage request = new(HttpMethod.Post, "/auth");
            byte[] basic = Encoding.UTF8.GetBytes($"{Application:D}|{name}:PIN:{password}");
            try
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(basic));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(basic);
            }
            request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            using HttpResponseMessage signed = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, signed.StatusCode);
            Assert.IsTrue(signed.Headers.TryGetValues("Authorization", out var values));
            string value = values!.Single();
            Assert.IsTrue(AuthenticationHeaderValue.TryParse(value, out var bearer)
                && bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                && bearer.Parameter is { Length: > 0 and <= 8192 });
            string assertion = bearer!.Parameter!;
            JsonWebToken token = new(assertion);
            Assert.IsTrue(token.Audiences.SequenceEqual([Application.ToString("D")])
                && token.GetPayloadValue<string>(ClaimTypes.GroupSid) == Application.ToString("D"));
            Guid subject = TestSubject(assertion);
            Assert.IsTrue(User == Guid.Empty || User == subject, "Returning sign-in must preserve the generated subject.");
            User = subject;
            return assertion;
        }

        internal void AddBrowserCredentials(Dictionary<string, string> fields)
        {
            fields.Add("account", name);
            fields.Add("password", password);
        }
    }

    private static readonly Lazy<Task<RegistrationFixture>> FirstUser = new(() => RegistrationFixture.CreateAsync(FirstApplication));
    private static readonly Lazy<Task<RegistrationFixture>> SecondUser = new(() => RegistrationFixture.CreateAsync(FirstApplication));
    private static readonly Lazy<Task<RegistrationFixture>> OtherUser = new(() => RegistrationFixture.CreateAsync(OtherApplication));
}
