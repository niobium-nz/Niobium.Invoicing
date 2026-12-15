using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Identity;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    // Only the next reviewed workflow sets this input. Keep the existing assertions for the
    // current deployment until that same workflow is installed.
    private static bool PublicRegistration => Environment.GetEnvironmentVariable("TEST_IDENTITY_APPLICATION_ID") != null;
    private static string FirstAssertion => Required("TEST_IDENTITY_MAPPED_ASSERTION");

    private static Guid TestSubject(string assertion)
    {
        JsonWebToken token = new(assertion);
        Assert.IsTrue(token.TryGetPayloadValue(ClaimTypes.Sid, out string? subject)
            && Guid.TryParse(subject, out _) && subject != Guid.Empty.ToString());
        return Guid.Parse(subject!);
    }

    // This suite's ClassInitialize already pins the exact TEST host, commit and environment.
    // Use short-lived synthetic TEST assertions from the runner. Never log a form or token.
    [TestMethod]
    public async Task Test_identity_exchange_reads_only_the_authenticated_billers_invoice()
    {
        string resource = Required("TEST_IDENTITY_EXCHANGE_RESOURCE");
        if (PublicRegistration)
        {
            await VerifyBillerAccessAsync(await FirstUser.Value, await SecondUser.Value);
            return;
        }
        string assertion = FirstAssertion;
        using HttpResponseMessage mapped = await Exchange(assertion, resource);
        Assert.AreEqual(HttpStatusCode.OK, mapped.StatusCode);
        Assert.IsTrue(mapped.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await mapped.Content.ReadAsStreamAsync());
        Assert.AreEqual("Bearer", payload.RootElement.GetProperty("token_type").GetString());
        Assert.AreEqual(TokenExchangeProtocol.AccessTokenType, payload.RootElement.GetProperty("issued_token_type").GetString());
        string token = payload.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("The mapped TEST exchange returned no access token.");
        Assert.AreEqual(resource, new JsonWebToken(token).GetPayloadValue<string>("NB-InvoicingExchangeResource"));

        using HttpResponseMessage owned = await LifecycleRequest(referenceInvoice, "status", null, token, referenceBiller);
        Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
        using HttpResponseMessage unrelated = await LifecycleRequest(referenceInvoice, "status", null, token, Guid.NewGuid());
        Assert.AreEqual(HttpStatusCode.Forbidden, unrelated.StatusCode);
        using HttpResponseMessage mcp = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", token);
        Assert.AreEqual(HttpStatusCode.Forbidden, mcp.StatusCode);
    }

    [TestMethod]
    public async Task Test_second_identity_has_only_its_own_authority()
    {
        if (PublicRegistration)
        {
            await VerifyBillerAccessAsync(await SecondUser.Value, await FirstUser.Value);
            await VerifyBillerAccessAsync(await OtherUser.Value, await FirstUser.Value);
            return;
        }
        using HttpResponseMessage denied = await Exchange(Required("TEST_IDENTITY_UNMAPPED_ASSERTION"),
            Required("TEST_IDENTITY_EXCHANGE_RESOURCE"));
        await AssertDeniedExchange(denied, "invalid_grant");
    }

    [TestMethod]
    public async Task Test_exchange_denies_an_unregistered_resource()
    {
        string assertion = PublicRegistration ? await (await FirstUser.Value).AssertionAsync() : FirstAssertion;
        using HttpResponseMessage denied = await Exchange(assertion, "https://unregistered-resource.example.invalid/invoicing");
        await AssertDeniedExchange(denied, "invalid_target");
    }

    private static async Task AssertDeniedExchange(HttpResponseMessage denied, string expectedError)
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.IsTrue(denied.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await denied.Content.ReadAsStreamAsync());
        Assert.AreEqual(expectedError, payload.RootElement.GetProperty("error").GetString());
        Assert.IsFalse(payload.RootElement.TryGetProperty("access_token", out _));
    }

    private static async Task VerifyBillerAccessAsync(RegistrationFixture account, RegistrationFixture other)
    {
        string assertion = await account.AssertionAsync();
        Guid app = account.Application;
        Guid owner = account.User;
        Guid stranger = other.User;
        Assert.AreNotEqual(owner, stranger);
        string resource = Required("TEST_IDENTITY_EXCHANGE_RESOURCE");
        Guid otherApp = app == FirstApplication ? OtherApplication : FirstApplication;
        using HttpResponseMessage swapped = await Exchange(assertion, resource, otherApp);
        await AssertDeniedExchange(swapped, "invalid_grant");
        using HttpResponseMessage wrongRegistration = await RegisterAsync("Not authorized", otherApp);
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongRegistration.StatusCode);
        using HttpResponseMessage wrongGroup = await Exchange(assertion, resource, Guid.NewGuid());
        await AssertDeniedExchange(wrongGroup, "invalid_grant");
        using HttpResponseMessage invalid = await Exchange("invalid-test-assertion", resource);
        await AssertDeniedExchange(invalid, "invalid_grant");
        using HttpResponseMessage excessive = await Exchange(assertion, resource, app, scope: InvoiceMcpDraftRole);
        await AssertDeniedExchange(excessive, "invalid_scope");

        using HttpResponseMessage initial = await Exchange(assertion, resource, app);
        await AssertDeniedExchange(initial, "registration_required");
        const string business = "Synthetic TEST biller";
        using HttpResponseMessage saved = await RegisterAsync(business, app);
        Assert.AreEqual(HttpStatusCode.Created, saved.StatusCode, "Every deployment must demonstrate a first Profile write.");
        using HttpResponseMessage retry = await RegisterAsync(business, app);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        using HttpResponseMessage conflict = await RegisterAsync("Conflicting TEST biller", app);
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        string returning = await account.AssertionAsync();
        using HttpResponseMessage exchange = await Exchange(returning, resource, app);
        Assert.AreEqual(HttpStatusCode.OK, exchange.StatusCode);
        Assert.IsTrue(exchange.Headers.CacheControl?.NoStore == true);
        using JsonDocument payload = JsonDocument.Parse(await exchange.Content.ReadAsStreamAsync());
        Assert.AreEqual("Bearer", payload.RootElement.GetProperty("token_type").GetString());
        Assert.AreEqual(TokenExchangeProtocol.AccessTokenType, payload.RootElement.GetProperty("issued_token_type").GetString());
        string token = payload.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("No application token was issued.");
        JsonWebToken issued = new(token);
        Assert.AreEqual(resource, issued.GetPayloadValue<string>("NB-InvoicingExchangeResource"));
        Assert.IsTrue(Guid.Parse(issued.GetPayloadValue<string>("NB-IdentitySubject")) == owner);
        Assert.IsTrue(Guid.Parse(issued.GetPayloadValue<string>("NB-IdentityApplication")) == app);

        long invoice = await SeedInvoice(owner, app, String.Empty);
        using HttpResponseMessage owned = await LifecycleRequest(invoice, "status", null, token, owner);
        Assert.AreEqual(HttpStatusCode.OK, owned.StatusCode);
        using HttpResponseMessage mcp = await McpRequest("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", token);
        Assert.AreEqual(HttpStatusCode.Forbidden, mcp.StatusCode);
        long unrelated = await SeedInvoice(stranger, other.Application, String.Empty);
        var before = (await Read(unrelated, stranger)).ETag;
        using HttpResponseMessage read = await LifecycleRequest(unrelated, "status", null, token, stranger);
        Assert.AreEqual(HttpStatusCode.Forbidden, read.StatusCode);
        using HttpResponseMessage edit = await LifecycleRequest(unrelated, "cancel",
            new CancelInvoiceRequest { Operation = Guid.NewGuid(), Reason = "Synthetic TEST denial" }, token, stranger);
        Assert.AreEqual(HttpStatusCode.Forbidden, edit.StatusCode);
        IssueInvoiceRequest request = Request(unrelated);
        request.BillerID = stranger;
        request.Tenant = other.Application;
        using HttpResponseMessage denied = await Post(request, token);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual(before, (await Read(unrelated, stranger)).ETag);

        // Issue a new invoice with no previous snapshot, so the service has to load
        // the newly saved Profile in this app. A seeded invoice could hide a failed lookup.
        await VerifyFirstIssueAsync(owner, app, token, business);

        async Task<HttpResponseMessage> RegisterAsync(string name, Guid selected)
        {
            using HttpRequestMessage registration = new(HttpMethod.Post, "/biller/registration");
            registration.Headers.Authorization = new AuthenticationHeaderValue("Bearer", assertion);
            registration.Headers.Add("X-Invoicing-Application", selected.ToString("D"));
            registration.Content = JsonContent.Create(new
            {
                businessName = name, country = "NZ", currency = "NZD", culture = "en-NZ", timeZone = "Pacific/Auckland"
            });
            return await http.SendAsync(registration);
        }
    }

    private static async Task VerifyFirstIssueAsync(Guid owner, Guid app, string token, string business)
    {
        Billee target = Customer(owner, String.Empty);
        var customers = services.GetRequiredService<IRepository<Billee>>();
        await customers.CreateAsync([target], replaceIfExist: false);
        Billee? created = await customers.RetrieveAsync(Billee.BuildPartitionKey(owner), Billee.BuildRowKey(target.ID));
        Assert.IsNotNull(created);
        Assert.IsTrue(created.Biller == owner && created.ID == target.ID
            && !String.IsNullOrWhiteSpace(created.ETag) && created.ETag != "*");
        try
        {
            long id = Invoice.ParseID(DateTimeOffset.UtcNow.AddMilliseconds(invoices.Count));
            await foreach (var _ in tables.GetTableClient(nameof(InvoiceItem)).QueryAsync<Azure.Data.Tables.TableEntity>(
                Azure.Data.Tables.TableClient.CreateQueryFilter($"PartitionKey eq {InvoiceItem.BuildPartitionKey(id)}"), maxPerPage: 1))
                Assert.Fail("Refusing to issue over an existing invoice item.");
            await RequireUnsharedFixtureParent(owner, id, observedVersion: null);
            IssueInvoiceRequest request = Request(id);
            request.BillerID = owner;
            request.Tenant = app;
            request.BilleeID = target.ID;
            request.NotifyBillee = false;
            using HttpResponseMessage issued = await Post(request, token);
            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
            var persisted = await Read(id, owner);
            Assert.AreEqual(target.ID, persisted.GetGuid(nameof(Invoice.Billee)));
            invoices.Add((owner, id));
            Assert.AreEqual(app, persisted.GetGuid(nameof(Invoice.Tenant)));
            Assert.AreEqual(business, persisted.GetString(nameof(Invoice.BillerName)));
        }
        finally
        {
            await customers.DeleteAsync([created], preconditionCheck: true, successIfNotExist: false);
        }
    }

    private static async Task<HttpResponseMessage> Exchange(string assertion, string resource, Guid? app = null, string? scope = null)
    {
        Dictionary<string, string> parameters = new(TokenExchangeProtocol.CreateParameters(
            Required("TEST_IDENTITY_EXCHANGE_CLIENT_ID"), assertion, resource));
        if (scope != null)
            parameters.Add("scope", scope);
        using HttpRequestMessage request = new(HttpMethod.Post, "/token") { Content = new FormUrlEncodedContent(parameters) };
        if (PublicRegistration)
            request.Headers.Add("X-Invoicing-Application", app?.ToString("D") ?? Required("TEST_IDENTITY_APPLICATION_ID"));
        return await http.SendAsync(request);
    }
}
