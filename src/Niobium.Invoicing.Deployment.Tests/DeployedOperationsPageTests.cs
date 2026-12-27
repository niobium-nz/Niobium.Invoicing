using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_operations_page_uses_actual_Test_Identity_and_temporary_synthetic_operator_role()
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        const string origin = "https://test.api.invoicing.niobium.co.nz";
        const string role = "INVOICING.OPERATIONS.READ";
        using HttpClient browser = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(origin),
            Timeout = TimeSpan.FromSeconds(40),
        };
        using HttpResponseMessage health = await browser.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using JsonDocument healthBody = JsonDocument.Parse(await health.Content.ReadAsStreamAsync());
        Assert.IsTrue(healthBody.RootElement.GetProperty("commit").GetString() == verifiedTestCommit
            && verifiedTestCommit == Required("TEST_EXPECTED_COMMIT"));

        using HttpResponseMessage page = await browser.GetAsync("/operations");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains(await page.Content.ReadAsStringAsync(), "/operations/page.js");
        Assert.IsTrue(page.Headers.CacheControl?.NoStore == true);
        Assert.IsTrue(page.Headers.TryGetValues("Content-Security-Policy", out var policy) && policy.Single().Contains("form-action 'none'"));
        using HttpResponseMessage script = await browser.GetAsync("/operations/page.js");
        Assert.AreEqual(HttpStatusCode.OK, script.StatusCode);
        Assert.AreEqual("text/javascript", script.Content.Headers.ContentType?.MediaType);
        using HttpResponseMessage config = await browser.GetAsync("/operations/config");
        Assert.AreEqual(HttpStatusCode.OK, config.StatusCode);
        using JsonDocument settings = JsonDocument.Parse(await config.Content.ReadAsStreamAsync());
        Assert.IsTrue(settings.RootElement.GetProperty("isTest").GetBoolean());
        Assert.HasCount(2, settings.RootElement.EnumerateObject().ToArray());
        if (OtherApplication.HasValue)
            Assert.AreEqual(JsonValueKind.Null, settings.RootElement.GetProperty("application").ValueKind);
        else
            Assert.AreEqual(FirstApplication, settings.RootElement.GetProperty("application").GetGuid());
        using HttpResponseMessage anonymous = await browser.GetAsync("/operations/access");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // Generate one new dedicated synthetic Identity/Biller fixture using the
        // existing TEST registration contract and exact owned Login-row reader.
        // StartAsync does not sign in: Identity accepts at most five email challenges per account/hour.
        // One initial sign-in + normal exchange + three page sign-ins exhaust that budget exactly.
        RegistrationFixture account = await RegistrationFixture.StartAsync(FirstApplication);
        string assertion = await account.AssertionAsync();
        await RequireRetainedTestReleaseAsync();
        using HttpRequestMessage register = new(HttpMethod.Post, "/biller/registration")
        {
            Content = JsonContent.Create(new
            {
                businessName = "Synthetic TEST operations registration",
                country = "NZ",
                currency = "NZD",
                culture = "en-NZ",
                timeZone = "Pacific/Auckland"
            }),
        };
        register.Headers.Authorization = new AuthenticationHeaderValue("Bearer", assertion);
        register.Headers.Add("X-Invoicing-Application", account.Application.ToString("D"));
        using HttpResponseMessage registered = await browser.SendAsync(register);
        Assert.AreEqual(HttpStatusCode.Created, registered.StatusCode);
        Guid owner = account.User;
        Assert.AreNotEqual(Guid.Empty, owner);
        string plain = await ExchangeRegisteredAsync(account);
        await VerifyOwnedApplicationQueriesAsync(account.Application, owner, plain, browser);
        using HttpResponseMessage ordinary = await Access(plain);
        Assert.AreEqual(HttpStatusCode.Forbidden, ordinary.StatusCode);
        Assert.IsNull(await PageSignIn(HttpStatusCode.Forbidden), "An ordinary biller is not an operations user.");

        // A create-only Role assignment is bounded to this newly minted synthetic subject.
        // No existing user's row is updated and the exact row is conditionally removed.
        TableClient roles = tables.GetTableClient("Role");
        // A fresh TEST environment can legitimately have no shared Role table.
        // Only provision the empty table; never seed a real grant or remove it.
        await RequireRetainedTestReleaseAsync();
        await roles.CreateIfNotExistsAsync();
        string partition = account.Application.ToString("D"), row = owner.ToString("D");
        Assert.IsFalse((await roles.GetEntityIfExistsAsync<TableEntity>(partition, row)).HasValue);
        bool attempted = false, terminalCreate = false;
        try
        {
            await RequireRetainedTestReleaseAsync();
            attempted = true;
            RememberRawCleanup(roles.Name,partition,row,"synthetic-role",false);
            await roles.AddEntityAsync(new TableEntity(partition, row) { ["Roles"] = role });
            terminalCreate = true;
            TableEntity added = (await roles.GetEntityAsync<TableEntity>(partition, row)).Value;
            Assert.IsTrue(added.GetString("Roles") == role && added.ETag != ETag.All);
            RememberRawCleanup(roles.Name,partition,row,"synthetic-role",true);
            string operatorToken = await PageSignIn(HttpStatusCode.OK)
                ?? throw new InvalidOperationException("The authorized synthetic operator must receive its shared access token.");
            using HttpResponseMessage authenticated = await Access(operatorToken);
            Assert.AreEqual(HttpStatusCode.OK, authenticated.StatusCode);
            Guid target = Guid.NewGuid(), foreign = Guid.NewGuid();
            long ownedId = await SeedInvoice(target, account.Application, String.Empty);
            long foreignId = await SeedInvoice(foreign, Guid.NewGuid(), String.Empty);
            ETag beforeOwned = (await Read(ownedId, target)).ETag;
            ETag beforeForeign = (await Read(foreignId, foreign)).ETag;
            using HttpResponseMessage diagnosis = await Inspect(ownedId, target, operatorToken);
            Assert.AreEqual(HttpStatusCode.OK, diagnosis.StatusCode);
            using JsonDocument result = JsonDocument.Parse(await diagnosis.Content.ReadAsStreamAsync());
            Assert.AreEqual("Stable", result.RootElement.GetProperty("observation").GetString());
            Assert.HasCount(6, result.RootElement.EnumerateObject().ToArray());
            Assert.IsFalse(result.RootElement.GetRawText().Contains(target.ToString("D")));
            using HttpResponseMessage inaccessible = await Inspect(foreignId, foreign, operatorToken);
            Assert.AreEqual(HttpStatusCode.OK, inaccessible.StatusCode);
            using JsonDocument hidden = JsonDocument.Parse(await inaccessible.Content.ReadAsStreamAsync());
            Assert.AreEqual("NotFoundOrOutOfScope", hidden.RootElement.GetProperty("observation").GetString());
            using HttpResponseMessage plainDenied = await Inspect(ownedId, target, plain);
            Assert.AreEqual(HttpStatusCode.Forbidden, plainDenied.StatusCode);
            Assert.AreEqual(beforeOwned, (await Read(ownedId, target)).ETag);
            Assert.AreEqual(beforeForeign, (await Read(foreignId, foreign)).ETag);
        }
        finally
        {
            if (attempted)
            {
                var observed = await roles.GetEntityIfExistsAsync<TableEntity>(partition, row);
                if (observed.HasValue)
                {
                    TableEntity owned = observed.Value!;
                    Assert.IsTrue(owned.GetString("Roles") == role && owned.ETag != ETag.All,
                        "Unrecognized synthetic role row retained rather than deleting another grant.");
                    RememberRawCleanup(roles.Name,partition,row,"synthetic-role",true);
                    await RequireRetainedTestReleaseAsync();
                    await roles.DeleteEntityAsync(partition, row, owned.ETag);
                    Assert.IsFalse((await roles.GetEntityIfExistsAsync<TableEntity>(partition, row)).HasValue);
                    ForgetRawCleanup(roles.Name,partition,row,"synthetic-role");
                }
                else
                    DischargeAbsentSyntheticAttempt(terminalCreate,()=>ForgetRawCleanup(roles.Name,partition,row,"synthetic-role"));
            }
        }
        Assert.IsNull(await PageSignIn(HttpStatusCode.Forbidden), "A fresh exchange after the synthetic role removal must deny operator access.");

        async Task<string?> PageSignIn(HttpStatusCode expected)
        {
            Dictionary<string, string> fields = new()
            {
                ["application"] = account.Application.ToString("D")
            };
            account.AddEmail(fields);
            using HttpResponseMessage challenge = await SendJson("/operations/challenge", fields);
            Assert.AreEqual(HttpStatusCode.Accepted, challenge.StatusCode);
            using JsonDocument envelope = JsonDocument.Parse(await challenge.Content.ReadAsStreamAsync());
            Guid id = envelope.RootElement.GetProperty("challengeId").GetGuid();
            fields.Add("challenge", id.ToString("D"));
            await account.AddOperationsCodeAsync(fields, id);
            using HttpResponseMessage session = await SendJson("/operations/session", fields);
            Assert.AreEqual(expected, session.StatusCode);
            await account.ConfirmRedemptionAsync();
            Assert.IsTrue(session.Headers.CacheControl?.NoStore == true);
            if (expected != HttpStatusCode.OK)
                return null;
            using JsonDocument body = JsonDocument.Parse(await session.Content.ReadAsStreamAsync());
            Assert.HasCount(1, body.RootElement.EnumerateObject().ToArray());
            return body.RootElement.GetProperty("accessToken").GetString();
        }
        async Task<HttpResponseMessage> SendJson(string path, object input, string? token = null)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(input)
            };
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await RequireRetainedTestReleaseAsync();
            return await browser.SendAsync(request);
        }
        async Task<HttpResponseMessage> Access(string bearer)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "/operations/access");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await browser.SendAsync(request);
        }
        Task<HttpResponseMessage> Inspect(long invoice, Guid biller, string token) =>
            SendJson("/operations/incident", new
            {
                reference = $"{invoice}@{biller:D}"
            }, token);
    }
}
