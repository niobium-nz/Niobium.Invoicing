using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using Niobium.Invoicing.Testing;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static Guid FirstApplication => Guid.ParseExact(Required("TEST_IDENTITY_APPLICATION_ID"), "D");

    // One registered group is sufficient. Exercise a real second group when
    // present, and always check rejection of an unknown group.
    private static Guid? OtherApplication
    {
        get
        {
            string? extra = Environment.GetEnvironmentVariable("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS");
            if (String.IsNullOrEmpty(extra))
                return null;
            Guid second = Guid.ParseExact(extra.Split(',')[0].Trim(), "D");
            Assert.IsTrue(second != FirstApplication && second != Guid.Empty);
            return second;
        }
    }

    /// <summary>Only the test runner reads an exact synthetic Login row. The running service has no Table credential.</summary>
    private sealed class RegistrationFixture
    {
        private readonly SyntheticLoginReader reader;
        private string email => reader.Email;
        private Guid previous;
        internal Guid Application { get; }
        internal Guid User { get; private set; }

        private RegistrationFixture(Guid application)
        {
            Application = application;
            reader = new(application, Required("TEST_OAUTH_VERIFICATION"));
        }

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

        internal static async Task<RegistrationFixture> StartAsync(Guid app)
        {
            await RequireRetainedTestReleaseAsync();
            Assert.IsTrue(app != Guid.Empty && (app == FirstApplication || app == OtherApplication));
            using HttpClient client = Client();
            RegistrationFixture account = new(app);
            var existing = await account.reader.ReadOwnRowAsync();
            Assert.IsNull(existing, "A new, dedicated TEST account is required.");
            return account;
        }

        internal static async Task<RegistrationFixture> CreateAsync(Guid app)
        {
            RegistrationFixture account = await StartAsync(app);
            await account.AssertionAsync();
            return account;
        }

        private async Task<(Guid Challenge, string Code)> ReadCodeAsync(Guid? expected)
        {
            TableEntity? row = await reader.ReadOwnRowAsync();
            Guid challenge = row?.GetGuid("Challenge") ?? Guid.Empty;
            string? value = row?.GetString("TestEmailCode");
            Assert.IsTrue(challenge != Guid.Empty && challenge != previous && (!expected.HasValue || expected == challenge)
                && row!.GetDateTimeOffset("SentAt") > DateTimeOffset.UtcNow.AddMinutes(-10)
                && row.GetGuid("User") == User && row.GetBoolean("RegistrationPending") == (User == Guid.Empty)
                && value is { Length: 8 } && value.All(Char.IsAsciiDigit), "Expected this run's fresh Identity challenge.");
            previous = challenge;
            return (challenge, value!);
        }

        internal async Task<string> AssertionAsync()
        {
            await RequireRetainedTestReleaseAsync();
            using HttpClient client = Client();
            using HttpResponseMessage challenge = await client.PostAsJsonAsync($"/applications/{Application:D}/email-challenges",
                new { email });
            Assert.AreEqual(HttpStatusCode.Accepted, challenge.StatusCode);
            Assert.IsTrue(challenge.Headers.CacheControl?.NoStore == true);
            using JsonDocument body = JsonDocument.Parse(await challenge.Content.ReadAsStreamAsync());
            Assert.AreEqual(1, body.RootElement.EnumerateObject().Count());
            var login = await ReadCodeAsync(body.RootElement.GetProperty("challengeId").GetGuid());
            await RequireRetainedTestReleaseAsync();
            using HttpRequestMessage request = new(HttpMethod.Post, "/auth");
            byte[] basic = Encoding.UTF8.GetBytes($"{Application:D}|{email}:EMAIL:{login.Challenge:N}:{login.Code}");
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
            await ConfirmRedemptionAsync();
            Assert.IsTrue(User == TestSubject(assertion), "The signed subject must match the verified Login.");
            return assertion;
        }

        internal async Task ConfirmRedemptionAsync()
        {
            var verified = await reader.ReadOwnRowAsync();
            Guid subject = verified?.GetGuid("User") ?? Guid.Empty;
            Assert.IsTrue(subject != Guid.Empty && verified!.GetBoolean("RegistrationPending") == false
                && String.IsNullOrEmpty(verified.GetString("TestEmailCode")), "The Login must have consumed this code.");
            if (User != Guid.Empty)
            {
                Assert.IsTrue(User == subject, "Returning sign-in must preserve the generated subject.");
                return;
            }

            User = subject;
            Directory.CreateDirectory("artifacts/deployed");
            await File.AppendAllTextAsync("artifacts/deployed/synthetic-registration-ids.jsonl",
                JsonSerializer.Serialize(new { application = Application, user = User, created = DateTimeOffset.UtcNow }) + "\n");
        }

        internal void AddEmail(Dictionary<string, string> fields) => fields.Add("email", email);
        internal async Task AddCodeAsync(Dictionary<string, string> fields) =>
            fields.Add("code", (await ReadCodeAsync(null)).Code);
        internal async Task AddOperationsCodeAsync(Dictionary<string, string> fields, Guid challenge) =>
            fields.Add("code", (await ReadCodeAsync(challenge)).Code);
    }

    private static readonly Lazy<Task<RegistrationFixture>> FirstUser = new(() => RegistrationFixture.CreateAsync(FirstApplication));
    private static readonly Lazy<Task<RegistrationFixture>> SecondUser = new(() => RegistrationFixture.CreateAsync(FirstApplication));
}
