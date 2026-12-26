using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Azure.Data.Tables;
using Microsoft.IdentityModel.JsonWebTokens;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Identity;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static Guid TestSubject(string assertion)
    {
        JsonWebToken token = new(assertion);
        Assert.IsTrue(token.TryGetPayloadValue(ClaimTypes.Sid, out string? subject)
            && Guid.TryParse(subject, out _) && subject != Guid.Empty.ToString());
        return Guid.Parse(subject!);
    }

    [TestMethod]
    public async Task Test_identity_exchange_reads_only_the_authenticated_billers_invoice()
        => await VerifyBillerAccessAsync(await FirstUser.Value, await SecondUser.Value);

    [TestMethod]
    public async Task Test_second_identity_has_only_its_own_authority()
    {
        await VerifyBillerAccessAsync(await SecondUser.Value, await FirstUser.Value);
        if (OtherApplication is Guid second)
            await VerifyBillerAccessAsync(await RegistrationFixture.CreateAsync(second), await FirstUser.Value);
    }

    [TestMethod]
    public async Task Test_exchange_denies_an_unregistered_resource()
    {
        var account = await FirstUser.Value;
        string assertion = await account.AssertionAsync();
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
        Guid otherApp = app == FirstApplication ? OtherApplication ?? Guid.NewGuid() : FirstApplication;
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
        string token = await ExchangeRegisteredAsync(account);
        // The actual exchanged token must still acquire precisely the configured
        // personalized resource signatures under the shared descriptors and controls.
        foreach (var (table, permissions) in new[]
        {
            (nameof(Invoice), DatabasePermissions.Query),
            (nameof(Billable), DatabasePermissions.Query | DatabasePermissions.Add | DatabasePermissions.Delete),
            (nameof(Billee), DatabasePermissions.Query | DatabasePermissions.Add | DatabasePermissions.Update | DatabasePermissions.Delete),
        })
        {
            using HttpResponseMessage grant = await ItemResourceToken(owner.ToString("D"), token, table);
            Assert.AreEqual(HttpStatusCode.OK, grant.StatusCode);
            StorageSignature signature = await ReadStorageSignature(grant);
            Assert.IsFalse(String.IsNullOrWhiteSpace(signature.Signature));
            Assert.AreEqual(table, signature.Control.Resource);
            Assert.AreEqual((int)permissions, signature.Control.Permission);
            Assert.AreEqual(owner.ToString("D"), signature.Control.StartPartitionKey);
            Assert.AreEqual(owner.ToString("D"), signature.Control.EndPartitionKey);
            using HttpResponseMessage foreignGrant = await ItemResourceToken(stranger.ToString("D"), token, table);
            Assert.AreEqual(HttpStatusCode.Forbidden, foreignGrant.StatusCode);
        }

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
        await VerifyFirstIssueAsync(owner, app, token, business, invoice);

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

    private static async Task<string> ExchangeRegisteredAsync(RegistrationFixture account)
    {
        string resource = Required("TEST_IDENTITY_EXCHANGE_RESOURCE");
        Guid owner = account.User;
        Guid app = account.Application;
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
        // Candidate tests require the shared wire format. The separately pinned main
        // verifier also accepts the verified old format during the migration only.
        Assert.AreEqual("Niobium.Invoicing.Client.Test", issued.Audiences.Single());
        Assert.AreEqual(owner, Guid.Parse(issued.GetPayloadValue<string>(ClaimTypes.Sid)));
        Assert.AreEqual(app, Guid.Parse(issued.GetPayloadValue<string>(ClaimTypes.GroupSid)));
        Assert.AreEqual(resource, issued.GetPayloadValue<string>(Niobium.Identity.Constants.ApplicationExchangeResourceClaim));
        Assert.IsFalse(issued.TryGetPayloadValue("NB-InvoicingExchangeResource", out string? _));
        Assert.IsFalse(issued.TryGetPayloadValue("NB-IdentitySubject", out string? _));
        Assert.IsFalse(issued.TryGetPayloadValue("NB-IdentityApplication", out string? _));
        // These are the actual production composition's default personalized Table grants,
        // not aliases or an Invoicing-owned grants loop. The item grant remains ownership based.
        string resourcePrefix = $"{Niobium.Constants.CustomClaimPrefix}{(int)ResourceType.AzureStorageTable}://{tables.Uri.Host}/";
        Assert.AreEqual("QUERY", issued.GetPayloadValue<string>($"{resourcePrefix}{nameof(Invoice)}/{owner:D}"));
        Assert.AreEqual("QUERY,ADD,DELETE", issued.GetPayloadValue<string>($"{resourcePrefix}{nameof(Billable)}/{owner:D}"));
        Assert.AreEqual("QUERY,ADD,UPDATE,DELETE", issued.GetPayloadValue<string>($"{resourcePrefix}{nameof(Billee)}/{owner:D}"));
        Assert.IsFalse(issued.Claims.Any(claim => claim.Type.StartsWith(resourcePrefix + nameof(InvoiceItem) + "/", StringComparison.Ordinal)));
        return token;
    }

    private static async Task VerifyFirstIssueAsync(Guid owner, Guid app, string token, string business, long? historicalFixture = null)
    {
        long id = Invoice.ParseID(DateTimeOffset.UtcNow.AddMilliseconds(invoices.Count));
        string seller = Invoice.BuildPartitionKey(owner);
        string key = Invoice.BuildRowKey(id);
        string marker = "Synthetic registration " + Guid.NewGuid().ToString("N");
        await RequireUnsharedFixtureParent(owner, id, observedVersion: null);
        await AssertEmptyItemPartition(nameof(InvoiceItem), InvoiceItem.BuildPartitionKey(id));
        await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(owner, id));
        await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table), seller, key);

        Billee target = BuildFixtureBillee(owner, String.Empty);
        target.Name = marker;
        var billees = services.GetRequiredService<IRepository<Billee>>();
        await billees.CreateAsync([target], replaceIfExist: false);
        Billee? created = await billees.RetrieveAsync(Billee.BuildPartitionKey(owner), Billee.BuildRowKey(target.ID));
        Assert.IsNotNull(created);
        Assert.IsTrue(created.Biller == owner && created.ID == target.ID && created.Name == marker
            && !String.IsNullOrWhiteSpace(created.ETag) && created.ETag != "*");
        HttpStatusCode? outcome = null;
        bool historicalUnresolved = false;
        try
        {
            IssueInvoiceRequest request = Request(id);
            request.BillerID = owner;
            request.Tenant = app;
            request.BilleeID = target.ID;
            request.Terms = marker;
            request.NotifyBillee = false;
            using HttpResponseMessage issued = await Post(request, token);
            outcome = issued.StatusCode;
            Assert.AreEqual(HttpStatusCode.OK, outcome);
            var persisted = await Read(id, owner);
            Assert.AreEqual(target.ID, persisted.GetGuid(nameof(Invoice.Billee)));
            Assert.AreEqual(app, persisted.GetGuid(nameof(Invoice.Tenant)));
            Assert.AreEqual(business, persisted.GetString(nameof(Invoice.BillerName)));

            // Reuse this existing synthetic first issue and actual normal
            // registered application bearer. No additional invoice or send.
            Assert.IsTrue(InvoiceCheckpoint.HasBillerScopedItems(persisted),
                "The configured TEST first issuance must exercise the scoped item layout.");
            using HttpRequestMessage ownedDetail = new(HttpMethod.Post, "/invoices/get")
            {
                Content = JsonContent.Create(new { invoiceId = id })
            };
            ownedDetail.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage detailResponse = await http.SendAsync(ownedDetail);
            Assert.AreEqual(HttpStatusCode.OK, detailResponse.StatusCode);
            JsonElement applicationDetail = await detailResponse.Content.ReadFromJsonAsync<JsonElement>();
            JsonElement detail = applicationDetail.GetProperty("details");
            Assert.AreEqual(id, detail.GetProperty("summary").GetProperty("invoiceId").GetInt64());
            Assert.AreEqual(target.ID, detail.GetProperty("summary").GetProperty("billeeId").GetGuid());
            Assert.AreEqual("Verified", detail.GetProperty("lineStatus").GetString());
            JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
            Assert.AreEqual(request.InvoiceItems[0].Subject, line.GetProperty("subject").GetString());
            Assert.AreEqual(request.InvoiceItems[0].Quantity, line.GetProperty("quantity").GetInt32());
            Assert.AreEqual(request.InvoiceItems[0].UnitPriceCents, line.GetProperty("unitPriceCents").GetInt64());
            Assert.AreEqual(persisted.ETag, (await Read(id, owner)).ETag,
                "The normal owned query must not mutate the existing synthetic invoice.");
            await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table), seller, key);

            // The earlier status probe is an existing, unprepared legacy-layout
            // fixture with the same real application owner. Do not change the
            // configured ordinary new-invoice placement or use another tier.
            if (historicalFixture is long existingLegacy)
                await VerifyHistoricalOwnedReadAsync(existingLegacy);
        }
        finally
        {
            // An interrupted POST can commit before the response is lost. Keep the
            // billee when ownership or completion cannot be established.
            var row = await tables.GetTableClient(nameof(Invoice)).GetEntityIfExistsAsync<TableEntity>(seller, key);
            bool removeBillee = !row.HasValue && outcome is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            if (row.HasValue && row.Value is TableEntity observed)
            {
                Assert.IsTrue(observed.GetGuid(nameof(Invoice.Billee)) == target.ID
                    && observed.GetGuid(nameof(Invoice.Tenant)) == app && observed.GetString(nameof(Invoice.Terms)) == marker,
                    "Cleanup requires this registration's exact synthetic invoice.");
                if (InvoiceCheckpoint.ReadActive(observed) != PreparationCheckpoint.Preparing)
                {
                    bool scoped = InvoiceCheckpoint.HasBillerScopedItems(observed);
                    if (scoped)
                        Assert.IsTrue(scopedItemFixtures.Add((owner, id)));
                    await DeleteOwnedInvoice(owner, id);
                    if (scoped)
                        Assert.IsTrue(scopedItemFixtures.Remove((owner, id)));
                    removeBillee = true;
                }
            }
            if (removeBillee && !historicalUnresolved)
                await billees.DeleteAsync([created], preconditionCheck: true, successIfNotExist: false);
            else
                Assert.Fail($"Retained uncertain TEST issuance or historical fixture {id}/{historicalFixture} and its synthetic billee for reconciliation.");
        }

        async Task VerifyHistoricalOwnedReadAsync(long historicalId)
        {
            Assert.AreNotEqual(id, historicalId);
            TableEntity seeded = await Read(historicalId, owner);
            Assert.IsTrue(ValidETag(seeded) && seeded.GetGuid(nameof(Invoice.Tenant)) == app
                && seeded.GetGuid(nameof(Invoice.Billee)) == target.ID
                && !InvoiceCheckpoint.HasBillerScopedItems(seeded));
            await RequireUnsharedFixtureParent(owner, historicalId, seeded.ETag);
            await AssertEmptyItemPartition(nameof(InvoiceItem), InvoiceItem.BuildPartitionKey(historicalId));
            await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(owner, historicalId));
            await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
                seller, Invoice.BuildRowKey(historicalId));

            // The existing class cleanup may remove unprepared seeds. Once
            // this exact historical fixture enters the normal issue endpoint,
            // retain it and its Billee on any uncertain response or proof.
            Assert.IsTrue(invoices.Remove((owner, historicalId)));
            historicalUnresolved = true;
            IssueInvoiceRequest historical = Request(historicalId);
            historical.BillerID = owner;
            historical.Tenant = app;
            historical.BilleeID = target.ID;
            historical.Terms = marker + " historical";
            historical.NotifyBillee = false;
            foreach (InvoiceItem expectedLine in historical.InvoiceItems)
                expectedLine.LineTotalCents = expectedLine.FigureLineTotalCents();
            using HttpResponseMessage prepared = await Post(historical, token);
            Assert.AreEqual(HttpStatusCode.OK, prepared.StatusCode);
            TableEntity committed = await Read(historicalId, owner);
            Assert.IsTrue(ValidETag(committed) && !InvoiceCheckpoint.HasBillerScopedItems(committed)
                && committed.GetGuid(nameof(Invoice.Tenant)) == app
                && committed.GetGuid(nameof(Invoice.Billee)) == target.ID
                && committed.GetString(nameof(Invoice.Terms)) == historical.Terms);
            var history = await ReadHistory(historicalId, owner);
            Assert.AreEqual(InvoiceLineEvidence.Verified, history[0].Snapshot.LineEvidence);
            Assert.IsTrue(InvoiceRevision.MatchesLines(history[0].Snapshot.Lines, historical.InvoiceItems));

            using HttpRequestMessage lookup = new(HttpMethod.Post, "/invoices/get")
            {
                Content = JsonContent.Create(new { invoiceId = historicalId })
            };
            lookup.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage response = await http.SendAsync(lookup);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            JsonElement result = await response.Content.ReadFromJsonAsync<JsonElement>();
            JsonElement detail = result.GetProperty("details");
            JsonElement summary = detail.GetProperty("summary");
            Assert.AreEqual(historicalId, summary.GetProperty("invoiceId").GetInt64());
            Assert.AreEqual(target.ID, summary.GetProperty("billeeId").GetGuid());
            Assert.AreEqual("Verified", detail.GetProperty("lineStatus").GetString());
            JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
            Assert.AreEqual(historical.InvoiceItems[0].Subject, line.GetProperty("subject").GetString());
            Assert.AreEqual(historical.InvoiceItems[0].Quantity, line.GetProperty("quantity").GetInt32());
            Assert.AreEqual(historical.InvoiceItems[0].UnitPriceCents, line.GetProperty("unitPriceCents").GetInt64());
            Assert.IsFalse(detail.TryGetProperty("htmlView", out _));
            Assert.IsFalse(detail.TryGetProperty("partitionKey", out _));
            Assert.AreEqual(committed.ETag, (await Read(historicalId, owner)).ETag);
            var unchanged = await ReadHistory(historicalId, owner);
            CollectionAssert.AreEqual(history.Select(entry => (entry.Revision.ID, entry.Revision.ETag)).ToArray(),
                unchanged.Select(entry => (entry.Revision.ID, entry.Revision.ETag)).ToArray());
            Assert.IsTrue(InvoiceRevision.MatchesLines(unchanged[0].Snapshot.Lines, historical.InvoiceItems));
            await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
                seller, Invoice.BuildRowKey(historicalId));
            await DeleteOwnedInvoice(owner, historicalId);
            historicalUnresolved = false;
        }
    }

    private static async Task<HttpResponseMessage> Exchange(string assertion, string resource, Guid? app = null, string? scope = null)
    {
        Dictionary<string, string> parameters = new(TokenExchangeProtocol.CreateParameters(
            Required("TEST_IDENTITY_EXCHANGE_CLIENT_ID"), assertion, resource));
        if (scope != null)
            parameters.Add("scope", scope);
        using HttpRequestMessage request = new(HttpMethod.Post, "/token") { Content = new FormUrlEncodedContent(parameters) };
        request.Headers.Add("X-Invoicing-Application", (app ?? FirstApplication).ToString("D"));
        return await http.SendAsync(request);
    }
}
