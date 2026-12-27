using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

// This separately invoked project NEVER skips missing deployment configuration.
[TestClass]
[DoNotParallelize]
public sealed partial class DeployedInvoiceTests
{
    private static HttpClient http = null!;
    private static TableServiceClient tables = null!;
    private static ServiceBusClient bus = null!;
    private static ServiceProvider services = null!;
    private static Guid tenant = Guid.NewGuid();
    private static Guid biller = Guid.NewGuid();
    private static Guid billee = Guid.NewGuid();
    private static string itemSubject => $"Synthetic CI service {biller:N}";
    private static readonly List<(Guid Biller, long ID)> invoices = [];
    private static readonly HashSet<(Guid Biller, long ID)> notificationFixtures = [];
    private static readonly HashSet<(Guid Biller, long ID)> scopedItemFixtures = [];
    private static bool receiptConsumerIndexed;
    private static bool rollbackOnly;
    private static bool restoredAdmission;
    private static Guid referenceBiller;
    private static Guid? configuredReferenceBiller;
    private static long referenceInvoice;
    private const string ReferenceTerms = "Niobium.Invoicing CI reference fixture";

    [ClassInitialize]
    public static async Task Initialize(TestContext context)
    {
        diagnosticsStarted = DateTimeOffset.UtcNow;
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"), "Only the test environment is allowed.");
        recoveryDrill = ReadRecoveryDrillPhase();
        rollbackOnly = Environment.GetEnvironmentVariable("TEST_ROLLBACK_DRILL") == "true";
        if (rollbackOnly)
            Assert.IsTrue(recoveryDrill == RecoveryDrillPhase.Inline && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/heads/main" && Environment.GetEnvironmentVariable("AZURE_ENV_NAME") == "test",
                "Only the reviewed hosted TEST rollback drill may omit unrelated fixture setup.");
        Uri endpoint = new(Required("TEST_API_URL"));
        Assert.IsTrue(endpoint.Scheme == "https" && endpoint.Host.EndsWith(".azurewebsites.net", StringComparison.Ordinal)
            && endpoint.Host.Contains("test", StringComparison.OrdinalIgnoreCase), "A test Azure Functions hostname is required.");
        string account = Required("TEST_STORAGE_ACCOUNT");
        Assert.IsTrue(account.EndsWith("test", StringComparison.Ordinal), "A test storage account is required.");
        string connection = Required("TEST_SERVICEBUS_CONNECTION");
        string busHost = ServiceBusConnectionStringProperties.Parse(connection).FullyQualifiedNamespace;
        Assert.IsTrue(busHost.EndsWith("test.servicebus.windows.net", StringComparison.Ordinal), "A test Service Bus namespace is required.");
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(40) };
        string expected = Required("TEST_EXPECTED_COMMIT");
        Assert.IsTrue(expected.Length == 40 && expected.All(Char.IsAsciiHexDigit), "The exact tested commit is required.");
        string? reconcile = Environment.GetEnvironmentVariable("TEST_RECOVERY_RECONCILE");
        bool originalCleanup = AllowRecoveryReconciliation(recoveryDrill == RecoveryDrillPhase.Cleanup, reconcile,
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), Environment.GetEnvironmentVariable("GITHUB_REF"),
            Environment.GetEnvironmentVariable("AZURE_ENV_NAME"), Environment.GetEnvironmentVariable("AZURE_RESOURCE_GROUP"), account);
        if (recoveryDrill == RecoveryDrillPhase.Inline && !rollbackOnly)
            await PrepareTelemetryAuthenticationAsync();
        await Eventually(async () =>
        {
            try
            {
                using JsonDocument? json = await ReadReleaseHealthAsync();
                if (json is null)
                    return false;
                if (!json.RootElement.TryGetProperty("commit", out JsonElement commit) || commit.ValueKind != JsonValueKind.String)
                    return false;
                string actual = commit.GetString()!;
                // Recovery reconciliation only deletes an exact proven original
                // synthetic fixture using its persisted version fences. No app
                // mutation or old-binary rollback is involved. It still requires a
                // real healthy canonical TEST endpoint and exact TEST account.
                bool exact = actual == expected || originalCleanup && actual.Length == 40 && actual.All(Char.IsAsciiHexDigit);
                bool ready = json.RootElement.TryGetProperty("status", out JsonElement status)
                    && status.ValueKind == JsonValueKind.String && status.GetString() == "ready";
                if (!exact || !ready)
                    return false;
                TestReleaseIdentity release = ReadTestRelease(json.RootElement);
                RequireExpectedOrdinaryPublication(release);
                verifiedTestRelease = release;
                restoredAdmission = release.Restored;
                return true;
            }
            catch (HttpRequestException) { return false; }
            catch (TaskCanceledException) { return false; }
            catch (JsonException) { return false; }
        }, "The deployed binary did not report the expected commit.");
        // For reconciliation-only cleanup, expected is the authenticated
        // original capture commit, used by the private handoff/cleanup receipt.
        // Do not treat it as the current running release if one has changed.
        verifiedTestCommit = expected;
        tables = new TableServiceClient(new Uri($"https://{account}.table.core.windows.net"), new TableSharedKeyCredential(account, Required("TEST_STORAGE_KEY")));
        ServiceCollection collection = new();
        collection.AddLogging();
        collection.AddDatabase();
        collection.AddSingleton<IAzureTableClientFactory>(new TableFactory(tables));
        services = collection.BuildServiceProvider();
        bus = new ServiceBusClient(connection, new ServiceBusClientOptions { TransportType = ServiceBusTransportType.AmqpWebSockets });
        _ = Required("TEST_SIGNING_KEY");
        _ = Required("TEST_TOKEN_ISSUER");
        _ = Required("TEST_TOKEN_AUDIENCE");
        if (recoveryDrill == RecoveryDrillPhase.Inline && !rollbackOnly)
        {
            try
            {
                receiptConsumerIndexed = await IsNotificationReceiptConsumerIndexed();
                await EnsureReferenceInvoice();
            }
            catch (Exception setupError)
            {
                // ClassCleanup is not guaranteed after ClassInitialize failure.
                // Do not infer ownership from a lost create acknowledgement.
                try { await PreserveFixtureCustodyAsync(); }
                catch (Exception custodyError) { throw new AggregateException("Synthetic initialization and fixture custody failed.", setupError, custodyError); }
                throw;
            }
        }
    }

    internal static bool AllowRecoveryReconciliation(bool cleanup, string? flag, string? hosted, string? branch,
        string? tier, string? group, string account)
    {
        if (String.IsNullOrEmpty(flag))
            return false;
        if (flag != "true" || !cleanup || hosted != "true" || branch != "refs/heads/main" || tier != "test" ||
            group != "rg-niobium-invoicing-test" || account != "niobiuminvoicingstdtest")
            throw new InvalidOperationException("Only the reviewed hosted original TEST cleanup may reconcile across releases.");
        return true;
    }

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public async Task RequireRecoveryCase()
    {
        await RequireRetainedTestReleaseAsync();
        if (rollbackOnly)
            Assert.AreEqual(nameof(Deployed_scoped_MCP_OAuth_enforces_code_resource_and_biller_binding), TestContext.TestName,
                "The exact hosted rollback continuity test must be selected.");
        if (recoveryDrill != RecoveryDrillPhase.Inline)
            Assert.AreEqual(nameof(Deployed_retained_blob_restores_the_committed_invoice_cutoff), TestContext.TestName,
                "A split recovery phase must select the retained-copy case.");
    }

    [ClassCleanup]
    public static async Task Cleanup()
    {
        List<Exception> failures = [];
        bool releaseStable = false;
        try
        {
            // Delete only acknowledged synthetic records while the complete
            // verified release identity stays the same. The separately reviewed
            // rollback drill rebinds to its authenticated exact historical target;
            // split recovery keeps its existing explicit reconciliation guards.
            if (tables != null)
                await GuardedFixtureCleanupAsync(invoices.ToArray(), RequireRetainedTestReleaseAsync,
                    fixture => DeleteOwnedInvoice(fixture.Biller, fixture.ID), fixture => invoices.Remove(fixture), failures);
            else if (verifiedTestRelease is not null)
                await RequireRetainedTestReleaseAsync();
            releaseStable = verifiedTestRelease is not null;
        }
        catch (Exception error) { failures.Add(error); }
        try
        {
            if (bus != null) await bus.DisposeAsync();
            services?.Dispose();
            if (releaseStable && recoveryDrill == RecoveryDrillPhase.Inline && !rollbackOnly)
            {
                await CaptureStorageRecoveryEvidence();
                await CaptureHostDiagnostics();
            }
            if (releaseStable) await RequireRetainedTestReleaseAsync();
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            // Includes the last release observation and failed/uncertain
            // direct setup/finally paths. Retain evidence, never guess ownership.
            if (HasPendingFixtureCustody())
            {
                failures.Add(new InvalidOperationException("Synthetic fixture custody requires separately reviewed reconciliation."));
                try { await PreserveFixtureCustodyAsync(); }
                catch (Exception receiptError) { failures.Add(receiptError); }
            }
            http?.Dispose();
        }
        if (failures.Count > 0)
            throw new AggregateException("Synthetic test fixture cleanup failed or its exact release changed; retained evidence must be reconciled separately.", failures);
    }

    [TestMethod]
    [DataRow("missing", 401)]
    [DataRow("invalid", 401)]
    [DataRow("wrong-biller", 403)]
    [DataRow("wrong-tenant", 403)]
    public async Task Deployed_middleware_and_handler_reject_unauthorized_issuance(string mode, int status)
    {
        IssueInvoiceRequest request = Request(Invoice.ParseID(DateTimeOffset.UtcNow));
        string? token = mode == "missing" ? null : mode == "invalid" ? "invalid-test-token" : Token(
            mode == "wrong-biller" ? Guid.NewGuid() : biller, mode == "wrong-tenant" ? Guid.NewGuid() : tenant);
        RememberSyntheticCleanup(biller,request.InvoiceID,billee,null,"denied-invoice-request",false);
        using HttpResponseMessage response = await Post(request, token);
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.IsFalse((await tables.GetTableClient(nameof(Invoice)).GetEntityIfExistsAsync<TableEntity>(
            Invoice.BuildPartitionKey(biller),Invoice.BuildRowKey(request.InvoiceID))).HasValue);
        ForgetSyntheticCleanup(biller,request.InvoiceID,billee,null,"denied-invoice-request");
    }

    [TestMethod]
    public async Task Deployed_HTTP_persists_validates_replays_and_renders_saved_token_HTML()
    {
        long id = await SeedInvoice();
        IssueInvoiceRequest request = Request(id);
        request.NotifyBillee = true; // HTTP must still suppress notification.
        using (HttpResponseMessage first = await Post(request, Token(biller, tenant)))
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        TableEntity saved = await Read(id);
        Assert.AreEqual(11500L, saved.GetInt64(nameof(Invoice.GrandTotalCents)));
        Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(saved));
        Assert.IsFalse(saved.ContainsKey(nameof(Invoice.Token)));
        using (HttpResponseMessage replay = await Post(request, Token(biller, tenant)))
            Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(saved.ETag, (await Read(id)).ETag, "Exact replay must not rewrite the invoice.");
        request.InvoiceItems[0].UnitPriceCurrency = "AUD";
        using (HttpResponseMessage invalid = await Post(request, Token(biller, tenant)))
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        request.InvoiceItems[0].UnitPriceCurrency = "NZD";
        string linkToken = Guid.NewGuid().ToString("N");
        saved[nameof(Invoice.Token)] = linkToken;
        await RequireRetainedTestReleaseAsync();
        await tables.GetTableClient(nameof(Invoice)).UpdateEntityAsync(saved, saved.ETag, TableUpdateMode.Merge);
        using (HttpResponseMessage denied = await http.GetAsync($"/{biller}/invoices/{id}?token=invalid"))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using HttpResponseMessage view = await http.GetAsync($"/{biller}/invoices/{id}?token={linkToken}");
        Assert.AreEqual(HttpStatusCode.OK, view.StatusCode);
        Assert.AreEqual("text/html", view.Content.Headers.ContentType?.MediaType);
        Assert.IsTrue(view.Headers.CacheControl?.NoStore is true);
        CollectionAssert.AreEqual(new[] { "no-referrer" }, view.Headers.GetValues("Referrer-Policy").ToArray());
        string html = await view.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "Synthetic CI customer");
        StringAssert.Contains(html, "&lt;script&gt;literal&lt;/script&gt;");
        request.InvoiceItems[0].Quantity = 2;
        using HttpResponseMessage changed = await Post(request, Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.Conflict, changed.StatusCode);
        await VerifyReadOnlyClient(id, linkToken);
    }

    [TestMethod]
    public async Task Deployed_queue_consumer_persists_and_updates_through_the_real_test_queue()
    {
        long id = await SeedInvoice();
        IssueInvoiceRequest request = Request(id);
        IssueInvoiceCommand command = new()
        {
            Tenant = tenant,
            BillerID = biller,
            BilleeID = billee,
            InvoiceID = id,
            Billee = BuildFixtureBillee(),
            InvoiceItems = request.InvoiceItems,
            Terms = request.Terms,
            NotifyBillee = false
        };
        await using ServiceBusSender sender = bus.CreateSender("issueinvoicecommand");
        await RequireRetainedTestReleaseAsync();
        await sender.SendMessageAsync(new ServiceBusMessage(JsonMarshaller.Marshall(command)) { MessageId = Guid.NewGuid().ToString(), ContentType = "application/json" });
        TableEntity saved = await WaitForPreparedInvoice(11500L);
        Assert.IsFalse(saved.ContainsKey(nameof(Invoice.Token)));
        Assert.IsFalse(saved.ContainsKey(nameof(Invoice.Delivered)));
        // Observe a second completed processing cycle without competing with the real notification consumer.
        command.InvoiceItems[0].Quantity = 2;
        await RequireRetainedTestReleaseAsync();
        await sender.SendMessageAsync(new ServiceBusMessage(JsonMarshaller.Marshall(command)) { MessageId = Guid.NewGuid().ToString(), ContentType = "application/json" });
        await WaitForPreparedInvoice(23000L);

        async Task<TableEntity> WaitForPreparedInvoice(long total)
        {
            TableEntity? prepared = null;
            await Eventually(async () =>
            {
                prepared = await Read(id);
                return prepared.GetInt64(nameof(Invoice.GrandTotalCents)) == total
                    && InvoiceCheckpoint.ReadActive(prepared) == PreparationCheckpoint.Ready;
            }, "The real queue consumer did not finish preparing the expected invoice.");
            return prepared!;
        }
    }

    [TestMethod]
    public async Task Real_test_notification_service_confirms_delivery_for_the_approved_mailbox()
    {
        string recipient = Required("TEST_NOTIFICATION_RECIPIENT");
        Assert.IsTrue(System.Net.Mail.MailAddress.TryCreate(recipient, out _), "A valid approved test mailbox is required.");
        Guid sender = referenceBiller;
        TableEntity fixture = await Read(referenceInvoice, sender);
        Guid group = fixture.GetGuid(nameof(Invoice.Tenant)) ?? throw new InvalidOperationException("The existing test invoice has no tenant.");
        long id = await SeedInvoice(sender, group, recipient);
        IssueInvoiceCommand command = new()
        {
            Tenant = group,
            BillerID = sender,
            BilleeID = billee,
            InvoiceID = id,
            Billee = BuildFixtureBillee(sender, recipient),
            InvoiceItems = Request(id).InvoiceItems,
            NotifyBillee = true
        };
        await using ServiceBusSender incoming = bus.CreateSender("issueinvoicecommand");
        notificationFixtures.Add((sender, id));
        await RequireRetainedTestReleaseAsync();
        await incoming.SendMessageAsync(new ServiceBusMessage(JsonMarshaller.Marshall(command))
        {
            MessageId = Guid.NewGuid().ToString(),
            ContentType = "application/json"
        });
        await Eventually(async () => (await Read(id, sender)).ContainsKey(nameof(Invoice.Delivered)), "The real notification enqueue was not acknowledged.");
        TableEntity saved = await Read(id, sender);
        Assert.AreEqual(PreparationCheckpoint.Frozen, InvoiceCheckpoint.ReadActive(saved));
        Assert.IsTrue(saved.GetString(nameof(Invoice.RecipientEmail)) == recipient, "The stored recipient must match the approved test mailbox.");
        await AssertFrozenManagedNotificationLink(saved, sender, id);
        int? statusCode = null;
        InvoiceDeliveryState? delivery = null;
        try
        {
            await Eventually(async () =>
            {
                using HttpRequestMessage statusRequest = new(HttpMethod.Get, $"/{sender}/invoices/{id}/status");
                statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(sender, group));
                using HttpResponseMessage statusResponse = await http.SendAsync(statusRequest);
                statusCode = (int)statusResponse.StatusCode;
                if (!statusResponse.IsSuccessStatusCode)
                    return false;
                InvoiceLifecycleStatus? status = JsonSerializer.Deserialize<InvoiceLifecycleStatus>(
                    await statusResponse.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                delivery = status?.Delivery;
                return status is { Delivery: InvoiceDeliveryState.Delivered, ConfirmedDeliveredAt: not null, Notification: not null };
            }, "The owned invoice did not project a verified provider delivery receipt.");
        }
        catch (AssertFailedException)
        {
            string evidence = await DescribeReceiptBoundaryAsync(sender, id);
            Assert.Fail($"The owned invoice did not project a verified delivery receipt. HTTP {statusCode}; delivery {delivery}. {evidence}");
        }
    }

    [TestMethod]
    public async Task Fixture_collision_leaves_the_existing_invoice_unchanged_and_unclaimed_for_cleanup()
    {
        long id = await SeedInvoice();
        TableEntity existing = await Read(id);
        int trackedCount = invoices.Count;
        RequestFailedException collision = await Assert.ThrowsAsync<RequestFailedException>(() => SeedInvoice(invoiceID: id));
        Assert.AreEqual(409, collision.Status);
        Assert.AreEqual(trackedCount, invoices.Count, "A failed creation must not schedule the existing row for cleanup.");
        Assert.AreEqual(existing.ETag, (await Read(id)).ETag, "A fixture collision must not replace the existing invoice.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reference_fixture_is_retained_only_after_successful_issuance(bool invalidRequest)
    {
        int trackedCount = invoices.Count;
        long id = await SeedInvoice();
        IssueInvoiceRequest request = Request(id);
        if (invalidRequest)
            request.InvoiceItems[0].UnitPriceCurrency = "AUD";
        try
        {
            if (invalidRequest)
            {
                HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => IssueReferenceInvoice(request));
                Assert.AreEqual(HttpStatusCode.BadRequest, failure.StatusCode);
                NullableResponse<TableEntity> remaining = await tables.GetTableClient(nameof(Invoice))
                    .GetEntityIfExistsAsync<TableEntity>(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(id));
                Assert.IsFalse(remaining.HasValue, "Failed reference issuance must remove its acknowledged seed.");
            }
            else
            {
                await IssueReferenceInvoice(request);
                Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(await Read(id)));
            }
            Assert.AreEqual(trackedCount, invoices.Count, "Only successfully issued references are retained; failed seeds are already cleaned.");
        }
        finally
        {
            NullableResponse<TableEntity> remaining = await tables.GetTableClient(nameof(Invoice))
                .GetEntityIfExistsAsync<TableEntity>(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(id));
            if (remaining.HasValue)
                await DeleteOwnedInvoice(biller, id);
            invoices.Remove((biller, id));
        }
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("invalid-test-function-key", false)]
    [DataRow(null, true)]
    public async Task Debug_email_route_rejects_requests_without_a_valid_function_key(string? functionKey, bool bearer)
    {
        // An existing, ready invoice distinguishes route absence from a missing-invoice result.
        // A blank recipient also prevents a notification if the authorization assertion regresses.
        long id = await SeedInvoice(recipient: string.Empty);
        using HttpResponseMessage issued = await Post(Request(id), Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        TableEntity before = await Read(id);
        using HttpRequestMessage request = new(HttpMethod.Get, $"/email/{biller}/invoices/{id}");
        if (functionKey != null)
            request.Headers.Add("x-functions-key", functionKey);
        if (bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(biller, tenant));
        await RequireRetainedTestReleaseAsync();
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(before.ETag, (await Read(id)).ETag, "A rejected request must not change the invoice.");
    }

    [TestMethod]
    public async Task Function_key_authorizes_manual_email_through_the_real_test_notification_service()
    {
        string recipient = Required("TEST_NOTIFICATION_RECIPIENT");
        Assert.IsTrue(System.Net.Mail.MailAddress.TryCreate(recipient, out _), "A valid approved test mailbox is required.");
        TableEntity reference = await Read(referenceInvoice, referenceBiller);
        Guid group = reference.GetGuid(nameof(Invoice.Tenant)) ?? throw new InvalidOperationException("The existing test invoice has no tenant.");
        long id = await SeedInvoice(referenceBiller, group, recipient);
        IssueInvoiceRequest invoice = Request(id);
        invoice.BillerID = referenceBiller;
        invoice.Tenant = group;
        using HttpResponseMessage issued = await Post(invoice, Token(referenceBiller, group));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        TableEntity before = await Read(id, referenceBiller);
        Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(before));
        Assert.IsFalse(before.ContainsKey(nameof(Invoice.Delivered)));
        Assert.IsFalse(before.ContainsKey(nameof(Invoice.Token)));

        using HttpRequestMessage request = new(HttpMethod.Get, $"/email/{referenceBiller}/invoices/{id}");
        request.Headers.Add("x-functions-key", await ReadExistingTestFunctionKey());
        notificationFixtures.Add((referenceBiller, id));
        await RequireRetainedTestReleaseAsync();
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(0, (await response.Content.ReadAsByteArrayAsync()).Length);

        TableEntity saved = await Read(id, referenceBiller);
        Assert.AreEqual(PreparationCheckpoint.Frozen, InvoiceCheckpoint.ReadActive(saved));
        Assert.IsTrue(saved.ContainsKey(nameof(Invoice.Delivered)), "Manual sending must persist its enqueue acknowledgement.");
        await AssertNotificationHistory(referenceBiller, id, saved);
        Assert.IsTrue(saved.GetString(nameof(Invoice.RecipientEmail)) == recipient, "Only the approved test mailbox may receive this notification.");
        InvoiceRecipientLink initial = await AssertFrozenManagedNotificationLink(saved, referenceBiller, id);
        ChangeInvoiceRecipientLinkRequest change = new()
        {
            Operation = Guid.NewGuid(),
            ExpectedGeneration = initial.Generation,
            Reason = "Synthetic replacement after the first managed notification"
        };
        using HttpResponseMessage changed = await LifecycleRequest(id, "recipient-link/replace", change,
            Token(referenceBiller, group), referenceBiller);
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
        InvoiceRecipientLinkResult? replacement = await changed.Content.ReadFromJsonAsync<InvoiceRecipientLinkResult>();
        Assert.IsNotNull(replacement);
        Assert.AreNotEqual(initial.Generation, replacement.Link.Generation);
        Assert.AreEqual(replacement.Link.IssuedAt.AddDays(90), replacement.Link.ExpiresAt);
        Uri link = await VerifiedPublicRecipientLink(replacement.Url, referenceBiller, id);
        HttpStatusCode view = await ReadManagedPublicLinkStatus(link);
        Assert.AreEqual(HttpStatusCode.OK, view);

        TableEntity replaced = await Read(id, referenceBiller);
        InvoiceLifecycleSnapshot checkpoint = InvoiceCheckpoint.ReadEvidence(replaced);
        Assert.IsTrue(checkpoint.FrozenRecipientLink == initial,
            "Replacement must preserve the link generation frozen for notification.");
        Assert.AreEqual(replacement.Link.Generation, checkpoint.RecipientLink?.Generation);
    }

    private static async Task<InvoiceRecipientLink> AssertFrozenManagedNotificationLink(TableEntity invoice, Guid owner, long id)
    {
        Assert.IsFalse(invoice.ContainsKey(nameof(Invoice.Token)), "New TEST notifications must use a managed recipient link.");
        InvoiceLifecycleSnapshot checkpoint = InvoiceCheckpoint.ReadEvidence(invoice);
        Assert.AreEqual(7, checkpoint.Version);
        InvoiceRecipientLink? frozen = checkpoint.FrozenRecipientLink;
        Assert.IsNotNull(frozen);
        Assert.AreEqual(frozen, checkpoint.RecipientLink);
        Assert.AreEqual(frozen.IssuedAt.AddDays(90), frozen.ExpiresAt);
        Assert.IsTrue(DateTimeOffset.UtcNow < frozen.ExpiresAt);

        string wrongToken = "v3." + new string('0', 64);
        using HttpResponseMessage denied = await http.GetAsync($"/{owner}/invoices/{id}?token={wrongToken}");
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        return frozen;
    }

    [TestMethod]
    public async Task Function_key_manual_email_preserves_the_missing_recipient_skip()
    {
        long id = await SeedInvoice(recipient: string.Empty);
        using HttpResponseMessage issued = await Post(Request(id), Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        TableEntity before = await Read(id);
        using HttpRequestMessage request = new(HttpMethod.Get, $"/email/{biller}/invoices/{id}");
        request.Headers.Add("x-functions-key", await ReadExistingTestFunctionKey());
        await RequireRetainedTestReleaseAsync();
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        TableEntity saved = await Read(id);
        Assert.AreEqual(before.ETag, saved.ETag);
        Assert.IsFalse(saved.ContainsKey(nameof(Invoice.Delivered)));
        Assert.IsFalse(saved.ContainsKey(nameof(Invoice.Token)));
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("invalid-test-function-key", false)]
    [DataRow(null, true)]
    public async Task Debug_view_rejects_missing_invalid_and_bearer_only_credentials(string? functionKey, bool bearer)
    {
        long id = await SeedInvoice(recipient: string.Empty);
        using HttpResponseMessage issued = await Post(Request(id), Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        TableEntity before = await Read(id);
        using HttpRequestMessage request = new(HttpMethod.Get, $"/debug/{biller}/invoices/{id}");
        if (functionKey != null)
            request.Headers.Add("x-functions-key", functionKey);
        if (bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(biller, tenant));
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(before.ETag, (await Read(id)).ETag, "A rejected debug request must not change storage.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Function_key_debug_view_preserves_storage_and_public_link_policy(bool frozen)
    {
        long id = await SeedInvoice(recipient: string.Empty, legacyFrozen: frozen);
        IssueInvoiceRequest invoice = Request(id);
        if (!frozen)
        {
            using HttpResponseMessage issued = await Post(invoice, Token(biller, tenant));
            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        }
        TableEntity before = await Read(id);
        string? linkToken = before.GetString(nameof(Invoice.Token));
        string itemFilter = TableClient.CreateQueryFilter($"PartitionKey eq {InvoiceItem.BuildPartitionKey(id)}");
        List<string> itemVersions = [];
        await foreach (TableEntity item in tables.GetTableClient(nameof(InvoiceItem)).QueryAsync<TableEntity>(itemFilter))
            itemVersions.Add(item.RowKey + ":" + item.ETag);

        string functionKey = await ReadExistingTestFunctionKey();
        using HttpRequestMessage request = new(HttpMethod.Get, $"/debug/{biller}/invoices/{id}");
        request.Headers.Add("x-functions-key", functionKey);
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true, "Debug HTML must not be cached.");
        string html = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(html.Contains("Synthetic CI customer", StringComparison.Ordinal));
        Assert.IsTrue(html.Contains(itemSubject, StringComparison.Ordinal));
        Assert.IsTrue(html.Contains("&lt;script&gt;literal&lt;/script&gt;", StringComparison.Ordinal), "Debug rendering must preserve HTML encoding.");
        Assert.IsTrue(linkToken == null || !html.Contains(linkToken, StringComparison.Ordinal), "Debug HTML must not disclose the saved link token.");
        TableEntity after = await Read(id);
        Assert.AreEqual(before.ETag, after.ETag);
        Assert.AreEqual(frozen ? PreparationCheckpoint.Frozen : PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(after));
        Assert.IsTrue(after.GetString(nameof(Invoice.Token)) == linkToken, "Debug viewing must not create or rotate a token.");
        Assert.IsFalse(after.ContainsKey(nameof(Invoice.Delivered)));
        List<string> itemsAfter = [];
        await foreach (TableEntity item in tables.GetTableClient(nameof(InvoiceItem)).QueryAsync<TableEntity>(itemFilter))
            itemsAfter.Add(item.RowKey + ":" + item.ETag);
        CollectionAssert.AreEquivalent(itemVersions, itemsAfter);

        // A Functions key must not turn the separate public route into another tokenless debug path.
        using HttpRequestMessage publicMissing = new(HttpMethod.Get, $"/{biller}/invoices/{id}");
        publicMissing.Headers.Add("x-functions-key", functionKey);
        using HttpResponseMessage missing = await http.SendAsync(publicMissing);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        using HttpResponseMessage wrong = await http.GetAsync($"/{biller}/invoices/{id}?token=wrong-test-token");
        Assert.AreEqual(HttpStatusCode.Forbidden, wrong.StatusCode);
        if (frozen)
        {
            using HttpResponseMessage valid = await http.GetAsync($"/{biller}/invoices/{id}?token={linkToken}");
            Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
            Assert.IsTrue(await valid.Content.ReadAsStringAsync() == html, "Debug and public viewing must share rendering.");
        }
        invoice.InvoiceItems[0].Quantity = 2;
        using HttpResponseMessage edit = await Post(invoice, Token(biller, tenant));
        Assert.AreEqual(frozen ? HttpStatusCode.Conflict : HttpStatusCode.OK, edit.StatusCode);
    }

    [TestMethod]
    public async Task Function_key_debug_view_returns_404_for_a_missing_invoice()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"/debug/{Guid.NewGuid()}/invoices/{Invoice.ParseID(DateTimeOffset.UtcNow)}");
        request.Headers.Add("x-functions-key", await ReadExistingTestFunctionKey());
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
    }

    private static async Task<string> VerifiedTestFunctionApp(CancellationToken cancellationToken = default)
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        Assert.AreEqual("test", Required("AZURE_ENV_NAME"));
        Uri endpoint = http.BaseAddress!;
        string app = endpoint.Host.Split('.')[0];
        Assert.IsTrue(app.EndsWith("test", StringComparison.Ordinal) && endpoint.Scheme == "https"
            && endpoint.Host.EndsWith(".azurewebsites.net", StringComparison.Ordinal), "Only the existing test Functions app is allowed.");
        string group = Required("AZURE_RESOURCE_GROUP");
        string hostname = await ReadAzureValueAs("tsv", cancellationToken, "resource", "show", "--resource-group", group, "--name", app,
            "--resource-type", "Microsoft.Web/sites", "--api-version", "2024-11-01", "--query", "properties.defaultHostName");
        Assert.IsTrue(string.Equals(endpoint.Host, hostname, StringComparison.OrdinalIgnoreCase), "The test app must match the verified deployment host.");
        return app;
    }

    private static async Task<bool> IsNotificationReceiptConsumerIndexed()
    {
        string app = await VerifiedTestFunctionApp();
        string count = await ReadAzureValue("functionapp", "function", "list",
            "--resource-group", Required("AZURE_RESOURCE_GROUP"), "--name", app,
            "--query", "length([?name=='InvoiceNotificationDeliveryConsumer' || ends_with(name, '/InvoiceNotificationDeliveryConsumer')])");
        Assert.IsTrue(count is "0" or "1", "An unambiguous test receipt listener result is required.");
        return count == "1";
    }

    private static async Task<string> ReadExistingTestFunctionKey()
    {
        string app = await VerifiedTestFunctionApp();
        string group = Required("AZURE_RESOURCE_GROUP");
        // Read its existing default host function key through the workflow's Azure identity.
        // Do not use a master key, create/rotate keys or print credentials in assertions/logs.
        string key = await ReadAzureValue("functionapp", "keys", "list", "--resource-group", group, "--name", app,
            "--query", "functionKeys.default");
        Assert.IsTrue(!string.IsNullOrWhiteSpace(key) && !key.Any(char.IsWhiteSpace), "An existing test function key is required.");
        return key;
    }

    private static Task<string> ReadAzureValue(params string[] arguments)
        => ReadAzureValueAs("tsv", CancellationToken.None, arguments);

    private static async Task<string> ReadAzureValueAs(string output, CancellationToken cancellationToken, params string[] arguments)
    {
        (int code, string value, string reason) = await QueryAzureAsync(output, cancellationToken, arguments);
        Assert.AreEqual(0, code, $"Unable to read the existing test app through the workflow Azure identity ({reason}).");
        return value;
    }

    private static Task<(int Code, string Value, string Reason)> QueryAzureAsync(string output,
        CancellationToken cancellationToken, params string[] arguments)
    {
        ProcessStartInfo start = new("az")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        foreach (string argument in new[] { "--only-show-errors", "--output", output })
            start.ArgumentList.Add(argument);
        return RunAzureReadAsync(start, TimeSpan.FromSeconds(60), cancellationToken);
    }

    internal static async Task<(int Code, string Value, string Reason)> RunAzureReadAsync(ProcessStartInfo start,
        TimeSpan maximumReadTime, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Azure CLI could not start.");
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(maximumReadTime);
        Task<string> result = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            string value = await result;
            string detail = await error;
            // Return only fixed error categories. Azure CLI output can include credentials or test data.
            return (process.ExitCode, value.Trim(), AzureReadReason(detail));
        }
        catch (Exception failure)
        {
            bool hasExited = process.HasExited;
            if (!hasExited)
                process.Kill(entireProcessTree: true);
            if (failure is OperationCanceledException && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                return (-1, string.Empty, "transport-read-failed");
            throw;
        }
    }

    private static string AzureReadReason(string detail)
    {
        string lower = detail.ToLowerInvariant();
        if (lower.Contains("authorizationpermissionmismatch", StringComparison.Ordinal)
            || lower.Contains("authorizationfailed", StringComparison.Ordinal)
            || lower.Contains("insufficientaccess", StringComparison.Ordinal)
            || lower.Contains("forbidden", StringComparison.Ordinal)
            || lower.Contains("unauthorized", StringComparison.Ordinal))
            return "access-denied";
        if (lower.Contains("semanticerror", StringComparison.Ordinal)
            || lower.Contains("badargumenterror", StringComparison.Ordinal))
            return "query-rejected";
        if (lower.Contains("resourcenotfound", StringComparison.Ordinal)
            || lower.Contains("entitynotfound", StringComparison.Ordinal))
            return "resource-missing";
        if (lower.Contains("aadsts", StringComparison.Ordinal)
            || lower.Contains("could not retrieve access token", StringComparison.Ordinal))
            return "token-read-failed";
        if (lower.Contains("certificate verify failed", StringComparison.Ordinal)
            || lower.Contains("sslcertverificationerror", StringComparison.Ordinal))
            return "tls-read-failed";
        if (lower.Contains("connection reset", StringComparison.Ordinal)
            || lower.Contains("name resolution", StringComparison.Ordinal)
            || lower.Contains("max retries exceeded", StringComparison.Ordinal)
            || lower.Contains("readtimeout", StringComparison.Ordinal))
            return "transport-read-failed";
        if (lower.Contains("serviceunavailable", StringComparison.Ordinal)
            || lower.Contains("service unavailable", StringComparison.Ordinal)
            || lower.Contains("gatewaytimeout", StringComparison.Ordinal)
            || lower.Contains("gateway timeout", StringComparison.Ordinal)
            || lower.Contains("too many requests", StringComparison.Ordinal))
            return "service-read-failed";
        if (lower.Contains("badrequest", StringComparison.Ordinal)
            || lower.Contains("bad request", StringComparison.Ordinal))
            return "query-rejected";
        return "read-failed";
    }

    private static async Task VerifyReadOnlyClient(long id, string token)
    {
        string root = Required("GITHUB_WORKSPACE");
        ProcessStartInfo start = new("python")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(root, "scripts", "read-only-deployment.py"));
        start.ArgumentList.Add("--require-fixture");
        start.ArgumentList.Add("--report");
        start.ArgumentList.Add(Path.Combine(root, "artifacts", "deployed", "read-only.json"));
        start.Environment["READONLY_API_URL"] = Required("TEST_API_URL");
        start.Environment["READONLY_EXPECTED_COMMIT"] = Required("TEST_EXPECTED_COMMIT");
        start.Environment["READONLY_INVOICE_BILLER_ID"] = biller.ToString();
        start.Environment["READONLY_INVOICE_ID"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["READONLY_INVOICE_TOKEN"] = token;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the read-only integration client.");
        await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, "The production read-only client failed against test; inspect the read-only report artifact.");
    }

    private static async Task EnsureReferenceInvoice()
    {
        string? configuredBiller = Environment.GetEnvironmentVariable("TEST_INVOICE_BILLER");
        string? configuredID = Environment.GetEnvironmentVariable("TEST_INVOICE_ID");
        if (!string.IsNullOrWhiteSpace(configuredBiller) || !string.IsNullOrWhiteSpace(configuredID))
        {
            referenceBiller = Guid.Parse(Required("TEST_INVOICE_BILLER"));
            referenceInvoice = long.Parse(Required("TEST_INVOICE_ID"), System.Globalization.CultureInfo.InvariantCulture);
            _ = await Read(referenceInvoice, referenceBiller);
            configuredReferenceBiller = referenceBiller;
        }
        else
        {
            TableEntity? reference = null;
            await foreach (TableEntity row in tables.GetTableClient(nameof(Invoice)).QueryAsync<TableEntity>(
                TableClient.CreateQueryFilter($"Terms eq {ReferenceTerms}"), maxPerPage: 1))
            {
                reference = row;
                break;
            }
            if (reference != null)
            {
                referenceBiller = Guid.Parse(reference.PartitionKey);
                referenceInvoice = long.Parse(reference.RowKey, System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                // Reuse a real test biller when an existing invoice identifies one. Only test data is read.
                Guid owner = biller;
                Guid group = tenant;
                await foreach (TableEntity existing in tables.GetTableClient(nameof(Invoice)).QueryAsync<TableEntity>(maxPerPage: 1))
                {
                    if (Guid.TryParse(existing.PartitionKey, out Guid candidate) && existing.GetGuid(nameof(Invoice.Tenant)) is Guid existingGroup)
                    {
                        owner = candidate;
                        group = existingGroup;
                        break;
                    }
                }
                referenceBiller = owner;
                referenceInvoice = await SeedInvoice(owner, group, Required("TEST_NOTIFICATION_RECIPIENT"));
                IssueInvoiceRequest request = Request(referenceInvoice);
                request.BillerID = owner;
                request.Tenant = group;
                request.Terms = ReferenceTerms;
                await IssueReferenceInvoice(request);
            }
        }
        string path = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory(), "artifacts", "deployed", "test-invoice-fixture.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            biller = referenceBiller,
            invoice = referenceInvoice
        }));
        // IDs are synthetic test-fixture metadata. Never print recipient addresses or link tokens.
        Console.WriteLine($"Persistent test fixture: TEST_INVOICE_BILLER={referenceBiller}; TEST_INVOICE_ID={referenceInvoice}");
    }

    private static async Task IssueReferenceInvoice(IssueInvoiceRequest request)
    {
        try
        {
            using HttpResponseMessage response = await Post(request, Token(request.BillerID, request.Tenant));
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("The persistent test invoice could not be issued.", null, response.StatusCode);
            invoices.Remove((request.BillerID, request.InvoiceID));
        }
        catch (Exception issuanceError)
        {
            // Initialize can fail before framework ClassCleanup runs. Clean this acknowledged seed here.
            try
            {
                await DeleteOwnedInvoice(request.BillerID, request.InvoiceID);
                invoices.Remove((request.BillerID, request.InvoiceID));
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Reference issuance and its owned-fixture cleanup failed.", issuanceError, cleanupError);
            }
            throw;
        }
    }

    private static async Task DeleteOwnedInvoice(Guid owningBiller, long id)
    {
        // Every caller already proved this is its owned acknowledged fixture.
        RememberSyntheticCleanup(owningBiller,id,null,null,"shared-owned-cleanup",true);
        await RequireRetainedTestReleaseAsync();
        await InvoiceDeliveryFixture.RemoveAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
            Invoice.BuildPartitionKey(owningBiller), Invoice.BuildRowKey(id),
            notificationFixtures.Contains((owningBiller, id)), receiptConsumerIndexed,
            condition => Eventually(condition, "The owned notification did not record both expected provider facts before cleanup."),
            () => DeleteOwnedInvoiceRows(owningBiller, id), RequireRetainedTestReleaseAsync);
        ForgetSyntheticCleanup(owningBiller,id,null,null,"shared-owned-cleanup");
    }

    private static async Task DeleteOwnedInvoiceRows(Guid owningBiller, long id)
    {
        await RequireRetainedTestReleaseAsync();
        TableEntity owned = await Read(id, owningBiller);
        Assert.IsTrue(owned.GetGuid(nameof(Invoice.Billee)) == billee, "Refusing to delete an unrelated invoice.");
        // A restored fixture may have obtained a reservation while being
        // prepared, including a historical-adoption reservation. Capture only
        // the exact verified TEST-owned claim before deleting any fixture row.
        Guid ownerGroup = owned.GetGuid(nameof(Invoice.Tenant)) ?? Guid.Empty;
        TableEntity? admissionClaim = restoredAdmission ? await ReadOwnedAdmissionClaim(
            owningBiller, ownerGroup, id, owned.GetString("McpIssueOperation") ?? "") : null;
        bool ownsScopedFixture = scopedItemFixtures.Contains((owningBiller, id));
        bool scoped = InvoiceCheckpoint.HasBillerScopedItems(owned);
        Assert.IsTrue(ownsScopedFixture || !scoped,
            "Refusing to remove an invoice with unclaimed scoped items.");
        Assert.IsTrue(!scoped || InvoiceCheckpoint.ReadEvidence(owned).Preparation != InvoicePreparationStage.Preparing,
            "Scoped fixture preparation must resolve before cleanup.");
        await InvoicePaymentFixture.RemoveAsync(tables.GetTableClient(InvoicePaymentFixture.PaymentsTable),
            tables.GetTableClient(InvoicePaymentFixture.PostingsTable), tables.GetTableClient(InvoicePaymentIndexFixture.Table),
            owned, owningBiller, id, billee, () => InvoiceHistoryFixture.RemoveAsync(tables.GetTableClient(InvoiceHistoryFixture.RevisionsTable),
            tables.GetTableClient(InvoiceHistoryFixture.PartsTable), owned, owningBiller, id, billee, async () =>
            {
                TableClient items = tables.GetTableClient(nameof(InvoiceItem));
                List<(TableClient Table, TableEntity Row)> ownedItems = [];
                await foreach (TableEntity item in items.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {InvoiceItem.BuildPartitionKey(id)}")))
                {
                    Assert.AreEqual(itemSubject, item.GetString(nameof(InvoiceItem.Subject)), "Refusing to delete an unrelated item.");
                    ownedItems.Add((items, item));
                }
                if (ownsScopedFixture)
                {
                    TableClient scoped = tables.GetTableClient(nameof(BillerInvoiceItem));
                    string partition = BillerInvoiceItem.BuildPartitionKey(owningBiller, id);
                    await foreach (TableEntity item in scoped.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {partition}")))
                    {
                        Assert.IsTrue(item.PartitionKey == partition && item.RowKey == InvoiceItem.BuildRowKey(1)
                            && item.GetString(nameof(InvoiceItem.Subject)) == itemSubject
                            && item.ETag != ETag.All && !String.IsNullOrWhiteSpace(item.ETag.ToString()),
                            "Refusing to delete an unrelated scoped fixture item.");
                        ownedItems.Add((scoped, item));
                    }
                }
                await RequireUnsharedFixtureParent(owningBiller, id, owned.ETag);
                await RequireRetainedTestReleaseAsync();
                Response removed = await tables.GetTableClient(nameof(Invoice)).DeleteEntityAsync(owned.PartitionKey, owned.RowKey, owned.ETag);
                Assert.AreEqual((int)HttpStatusCode.NoContent, removed.Status, "Fixture cleanup requires an acknowledged parent removal.");
                foreach ((TableClient table, TableEntity item) in ownedItems)
                {
                    await RequireRetainedTestReleaseAsync();
                    await table.DeleteEntityAsync(item.PartitionKey, item.RowKey, item.ETag);
                    ForgetRawCleanup(table.Name,item.PartitionKey,item.RowKey,"readonly-probe");
                }
            }, verifyRelease: RequireRetainedTestReleaseAsync), verifyRelease: RequireRetainedTestReleaseAsync);
        if (admissionClaim != null)
            await VerifyRetainedAdmissionClaim(admissionClaim, owningBiller, ownerGroup, id);
    }

    private static async Task<long> SeedInvoice(Guid? issuer = null, Guid? group = null, string? recipient = null,
        long? invoiceID = null, bool legacyFrozen = false, Action<Invoice, IReadOnlyList<InvoiceItem>>? configure = null)
    {
        long id = invoiceID ?? Invoice.ParseID(DateTimeOffset.UtcNow.AddMilliseconds(invoices.Count));
        await foreach (TableEntity _ in tables.GetTableClient(nameof(InvoiceItem)).QueryAsync<TableEntity>(
            TableClient.CreateQueryFilter($"PartitionKey eq {InvoiceItem.BuildPartitionKey(id)}"), maxPerPage: 1))
        {
            Assert.Fail("Generated invoice ID collides with existing items; refusing to modify them.");
        }
        Guid owningBiller = issuer ?? biller;
        await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
            Invoice.BuildPartitionKey(owningBiller), Invoice.BuildRowKey(id));
        Invoice invoice = Invoice.BuildNew(id, new Biller
        {
            PartitionKey = group ?? tenant,
            RowKey = owningBiller,
            BusinessName = "Synthetic CI biller",
            TaxRatePercentile = 1500,
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland"
        }, BuildFixtureBillee(owningBiller, recipient));
        InvoiceItem[] lines = legacyFrozen ? Request(id).InvoiceItems.ToArray() : [];
        if (legacyFrozen)
        {
            // An explicitly pre-history snapshot, fully arranged before any HTTP
            // mutation. Never change the state of an existing history-linked row.
            invoice.IssuanceState = "frozen-v1";
            invoice.Token = Guid.NewGuid().ToString("N");
            invoice.Terms = Request(id).Terms;
            foreach (InvoiceItem line in lines)
                line.LineTotalCents = line.FigureLineTotalCents();
            invoice.GrandTotalCents = invoice.FigureGrandTotalCents(lines);
        }
        configure?.Invoke(invoice, lines);
        // Generated fixtures must check the shared parent key before creation.
        // Keep the explicit-ID probe on the storage client's conditional create.
        if (!invoiceID.HasValue)
        {
            await RequireUnsharedFixtureParent(owningBiller, id, observedVersion: null);
            await RequireNoAdmissionClaim(id);
        }
        // The deliberate duplicate-create test uses an already acknowledged
        // fixture. For a fresh coordinate, retain the attempt before transport.
        bool alreadyOwned = invoices.Contains((owningBiller,id));
        await AdmitSyntheticCreateAsync(RequireRetainedTestReleaseAsync,
            () => { if (!alreadyOwned) RememberSyntheticCleanup(owningBiller,id,null,null,"invoice-create",false); },
            () => services.GetRequiredService<IRepository<Invoice>>().CreateAsync([invoice]),
            () =>
            {
                // A rejected or uncertain creation must never enter cleanup.
                invoices.Add((owningBiller,id));
                ForgetSyntheticCleanup(owningBiller,id,null,null,"invoice-create");
            });
        if (legacyFrozen)
        {
            await RequireRetainedTestReleaseAsync();
            await services.GetRequiredService<IRepository<InvoiceItem>>().CreateAsync(lines);
        }
        return id;
    }

    private static Billee BuildFixtureBillee(Guid? issuer = null, string? recipient = null) => new() { Biller = issuer ?? biller, ID = billee, Name = "Synthetic CI customer", Email = recipient ?? "unused@example.invalid", Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland" };
    private static IssueInvoiceRequest Request(long id) => new()
    {
        Tenant = tenant,
        BillerID = biller,
        BilleeID = billee,
        InvoiceID = id,
        Terms = "<script>literal</script>",
        InvoiceItems = [new InvoiceItem { Invoice = Invoice.ParseID(id), ID = 1, Subject = itemSubject, UnitPriceCents = 10000, Quantity = 1, UnitPriceCurrency = "NZD", LineTotalCurrency = "NZD" }]
    };
    private static async Task<TableEntity> Read(long id, Guid? issuer = null) => (await tables.GetTableClient(nameof(Invoice)).GetEntityAsync<TableEntity>(Invoice.BuildPartitionKey(issuer ?? biller), Invoice.BuildRowKey(id))).Value;
    private static async Task<HttpResponseMessage> Post(IssueInvoiceRequest request, string? token)
    {
        await RequireRetainedTestReleaseAsync();
        using HttpRequestMessage message = new(HttpMethod.Post, "/invoices")
        {
            Content = new StringContent(JsonMarshaller.Marshall(request), Encoding.UTF8, "application/json")
        };
        if (token != null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(message);
    }
    private static string Token(Guid user, Guid group, params string[] roles)
    {
        ClaimsIdentity identity = new([new Claim(ClaimTypes.Sid, user.ToString()), new Claim(ClaimTypes.GroupSid, group.ToString())]);
        foreach (string role in roles)
            identity.AddClaim(new Claim(ClaimTypes.Role, role));
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Required("TEST_TOKEN_ISSUER"),
            Audience = Required("TEST_TOKEN_AUDIENCE"),
            Expires = DateTime.UtcNow.AddMinutes(10),
            Subject = identity,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Required("TEST_SIGNING_KEY"))), SecurityAlgorithms.HmacSha256)
        });
    }
    private static string Required(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : throw new InvalidOperationException($"Required deployment test setting is missing: {key}");
    private static async Task Eventually(Func<Task<bool>> condition, string failure)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMinutes(3);
        do
        {
            if (await condition())
                return;
            await Task.Delay(TimeSpan.FromSeconds(2));
        } while (DateTimeOffset.UtcNow < deadline);
        Assert.Fail(failure);
    }
    private sealed class TableFactory(TableServiceClient client) : IAzureTableClientFactory
    {
        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table, string? partition = null, CancellationToken cancellationToken = default)
        {
            if (table is not (nameof(Invoice) or nameof(InvoiceItem) or nameof(Billee) or nameof(InvoiceDraft)
                or InvoiceHistoryFixture.RevisionsTable or InvoiceHistoryFixture.PartsTable))
                throw new InvalidOperationException("Unexpected test table.");
            return Task.FromResult(client);
        }
    }
}
