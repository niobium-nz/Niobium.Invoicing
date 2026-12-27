using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Azure;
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
        // A different account's cached profile must not satisfy the fresh invoice assertion.
        string business = "Synthetic TEST biller " + Guid.NewGuid().ToString("N");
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
        await VerifyFirstIssueAsync(owner, app, token, business, invoice, (stranger, unrelated));

        async Task<HttpResponseMessage> RegisterAsync(string name, Guid selected)
        {
            await RequireRetainedTestReleaseAsync();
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

    private static async Task VerifyFirstIssueAsync(Guid owner, Guid app, string token, string business, long? historicalFixture = null,
        (Guid Owner, long Id)? conflictingFixture = null)
    {
        long id = Invoice.ParseID(DateTimeOffset.UtcNow.AddMilliseconds(invoices.Count));
        string seller = Invoice.BuildPartitionKey(owner);
        string key = Invoice.BuildRowKey(id);
        string marker = "Synthetic registration " + Guid.NewGuid().ToString("N");
        await RequireUnsharedFixtureParent(owner, id, observedVersion: null);
        await RequireNoAdmissionClaim(id);
        await AssertEmptyItemPartition(nameof(InvoiceItem), InvoiceItem.BuildPartitionKey(id));
        await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(owner, id));
        await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table), seller, key);

        Billee target = BuildFixtureBillee(owner, String.Empty);
        target.Name = marker;
        var billees = services.GetRequiredService<IRepository<Billee>>();
        await AdmitSyntheticCreateAsync(RequireRetainedTestReleaseAsync,
            () => RememberSyntheticCleanup(owner,null,target.ID,null,"registration-billee",false),
            () => billees.CreateAsync([target], replaceIfExist: false),
            () => RememberSyntheticCleanup(owner,null,target.ID,null,"registration-billee",true));
        Billee? created = await billees.RetrieveAsync(Billee.BuildPartitionKey(owner), Billee.BuildRowKey(target.ID));
        Assert.IsNotNull(created);
        Assert.IsTrue(created.Biller == owner && created.ID == target.ID && created.Name == marker
            && !String.IsNullOrWhiteSpace(created.ETag) && created.ETag != "*");
        HttpStatusCode? outcome = null;
        bool historicalUnresolved = false;
        Exception? primaryFailure = null;
        try
        {
            if (restoredAdmission)
            {
                Assert.IsNotNull(conflictingFixture);
                var collision = conflictingFixture.Value;
                await VerifyCrossOwnerCollision(collision.Owner, collision.Id, owner, app, target.ID, token);
            }
            IssueInvoiceRequest request = Request(id);
            request.BillerID = owner;
            request.Tenant = app;
            request.BilleeID = target.ID;
            request.Terms = marker;
            request.NotifyBillee = false;
            RememberSyntheticCleanup(owner,id,target.ID,null,"registration-invoice",false);
            using HttpResponseMessage issued = await Post(request, token);
            outcome = issued.StatusCode;
            Assert.AreEqual(HttpStatusCode.OK, outcome);
            var persisted = await Read(id, owner);
            Assert.AreEqual(target.ID, persisted.GetGuid(nameof(Invoice.Billee)));
            Assert.AreEqual(app, persisted.GetGuid(nameof(Invoice.Tenant)));
            Assert.AreEqual(business, persisted.GetString(nameof(Invoice.BillerName)));
            RememberSyntheticCleanup(owner,id,target.ID,null,"registration-invoice",true);

            // Reuse this existing synthetic first issue and actual normal
            // registered application bearer. No additional invoice or send.
            Assert.AreEqual(!restoredAdmission, InvoiceCheckpoint.HasBillerScopedItems(persisted),
                "First issuance must use the exact running writer contract.");
            if (restoredAdmission)
                await VerifyFreshAdmission(owner, app, id, operation: "");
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
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            try
            {
                // An interrupted POST can commit before the response is lost. Keep the
                // billee when ownership or completion cannot be established.
                await RequireRetainedTestReleaseAsync();
                var row = await tables.GetTableClient(nameof(Invoice)).GetEntityIfExistsAsync<TableEntity>(seller, key);
                bool removeBillee = !row.HasValue && outcome is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                    or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                if (row.HasValue && row.Value is TableEntity observed)
                {
                    Assert.IsTrue(observed.GetGuid(nameof(Invoice.Billee)) == target.ID
                        && observed.GetGuid(nameof(Invoice.Tenant)) == app && observed.GetString(nameof(Invoice.Terms)) == marker,
                        "Cleanup requires this registration's exact synthetic invoice.");
                    RememberSyntheticCleanup(owner,id,target.ID,null,"registration-invoice",true);
                    if (InvoiceCheckpoint.ReadActive(observed) != PreparationCheckpoint.Preparing)
                    {
                        bool scoped = InvoiceCheckpoint.HasBillerScopedItems(observed);
                        if (scoped)
                            Assert.IsTrue(scopedItemFixtures.Add((owner, id)));
                        await DeleteOwnedInvoice(owner, id);
                        ForgetSyntheticCleanup(owner,id,target.ID,null,"registration-invoice");
                        if (scoped)
                            Assert.IsTrue(scopedItemFixtures.Remove((owner, id)));
                        removeBillee = true;
                    }
                }
                if (removeBillee && !historicalUnresolved)
                {
                    await RequireRetainedTestReleaseAsync();
                    await billees.DeleteAsync([created], preconditionCheck: true, successIfNotExist: false);
                    ForgetSyntheticCleanup(owner,null,target.ID,null,"registration-billee");
                    if (!row.HasValue) ForgetSyntheticCleanup(owner,id,target.ID,null,"registration-invoice");
                }
                else
                {
                    string message = "Retained uncertain TEST issuance or historical fixture and its synthetic billee for reconciliation.";
                    if (primaryFailure == null)
                        Assert.Fail(message);
                    else
                        Console.WriteLine(message); // Preserve the original assertion or transport failure.
                }
            }
            catch (Exception cleanupFailure) when (primaryFailure != null && !ReferenceEquals(primaryFailure, cleanupFailure))
            {
                throw new AggregateException("The original synthetic acceptance and its exact cleanup failed.",
                    primaryFailure, cleanupFailure);
            }
        }

        async Task VerifyHistoricalOwnedReadAsync(long historicalId)
        {
            Assert.AreNotEqual(id, historicalId);
            // Claim the already generated fixture for this exact acceptance
            // only. Even a preflight refusal must retain its evidence rather
            // than letting generic ClassCleanup discover and delete new rows.
            historicalUnresolved = true;
            Assert.IsTrue(invoices.Remove((owner, historicalId)));
            RememberSyntheticCleanup(owner,historicalId,null,null,"registration-historical",true);
            string historicalKey = Invoice.BuildRowKey(historicalId);
            string legacyPartition = InvoiceItem.BuildPartitionKey(historicalId);
            string scopedPartition = BillerInvoiceItem.BuildPartitionKey(owner, historicalId);
            DateTimeOffset createdAt = Invoice.ParseID(historicalId);
            TableClient parents = tables.GetTableClient(nameof(Invoice));
            TableClient legacyItems = tables.GetTableClient(nameof(InvoiceItem));
            TableClient revisions = tables.GetTableClient(InvoiceHistoryFixture.RevisionsTable);
            TableClient parts = tables.GetTableClient(InvoiceHistoryFixture.PartsTable);
            TableClient deliveries = tables.GetTableClient(InvoiceDeliveryFixture.Table);
            string historyFilter = TableClient.CreateQueryFilter($"PartitionKey eq {seller} and InvoiceCreated eq {createdAt}");
            string legacyFilter = TableClient.CreateQueryFilter($"PartitionKey eq {legacyPartition}");

            TableEntity seeded = await Read(historicalId, owner);
            Assert.IsTrue(ValidETag(seeded) && seeded.PartitionKey == seller && seeded.RowKey == historicalKey
                && seeded.GetGuid(nameof(Invoice.Tenant)) == app && seeded.GetGuid(nameof(Invoice.Billee)) == target.ID
                && !InvoiceCheckpoint.HasBillerScopedItems(seeded)
                && InvoiceCheckpoint.ReadActive(seeded) == PreparationCheckpoint.Draft
                && InvoiceCheckpoint.ReadHistoryReference(seeded) == null);
            await RequireUnsharedFixtureParent(owner, historicalId, seeded.ETag);
            Assert.IsEmpty(await ReadRowsAsync(legacyItems, legacyFilter, 0));
            Assert.IsEmpty(await ReadRowsAsync(revisions, historyFilter, 0));
            Assert.IsEmpty(await ReadRowsAsync(parts, historyFilter, 0));
            await AssertEmptyItemPartition(nameof(BillerInvoiceItem), scopedPartition);
            await RequireNoDeliveryOrPaymentAsync(seeded);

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

            // Bind the subsequent normal application read and cleanup to this
            // accepted parent, physical legacy line, and complete committed
            // history/parts. No fresh discovery is ever used as deletion authority.
            TableEntity committed = await Read(historicalId, owner);
            Assert.IsTrue(ValidETag(committed) && committed.ETag != seeded.ETag
                && !InvoiceCheckpoint.HasBillerScopedItems(committed)
                && InvoiceCheckpoint.ReadActive(committed) == PreparationCheckpoint.Ready
                && InvoiceCheckpoint.ReadHistoryReference(committed).HasValue
                && committed.GetGuid(nameof(Invoice.Tenant)) == app
                && committed.GetGuid(nameof(Invoice.Billee)) == target.ID
                && committed.GetString(nameof(Invoice.Terms)) == historical.Terms);
            var history = await ReadHistory(historicalId, owner);
            Assert.HasCount(3, history);
            Assert.AreEqual(InvoiceCheckpoint.ReadHistoryReference(committed), history[0].Revision.ID);
            Assert.AreEqual(InvoiceChangeKind.PreparationCompleted, history[0].Revision.ReadChange().Kind);
            Assert.AreEqual(InvoiceChangeKind.PreparationStarted, history[1].Revision.ReadChange().Kind);
            Assert.AreEqual(InvoiceChangeKind.ObservedBaseline, history[2].Revision.ReadChange().Kind);
            Assert.AreEqual(InvoiceLineEvidence.Verified, history[0].Snapshot.LineEvidence);
            Assert.AreEqual(InvoiceLineEvidence.Proposed, history[1].Snapshot.LineEvidence);
            Assert.IsTrue(InvoiceRevision.MatchesLines(history[0].Snapshot.Lines, historical.InvoiceItems));
            Invoice acceptedInvoice = (await services.GetRequiredService<IRepository<Invoice>>()
                .RetrieveAsync(seller, historicalKey))!;
            Assert.IsNotNull(acceptedInvoice);
            Assert.AreEqual(committed.ETag.ToString(), acceptedInvoice.ETag);
            Assert.IsTrue(InvoiceRevision.MatchesInvoice(history[0].Snapshot, acceptedInvoice));

            TableEntity[] acceptedLines = await ReadRowsAsync(legacyItems, legacyFilter, 1);
            TableEntity rawLine = acceptedLines.Single();
            Assert.IsTrue(rawLine.PartitionKey == legacyPartition
                && rawLine.RowKey == InvoiceItem.BuildRowKey(checked((int)historical.InvoiceItems[0].ID)));
            InvoiceItem lineEntity = (await services.GetRequiredService<IRepository<InvoiceItem>>()
                .RetrieveAsync(rawLine.PartitionKey, rawLine.RowKey))!;
            Assert.IsNotNull(lineEntity);
            Assert.AreEqual(rawLine.ETag.ToString(), lineEntity.ETag);
            Assert.IsTrue(InvoiceRevision.MatchesLines(history[0].Snapshot.Lines, [lineEntity]));
            await AssertEmptyItemPartition(nameof(BillerInvoiceItem), scopedPartition);

            TableEntity[] acceptedRevisions = await ReadRowsAsync(revisions, historyFilter, 3);
            Assert.HasCount(history.Count, acceptedRevisions);
            int partCount = history.Sum(entry => entry.Revision.PartCount);
            Assert.IsTrue(partCount is >= 3 and <= 32);
            TableEntity[] acceptedParts = await ReadRowsAsync(parts, historyFilter, partCount);
            Assert.HasCount(partCount, acceptedParts);
            HashSet<string> partKeys = new(StringComparer.Ordinal);
            var partRepository = services.GetRequiredService<IRepository<InvoiceRevisionPart>>();
            foreach (var entry in history)
            {
                InvoiceRevision revision = entry.Revision;
                TableEntity header = acceptedRevisions.Single(row => row.RowKey == revision.ID.ToString("D"));
                Assert.IsTrue(header.PartitionKey == seller && header.GetDateTimeOffset(nameof(InvoiceRevision.InvoiceCreated)) == createdAt
                    && header.ETag.ToString() == revision.ETag && header.GetInt32(nameof(InvoiceRevision.PartCount)) == revision.PartCount
                    && header.GetString(nameof(InvoiceRevision.ContentDigest)) == revision.ContentDigest);
                List<InvoiceRevisionPart> validated = [];
                for (int index = 0; index < revision.PartCount; index++)
                {
                    StorageKey expectedPart = revision.GetPartKey(index);
                    Assert.IsTrue(partKeys.Add(expectedPart.RowKey));
                    TableEntity observedPart = acceptedParts.Single(row => row.RowKey == expectedPart.RowKey);
                    Assert.IsTrue(observedPart.PartitionKey == expectedPart.PartitionKey
                        && observedPart.GetGuid(nameof(InvoiceRevisionPart.Revision)) == revision.ID
                        && observedPart.GetDateTimeOffset(nameof(InvoiceRevisionPart.InvoiceCreated)) == createdAt
                        && observedPart.GetInt32(nameof(InvoiceRevisionPart.Index)) == index);
                    InvoiceRevisionPart part = (await partRepository.RetrieveAsync(expectedPart.PartitionKey, expectedPart.RowKey))!;
                    Assert.IsNotNull(part);
                    Assert.AreEqual(observedPart.ETag.ToString(), part.ETag);
                    validated.Add(part);
                }
                InvoiceRevisionSnapshot decoded = revision.ReadSnapshot(validated);
                Assert.AreEqual(entry.Snapshot.LineEvidence, decoded.LineEvidence);
                Assert.IsTrue(InvoiceRevision.MatchesLines(entry.Snapshot.Lines, decoded.Lines));
                if (revision.ID == history[0].Revision.ID)
                    Assert.IsTrue(InvoiceRevision.MatchesInvoice(decoded, acceptedInvoice));
            }
            Assert.HasCount(acceptedParts.Length, partKeys);
            await RequireAcceptedEvidenceAsync(parentPresent: true);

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
            await RequireAcceptedEvidenceAsync(parentPresent: true);

            // Only the originally accepted versions are usable for deletion.
            // Missing/mismatched ETag, unexpected payment/delivery/history or
            // uncertain removal stops immediately and leaves remaining evidence.
            await RequireUnsharedFixtureParent(owner, historicalId, committed.ETag);
            await RequireNoDeliveryOrPaymentAsync(committed);
            await DeleteAcceptedAsync(parents, committed);
            await RequireAcceptedEvidenceAsync(parentPresent: false);
            List<TableEntity> remainingLines = [.. acceptedLines], remainingParts = [.. acceptedParts],
                remainingRevisions = [.. acceptedRevisions];
            await DeleteAcceptedAsync(legacyItems, rawLine);
            remainingLines.Remove(rawLine);
            foreach (TableEntity part in acceptedParts)
            {
                await RequireRemainingEvidenceAsync();
                await DeleteAcceptedAsync(parts, part);
                remainingParts.Remove(part);
            }
            foreach (TableEntity revision in acceptedRevisions)
            {
                await RequireRemainingEvidenceAsync();
                await DeleteAcceptedAsync(revisions, revision);
                remainingRevisions.Remove(revision);
            }
            await RequireRemainingEvidenceAsync();
            historicalUnresolved = false;
            ForgetSyntheticCleanup(owner,historicalId,null,null,"registration-historical");
            Console.WriteLine("Verified committed legacy application read, exact unchanged physical/history versions and admitted no-delivery cleanup.");

            // There is no cross-table transaction here. Recheck the complete
            // bounded residual set before each next conditional deletion.
            // Never discover a new row and promote it into the accepted set.
            async Task RequireRemainingEvidenceAsync()
            {
                Assert.IsFalse((await parents.GetEntityIfExistsAsync<TableEntity>(seller, historicalKey)).HasValue);
                await RequireUnsharedFixtureParent(owner, historicalId, observedVersion: null);
                RequireSameRows([.. remainingLines], await ReadRowsAsync(legacyItems, legacyFilter, remainingLines.Count));
                RequireSameRows([.. remainingRevisions], await ReadRowsAsync(revisions, historyFilter, remainingRevisions.Count));
                RequireSameRows([.. remainingParts], await ReadRowsAsync(parts, historyFilter, remainingParts.Count));
                await AssertEmptyItemPartition(nameof(BillerInvoiceItem), scopedPartition);
                await RequireNoDeliveryOrPaymentAsync(committed);
            }

            async Task RequireAcceptedEvidenceAsync(bool parentPresent)
            {
                var observed = await parents.GetEntityIfExistsAsync<TableEntity>(seller, historicalKey);
                Assert.AreEqual(parentPresent, observed.HasValue);
                if (parentPresent)
                    Assert.AreEqual(committed.ETag, observed.Value!.ETag);
                await RequireUnsharedFixtureParent(owner, historicalId, parentPresent ? committed.ETag : null);
                RequireSameRows(acceptedLines, await ReadRowsAsync(legacyItems, legacyFilter, acceptedLines.Length));
                RequireSameRows(acceptedRevisions, await ReadRowsAsync(revisions, historyFilter, acceptedRevisions.Length));
                RequireSameRows(acceptedParts, await ReadRowsAsync(parts, historyFilter, acceptedParts.Length));
                await AssertEmptyItemPartition(nameof(BillerInvoiceItem), scopedPartition);
                await RequireNoDeliveryOrPaymentAsync(committed);
            }

            async Task RequireNoDeliveryOrPaymentAsync(TableEntity parent)
            {
                await InvoiceDeliveryFixture.RequireUnclaimedAsync(deliveries, seller, historicalKey);
                Assert.IsNull(InvoiceCheckpoint.ReadPaymentPosition(parent));
                var payments = await InvoicePaymentFixture.ReadOwnedAsync(
                    tables.GetTableClient(InvoicePaymentFixture.PaymentsTable),
                    tables.GetTableClient(InvoicePaymentFixture.PostingsTable),
                    tables.GetTableClient(InvoicePaymentIndexFixture.Table), parent, owner, historicalId, target.ID);
                Assert.IsEmpty(payments.Receipts);
                Assert.IsEmpty(payments.Postings);
                Assert.IsEmpty(payments.Indexes);
            }

            static async Task<TableEntity[]> ReadRowsAsync(TableClient table, string filter, int maximum)
            {
                List<TableEntity> rows = [];
                await foreach (TableEntity row in table.QueryAsync<TableEntity>(filter, maxPerPage: 32))
                {
                    Assert.IsTrue(rows.Count < maximum && ValidETag(row), "Unexpected or unversioned synthetic fixture evidence.");
                    rows.Add(row);
                }
                return [.. rows.OrderBy(row => row.RowKey, StringComparer.Ordinal)];
            }

            static void RequireSameRows(TableEntity[] accepted, TableEntity[] observed)
                => CollectionAssert.AreEqual(accepted.Select(row => (row.PartitionKey, row.RowKey, row.ETag)).ToArray(),
                    observed.Select(row => (row.PartitionKey, row.RowKey, row.ETag)).ToArray(),
                    "Unexpected physical or immutable history change; retain evidence.");

            static async Task DeleteAcceptedAsync(TableClient table, TableEntity accepted)
            {
                Assert.IsTrue(ValidETag(accepted));
                await RequireRetainedTestReleaseAsync();
                Response deleted = await table.DeleteEntityAsync(accepted.PartitionKey, accepted.RowKey, accepted.ETag);
                Assert.AreEqual((int)HttpStatusCode.NoContent, deleted.Status);
            }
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
        await RequireRetainedTestReleaseAsync();
        return await http.SendAsync(request);
    }
}
