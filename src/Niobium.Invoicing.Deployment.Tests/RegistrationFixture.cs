using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.WebUtilities;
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

    /// <summary>Only the test runner reads an exact synthetic Login row. The running service has no Table credential.</summary>
    private sealed class RegistrationFixture
    {
        private const string TableHost = "https://niobiumidentitystdtest.table.core.windows.net";
        private static string Prefix => Required("TEST_OAUTH_VERIFICATION") switch
        {
            "discovery" => "ivc+",
            "interactive" => "ivt+",
            _ => throw new InvalidOperationException("Unknown TEST runner."),
        };
        private readonly string email = Prefix + Guid.NewGuid().ToString("N") + "@test.invalid";
        private Guid previous;
        internal Guid Application { get; }
        internal Guid User { get; private set; }
        private string Partition => $"60|{Application:D}";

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

        private TableClient Reader()
        {
            // Scope each SAS to this suite's synthetic email range, one app and read-only HTTPS.
            // No CLI login, storage key or subscription-wide reader role is accepted.
            const string failure = "TEST Identity Login reader must be a scoped, read-only Table service SAS for each app.";
            try
            {
                using JsonDocument document = JsonDocument.Parse(Required("TEST_IDENTITY_LOGIN_READ_SAS"),
                    new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
                string raw = document.RootElement.GetProperty(Application.ToString("D")).GetString()!;
                var fields = QueryHelpers.ParseQuery(raw);
                if (fields.Values.Any(v => v.Count != 1) || fields["sp"] != "r" || fields["spr"] != "https"
                    || !String.Equals(fields["tn"], "Login", StringComparison.OrdinalIgnoreCase)
                    || fields["spk"] != Partition || fields["epk"] != Partition
                    || fields["srk"] != Prefix || fields["erk"] != Prefix + "~"
                    || fields.ContainsKey("si") || fields.ContainsKey("ss") || fields.ContainsKey("srt")
                    || !DateTimeOffset.TryParse(fields["se"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry)
                    || expiry <= DateTimeOffset.UtcNow || String.IsNullOrWhiteSpace(fields["sig"]))
                    throw new InvalidOperationException(failure);
                return new TableClient(new Uri(TableHost + "/Login"), new AzureSasCredential(raw.TrimStart('?')),
                    new TableClientOptions { Diagnostics = { IsLoggingEnabled = false, IsDistributedTracingEnabled = false } });
            }
            catch (Exception)
            {
                throw new InvalidOperationException(failure);
            }
        }

        private async Task<TableEntity?> ReadOwnRowAsync()
        {
            try
            {
                NullableResponse<TableEntity> row = await Reader().GetEntityIfExistsAsync<TableEntity>(Partition, email,
                    select: ["Challenge", "TestEmailCode", "SentAt", "User", "RegistrationPending"]);
                return row.HasValue ? row.Value : null;
            }
            catch (Exception)
            {
                throw new InvalidOperationException("Cannot read the generated TEST Login row. Verify reader scope and expiry.");
            }
        }

        internal static async Task<RegistrationFixture> CreateAsync(Guid app)
        {
            Assert.IsTrue(app != Guid.Empty && (app == FirstApplication || app == OtherApplication));
            using HttpClient client = Client();
            RegistrationFixture account = new(app);
            var existing = await account.ReadOwnRowAsync();
            Assert.IsNull(existing, "A new, dedicated TEST account is required.");
            await account.AssertionAsync();
            Directory.CreateDirectory("artifacts/deployed");
            await File.AppendAllTextAsync("artifacts/deployed/synthetic-registration-ids.jsonl",
                JsonSerializer.Serialize(new { application = app, user = account.User, created = DateTimeOffset.UtcNow }) + "\n");
            return account;
        }

        private async Task<(Guid Challenge, string Code)> ReadCodeAsync(Guid? expected)
        {
            TableEntity? row = await ReadOwnRowAsync();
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
            using HttpClient client = Client();
            using HttpResponseMessage challenge = await client.PostAsJsonAsync($"/applications/{Application:D}/email-challenges",
                new { email });
            Assert.AreEqual(HttpStatusCode.Accepted, challenge.StatusCode);
            Assert.IsTrue(challenge.Headers.CacheControl?.NoStore == true);
            using JsonDocument body = JsonDocument.Parse(await challenge.Content.ReadAsStreamAsync());
            Assert.AreEqual(1, body.RootElement.EnumerateObject().Count());
            var login = await ReadCodeAsync(body.RootElement.GetProperty("challengeId").GetGuid());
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
            Guid subject = TestSubject(assertion);
            Assert.IsTrue(User == Guid.Empty || User == subject, "Returning sign-in must preserve the generated subject.");
            User = subject;
            var verified = await ReadOwnRowAsync();
            Assert.IsTrue(verified?.GetGuid("User") == User && verified.GetBoolean("RegistrationPending") == false
                && String.IsNullOrEmpty(verified.GetString("TestEmailCode")), "The Login must have consumed this code.");
            return assertion;
        }

        internal void AddEmail(Dictionary<string, string> fields) => fields.Add("email", email);
        internal async Task AddCodeAsync(Dictionary<string, string> fields) =>
            fields.Add("code", (await ReadCodeAsync(null)).Code);
    }

    private static readonly Lazy<Task<RegistrationFixture>> FirstUser = new(() => RegistrationFixture.CreateAsync(FirstApplication));
    private static readonly Lazy<Task<RegistrationFixture>> SecondUser = new(() => RegistrationFixture.CreateAsync(FirstApplication));
    private static readonly Lazy<Task<RegistrationFixture>> OtherUser = new(() => RegistrationFixture.CreateAsync(OtherApplication));
}
