using System.Security.Claims;
using System.Security.Cryptography;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Invoicing.Server;
using Niobium.Messaging;
using Niobium.Notification;
using Niobium.Profile;
using Niobium.Invoicing.Testing;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Payments;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class StorageFlowTests
{
    private static IHost? host;
    private static TableServiceClient? tableService;
    // Retain the complete unique suffix within the Table Storage name limit.
    private static readonly string prefix = "Inv" + Guid.NewGuid().ToString("N");
    private static readonly string[] IntegrationTables =
    [
        nameof(Invoice), nameof(InvoiceItem), nameof(BillerInvoiceItem), nameof(Billee), nameof(BilleeDisablement), nameof(InvoiceDraft), nameof(InvoiceIssueOperation),
        InvoiceHistoryFixture.RevisionsTable, InvoiceHistoryFixture.PartsTable,
        nameof(InvoicePayment), nameof(InvoicePaymentPosting), nameof(InvoicePaymentIndex), InvoiceDeliveryFixture.Table,
        nameof(OAuthTransaction), nameof(BillerHome), InvoiceVisualLinkTableStore.Table, "Role", "RoleProvisioningOperation",
        LegacyInventoryParents, LegacyInventoryLines,
    ];
    private static readonly Dictionary<(Guid, Guid), Biller> profiles = [];
    private static readonly List<MessagingEntry<NotifyCommand>> messages = [];
    // Published Azurite development account key. This is an emulator fixture, never a cloud credential.
    private const string EmulatorKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    [ClassInitialize]
    public static async Task Initialize(TestContext _)
    {
        string? endpoint = Environment.GetEnvironmentVariable("NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return;
        }
        Uri uri = new(endpoint);
        Assert.IsTrue(uri.IsLoopback && uri.Scheme == "http" && string.IsNullOrEmpty(uri.Query), "This suite only permits a task-local emulator.");
        TableClientOptions options = new();
        options.Retry.MaxRetries = 0;
        tableService = new TableServiceClient(uri, new TableSharedKeyCredential("devstoreaccount1", EmulatorKey), options);
        foreach (string table in IntegrationTables)
        {
            await tableService.CreateTableAsync(prefix + table);
        }

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BillingOptions:InvoiceTokenSecretSalt"] = "synthetic-integration-test-secret",
            ["BillingOptions:GetInvoiceEndpoint"] = "https://invoice.example.invalid",
            ["AZURE_FUNCTIONS_ENVIRONMENT"] = "Production",
            ["SERVICE_NAME"] = "Niobium.Invoicing.Integration.Tests"
        });
        builder.AddInvoicing();
        TableServiceClient scopedClient = new PrefixedTableService(uri, new TableSharedKeyCredential("devstoreaccount1", EmulatorKey), options);
        builder.Services.Replace(ServiceDescriptor.Singleton<IAzureTableClientFactory>(new LocalFactory(scopedClient)));
        // Historical binaries retained their native failure contract. Execute
        // their copied prior-version domain with a separate legacy adapter,
        // while the actual current service and its tests use semantic failures.
        LocalFactory legacyFactory = new(scopedClient, semantic: false);
        RegisterLegacy(typeof(Legacy.Invoice));
        RegisterLegacy(typeof(LegacyLifecycleV1.Invoice));
        RegisterLegacy(typeof(LegacyLifecycleV2.Invoice));
        RegisterLegacy(typeof(LegacyLifecycleV2.History.InvoiceRevision));
        RegisterLegacy(typeof(LegacyLifecycleV2.History.InvoiceRevisionPart));
        void RegisterLegacy(Type model)
        {
            // Historical model constructors predate the current C# required
            // members annotation, just as the open generic runtime DI path did.
            Type abstraction = typeof(IRepository<>).MakeGenericType(model);
            Type implementation = typeof(CloudTableRepository<>).MakeGenericType(model);
            builder.Services.AddTransient(abstraction,
                provider => ActivatorUtilities.CreateInstance(provider, implementation, legacyFactory));
        }
        Mock<IProfileService<Biller>> profile = new(MockBehavior.Strict);
        profile.Setup(p => p.RetrieveAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid tenant, Guid biller, bool _, CancellationToken cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested();
                return profiles.GetValueOrDefault((tenant, biller));
            });
        builder.Services.Replace(ServiceDescriptor.Singleton(profile.Object));
        Mock<IMessagingBroker<NotifyCommand>> broker = new(MockBehavior.Strict);
        broker.Setup(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<MessagingEntry<NotifyCommand>>, CancellationToken>((entries, token) => { token.ThrowIfCancellationRequested(); messages.AddRange(entries); })
            .Returns(Task.CompletedTask);
        builder.Services.Replace(ServiceDescriptor.Singleton(broker.Object));
        host = builder.Build();
    }

    [ClassCleanup]
    public static async Task Cleanup()
    {
        host?.Dispose();
        if (tableService != null)
        {
            foreach (string table in IntegrationTables)
            {
                await tableService.DeleteTableAsync(prefix + table);
            }
        }
    }

    [TestInitialize]
    public void RequireOptIn()
    {
        if (host == null)
        {
            Assert.Inconclusive("Set NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT to an isolated local Azurite endpoint.");
        }
        messages.Clear();
    }

    [TestMethod]
    public async Task Real_registration_and_storage_support_create_edit_and_stale_ETag_rejection()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        IRepository<Invoice> repo = host.Services.GetRequiredService<IRepository<Invoice>>();
        Invoice before = (await repo.RetrieveAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(before.ETag));
        Assert.AreEqual(InvoicePreparationStage.Ready, before.GetPreparationStage());
        Assert.AreEqual(11500, before.GrandTotalCents);
        request.InvoiceItems[0].Quantity = 2;
        await host.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        Invoice after = (await repo.RetrieveAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        Assert.AreEqual(23000, after.GrandTotalCents);
        Assert.AreNotEqual(before.ETag, after.ETag);
        RepositoryFailureException conflict = await Assert.ThrowsAsync<RepositoryFailureException>(() => repo.UpdateAsync([before]));
        Assert.AreEqual(RepositoryFailureKind.StaleVersion, conflict.Kind);
        Assert.AreEqual(RepositoryWriteOutcome.NotCommitted, conflict.WriteOutcome);
    }

    [TestMethod]
    public async Task Debug_view_reads_real_draft_storage_without_writes_and_draft_remains_editable()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        IRepository<Invoice> repo = host.Services.GetRequiredService<IRepository<Invoice>>();
        IRepository<InvoiceItem> itemRepo = host.Services.GetRequiredService<IRepository<InvoiceItem>>();
        Invoice before = (await repo.RetrieveAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        InvoiceItem[] itemsBefore = await itemRepo.GetAsync(InvoiceItem.BuildPartitionKey(request.InvoiceID)).ToArrayAsync();
        HTMLFlow flow = host.Services.GetRequiredService<HTMLFlow>();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        Microsoft.AspNetCore.Mvc.ContentResult response = (Microsoft.AspNetCore.Mvc.ContentResult)await new DebugInvoice(flow)
            .Run(context.Request, request.BillerID, request.InvoiceID, CancellationToken.None);
        Assert.AreEqual(200, response.StatusCode);
        StringAssert.Contains(response.Content!, "Synthetic billee");
        StringAssert.Contains(response.Content!, "Synthetic service");
        Invoice after = (await repo.RetrieveAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        InvoiceItem[] itemsAfter = await itemRepo.GetAsync(InvoiceItem.BuildPartitionKey(request.InvoiceID)).ToArrayAsync();
        Assert.AreEqual(before.ETag, after.ETag);
        CollectionAssert.AreEqual(itemsBefore.Select(i => i.ETag).ToArray(), itemsAfter.Select(i => i.ETag).ToArray());
        Assert.IsNull(after.Token);
        Assert.IsNull(after.Delivered);
        Assert.AreEqual(InvoicePreparationStage.Ready, after.GetPreparationStage());
        Assert.HasCount(0, messages);
        ApplicationException denied = await Assert.ThrowsAsync<ApplicationException>(() =>
            flow.RunAsync(request.BillerID, request.InvoiceID, "synthetic-token", CancellationToken.None));
        Assert.AreEqual(403, denied.ErrorCode);
        request.InvoiceItems[0].Quantity = 2;
        await host.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        Assert.AreEqual(23000, (await repo.RetrieveAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!.GrandTotalCents);
        Assert.HasCount(0, messages);
    }

    [TestMethod]
    public async Task Frozen_replay_reuses_real_stored_token_and_message_and_renders_public_invoice()
    {
        IssueInvoiceRequest request = await NewRequest();
        request.NotifyBillee = true;
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        await host.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        Assert.HasCount(2, messages);
        Assert.AreEqual(messages[0].ID, messages[1].ID);
        Assert.AreEqual(JsonMarshaller.Marshall(messages[0].Value!), JsonMarshaller.Marshall(messages[1].Value!));
        Invoice stored = (await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        Assert.AreEqual(InvoicePreparationStage.Frozen, stored.GetPreparationStage());
        Assert.IsNotNull(stored.Delivered);
        string html = await host.Services.GetRequiredService<HTMLFlow>().RunAsync(request.BillerID, request.InvoiceID, stored.Token!, CancellationToken.None);
        StringAssert.Contains(html, "Synthetic billee");
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        Microsoft.AspNetCore.Mvc.ContentResult response = (Microsoft.AspNetCore.Mvc.ContentResult)await new GetHTMLInvoice(
            host.Services.GetRequiredService<HTMLFlow>()).Run(context.Request,
                request.BillerID, request.InvoiceID, stored.Token!, CancellationToken.None);
        Assert.AreEqual(200, response.StatusCode);
        Assert.AreEqual("text/html", response.ContentType);
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.AreEqual("no-referrer", context.Response.Headers["Referrer-Policy"].ToString());
        Assert.AreEqual(html, response.Content);
        ApplicationException denied = await Assert.ThrowsAsync<ApplicationException>(() => host.Services.GetRequiredService<HTMLFlow>()
            .RunAsync(request.BillerID, request.InvoiceID, "wrong-synthetic-token", CancellationToken.None));
        Assert.AreEqual(403, denied.ErrorCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Managed_notification_replays_until_the_biller_replaces_the_frozen_link(bool scopedItems)
    {
        IssueInvoiceRequest request = await NewRequest();
        request.NotifyBillee = true;
        await RunWithManagedRecipientLinks(request.BillerID, async () =>
        {
            IssueFlow issue = host!.Services.GetRequiredService<IssueFlow>();
            if (scopedItems)
                await RunWithScopedPilot("test", () => issue.RunAsync(request, null, CancellationToken.None));
            else
                await issue.RunAsync(request, null, CancellationToken.None);
            TableClient invoices = tableService!.GetTableClient(prefix + nameof(Invoice));
            TableEntity saved = (await invoices.GetEntityAsync<TableEntity>(
                Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID))).Value;
            Assert.AreEqual(scopedItems, InvoiceCheckpoint.HasBillerScopedItems(saved));
            InvoiceLifecycleSnapshot checkpoint = InvoiceCheckpoint.ReadEvidence(saved);
            Assert.AreEqual(7, checkpoint.Version);
            Assert.AreEqual(PreparationCheckpoint.Frozen, InvoiceCheckpoint.ReadActive(saved));
            Assert.IsNotNull(checkpoint.FrozenRecipientLink);
            Assert.AreEqual(checkpoint.FrozenRecipientLink, checkpoint.RecipientLink);
            Assert.AreEqual(checkpoint.FrozenRecipientLink.IssuedAt.AddDays(90), checkpoint.FrozenRecipientLink.ExpiresAt);
            Assert.IsFalse(saved.ContainsKey(nameof(Invoice.Token)));
            Guid? history = InvoiceCheckpoint.ReadHistoryReference(saved);
            Assert.IsNotNull(history);
            TableClient revisions = tableService.GetTableClient(prefix + InvoiceHistoryFixture.RevisionsTable);
            TableEntity revision = (await revisions.GetEntityAsync<TableEntity>(saved.PartitionKey, history.Value.ToString("D"))).Value;
            Assert.AreEqual(6, revision.GetInt32("Version"));

            string original = JsonMarshaller.Marshall(messages.Single().Value!);
            Uri endpoint = new(messages[0].Value!.Parameters["INVOICE_URL"].ToString()!);
            string token = QueryHelpers.ParseQuery(endpoint.Query)["token"].ToString();
            string html = await host.Services.GetRequiredService<HTMLFlow>().RunAsync(
                request.BillerID, request.InvoiceID, token, CancellationToken.None);
            StringAssert.Contains(html, "Synthetic billee");
            await issue.RunAsync(request, null, CancellationToken.None);
            Assert.HasCount(2, messages);
            Assert.IsTrue(original == JsonMarshaller.Marshall(messages[1].Value!),
                "An eligible replay must preserve the frozen notification payload.");

            InvoiceLifecycleFunctions handler = new(host.Services.GetRequiredService<InvoiceLifecycleFlow>());
            DefaultHttpContext context = new();
            context.User = await HttpBoundaryTests.Parser().ParseAsync(HttpBoundaryTests.Token(
                [new Claim(ClaimTypes.Sid, request.BillerID.ToString()), new Claim(ClaimTypes.GroupSid, request.Tenant.ToString())]));
            ChangeInvoiceRecipientLinkRequest replace = new()
            {
                Operation = Guid.NewGuid(),
                ExpectedGeneration = checkpoint.FrozenRecipientLink.Generation,
                Reason = "Synthetic replacement after the managed invoice was issued"
            };
            IActionResult changed = await handler.ReplaceInvoiceRecipientLink(context.Request,
                request.BillerID, request.InvoiceID, replace, default);
            Assert.IsInstanceOfType<OkObjectResult>(changed);
            InvoiceRecipientLinkResult replacement = (InvoiceRecipientLinkResult)((OkObjectResult)changed).Value!;
            Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.IsNotNull(replacement.Url);
            Assert.AreEqual(replacement.Link.IssuedAt.AddDays(90), replacement.Link.ExpiresAt);

            HTMLFlow viewer = host.Services.GetRequiredService<HTMLFlow>();
            string newToken = QueryHelpers.ParseQuery(new Uri(replacement.Url).Query)["token"].ToString();
            StringAssert.Contains(await viewer.RunAsync(request.BillerID, request.InvoiceID, newToken, default), "Synthetic billee");
            ApplicationException denied = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
                viewer.RunAsync(request.BillerID, request.InvoiceID, token, default));
            Assert.AreEqual(403, denied.ErrorCode);
            await issue.RunAsync(request, null, CancellationToken.None);
            Assert.HasCount(2, messages);
            TableEntity replaced = (await invoices.GetEntityAsync<TableEntity>(saved.PartitionKey, saved.RowKey)).Value;
            Assert.AreEqual(scopedItems, InvoiceCheckpoint.HasBillerScopedItems(replaced));
            InvoiceLifecycleSnapshot replacedCheckpoint = InvoiceCheckpoint.ReadEvidence(replaced);
            Assert.AreEqual(checkpoint.FrozenRecipientLink, replacedCheckpoint.FrozenRecipientLink);
            Assert.AreEqual(replacement.Link.Generation, replacedCheckpoint.RecipientLink!.Generation);
        });
    }

    private static async Task RunWithManagedRecipientLinks(Guid biller, Func<Task> run)
    {
        BillingOptions options = host!.Services.GetRequiredService<IOptions<BillingOptions>>().Value;
        bool enabled = options.ManagedRecipientLinksEnabled;
        Guid[] allowlist = options.ManagedRecipientLinkBillerAllowlist;
        Dictionary<int, string> keys = options.RecipientLinkSigningSecrets;
        try
        {
            options.ManagedRecipientLinksEnabled = true;
            options.ManagedRecipientLinkBillerAllowlist = [biller];
            options.RecipientLinkSigningSecrets = new(keys)
            {
                [options.RecipientLinkKeyVersion] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            };
            await run();
        }
        finally
        {
            options.ManagedRecipientLinksEnabled = enabled;
            options.ManagedRecipientLinkBillerAllowlist = allowlist;
            options.RecipientLinkSigningSecrets = keys;
        }
    }

    [TestMethod]
    public async Task Public_view_authorizes_against_the_current_saved_link()
    {
        IssueInvoiceRequest request = await NewRequest();
        request.NotifyBillee = true;
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        IRepository<Invoice> invoices = host.Services.GetRequiredService<IRepository<Invoice>>();
        Invoice saved = (await invoices.RetrieveAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        string originalToken = saved.Token!;
        HTMLFlow viewer = host.Services.GetRequiredService<HTMLFlow>();
        string original = await viewer.RunAsync(request.BillerID, request.InvoiceID, originalToken, CancellationToken.None);

        // Change only the fixture row to exercise the public read boundary on the same viewer.
        const string replacementToken = "synthetic-replacement-token";
        saved.Token = replacementToken;
        await invoices.UpdateAsync([saved], preconditionCheck: true, cancellationToken: CancellationToken.None);

        ApplicationException denied = await Assert.ThrowsAsync<ApplicationException>(() =>
            viewer.RunAsync(request.BillerID, request.InvoiceID, originalToken, CancellationToken.None));
        Assert.AreEqual(403, denied.ErrorCode);
        string replacement = await viewer.RunAsync(request.BillerID, request.InvoiceID, replacementToken, CancellationToken.None);
        Assert.AreEqual(original, replacement);

        Invoice updated = (await invoices.RetrieveAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        await invoices.DeleteAsync([updated], cancellationToken: CancellationToken.None);
        ApplicationException missing = await Assert.ThrowsAsync<ApplicationException>(() =>
            viewer.RunAsync(request.BillerID, request.InvoiceID, replacementToken, CancellationToken.None));
        Assert.AreEqual(404, missing.ErrorCode);
    }

    [TestMethod]
    public async Task Competing_preparations_from_the_same_version_have_one_winner()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        IDomainRepository<InvoiceDomain, Invoice> domains = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain first = await domains.GetAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID), forceLoad: true);
        _ = await first.GetEntityAsync();
        InvoiceDomain second = await domains.GetAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID), forceLoad: true);
        _ = await second.GetEntityAsync();
        InvoiceItem[] items = await host.Services.GetRequiredService<IRepository<InvoiceItem>>().GetAsync(InvoiceItem.BuildPartitionKey(request.InvoiceID)).ToArrayAsync();
        request.Terms = "Changed content";
        Assert.IsTrue(await first.UpdateAsync(request, items, CancellationToken.None));
        ApplicationException conflict = await Assert.ThrowsAsync<ApplicationException>(() => second.UpdateAsync(request, items, CancellationToken.None));
        Assert.AreEqual(409, conflict.ErrorCode);
        // No worker is left running in this test; release our own acknowledged claim for cleanup.
        await first.FailPreparationAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task Exact_retry_repairs_a_known_partial_item_preparation_before_notification()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        IDomainRepository<InvoiceDomain, Invoice> domains = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain domain = await domains.GetAsync(Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID), forceLoad: true);
        IRepository<InvoiceItem> itemRepo = host.Services.GetRequiredService<IRepository<InvoiceItem>>();
        InvoiceItem[] oldItems = await itemRepo.GetAsync(InvoiceItem.BuildPartitionKey(request.InvoiceID)).ToArrayAsync();
        request.InvoiceItems.Add(new InvoiceItem
        {
            Invoice = Invoice.ParseID(request.InvoiceID),
            ID = 2,
            Subject = "Second synthetic service",
            UnitPriceCurrency = "NZD",
            LineTotalCurrency = "NZD",
            UnitPriceCents = 1000,
            Quantity = 1
        });
        Assert.IsTrue(await domain.UpdateAsync(request, oldItems, CancellationToken.None));
        await itemRepo.DeleteAsync(oldItems);
        await itemRepo.CreateAsync(request.InvoiceItems.Take(1));
        // All writes above have acknowledged results. Model the recoverable checkpoint after a
        // definitive later-batch rejection; uncertain remote writes must never be released this way.
        await domain.FailPreparationAsync(CancellationToken.None);
        Assert.HasCount(0, messages);
        request.NotifyBillee = true;
        await host.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, CancellationToken.None);
        InvoiceItem[] repaired = await itemRepo.GetAsync(InvoiceItem.BuildPartitionKey(request.InvoiceID)).ToArrayAsync();
        Assert.HasCount(2, repaired);
        Invoice stored = (await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        Assert.AreEqual(12650, stored.GrandTotalCents);
        Assert.AreEqual(InvoicePreparationStage.Frozen, stored.GetPreparationStage());
        Assert.HasCount(1, messages);
    }

    private static async Task<IssueInvoiceRequest> NewRequest(BillerAccount? account = null)
    {
        Guid tenant = account?.ApplicationId ?? Guid.NewGuid();
        Guid biller = account?.UserId ?? Guid.NewGuid();
        Guid billee = Guid.NewGuid();
        long id = Invoice.ParseID(DateTimeOffset.UtcNow);
        if (account == null)
            profiles[(tenant, biller)] = new Biller { PartitionKey = tenant, RowKey = biller, BusinessName = "Synthetic biller", Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland", TaxRatePercentile = 1500 };
        await host!.Services.GetRequiredService<IRepository<Billee>>().CreateAsync([new Billee
        {
            Biller = biller, ID = billee, Name = "Synthetic billee", Currency = "NZD", Culture = "en-NZ",
            TimeZone = "Pacific/Auckland", Email = "recipient@example.invalid"
        }]);
        return new IssueInvoiceRequest
        {
            Tenant = tenant,
            BillerID = biller,
            BilleeID = billee,
            InvoiceID = id,
            InvoiceItems = [new InvoiceItem { Invoice = Invoice.ParseID(id), ID = 1, Subject = "Synthetic service", UnitPriceCurrency = "NZD", LineTotalCurrency = "NZD", UnitPriceCents = 10000, Quantity = 1 }]
        };
    }

    private sealed class LocalFactory(TableServiceClient client, bool semantic = true) : IAzureTableClientFactory
    {
        public bool ReportSemanticFailures => semantic;
        // The test constructs both clients with SDK MaxRetries=0 above.
        public bool GuaranteesSingleAttemptWrites => semantic;

        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table, string? partition = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IntegrationTables.Contains(table, StringComparer.Ordinal))
            {
                throw new InvalidOperationException("Unexpected integration table.");
            }
            return Task.FromResult(client);
        }
    }

    private sealed class PrefixedTableService(Uri endpoint, TableSharedKeyCredential credential, TableClientOptions options)
        : TableServiceClient(endpoint, credential, options)
    {
        public override TableClient GetTableClient(string tableName) => base.GetTableClient(prefix + tableName);
    }
}
