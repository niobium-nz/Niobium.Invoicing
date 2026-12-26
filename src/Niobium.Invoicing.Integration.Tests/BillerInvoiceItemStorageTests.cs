using System.Globalization;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Invoicing.Testing;
using Niobium.Profile;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    [DataRow(long.MinValue)]
    [DataRow(long.MaxValue)]
    public async Task Biller_scoped_lines_keep_equal_invoice_and_line_ids_in_separate_partitions(long itemID)
    {
        IssueInvoiceRequest first = await NewRequest();
        IssueInvoiceRequest second = await NewRequest();
        long id = first.InvoiceID;
        IServiceProvider services = host!.Services;
        IRepository<Billee> billees = services.GetRequiredService<IRepository<Billee>>();
        Invoice firstInvoice = await InvoiceFor(first);
        Invoice secondInvoice = await InvoiceFor(second);

        InvoiceItem firstLine = first.InvoiceItems[0];
        firstLine.ID = itemID;
        InvoiceItem secondLine = second.InvoiceItems[0];
        secondLine.Invoice = firstInvoice.Created;
        secondLine.ID = itemID;
        secondLine.Quantity = 3;
        secondLine.LineTotalCents = checked(secondLine.UnitPriceCents * secondLine.Quantity);

        IRepository<InvoiceItem> legacy = services.GetRequiredService<IRepository<InvoiceItem>>();
        await legacy.CreateAsync([firstLine]);
        IRepository<BillerInvoiceItem> scoped = services.GetRequiredService<IRepository<BillerInvoiceItem>>();
        await scoped.CreateAsync([BillerInvoiceItem.ForInvoice(firstInvoice, firstLine),
            BillerInvoiceItem.ForInvoice(secondInvoice, secondLine)]);
        string firstPartition = BillerInvoiceItem.BuildPartitionKey(first.BillerID, id);
        string secondPartition = BillerInvoiceItem.BuildPartitionKey(second.BillerID, id);
        string itemKey = itemID.ToString(CultureInfo.InvariantCulture);
        string legacyPartition = InvoiceItem.BuildPartitionKey(id);
        TableClient table = tableService!.GetTableClient(prefix + nameof(BillerInvoiceItem));
        TableEntity firstRaw = (await table.GetEntityAsync<TableEntity>(firstPartition, itemKey)).Value;
        TableEntity secondRaw = (await table.GetEntityAsync<TableEntity>(secondPartition, itemKey)).Value;
        Assert.AreNotEqual(firstRaw.PartitionKey, secondRaw.PartitionKey);
        Assert.AreEqual(itemKey, firstRaw.RowKey);
        Assert.AreEqual(itemKey, secondRaw.RowKey);

        BillerInvoiceItem firstStored = (await scoped.RetrieveAsync(firstPartition, itemKey))!;
        BillerInvoiceItem secondStored = (await scoped.RetrieveAsync(secondPartition, itemKey))!;
        InvoiceItem restoredFirst = firstStored.ReadLine(firstInvoice);
        InvoiceItem restoredSecond = secondStored.ReadLine(secondInvoice);
        Assert.IsTrue(InvoiceRevision.MatchesLines([firstLine], [restoredFirst]));
        Assert.IsTrue(InvoiceRevision.MatchesLines([secondLine], [restoredSecond]));
        Assert.AreEqual(firstRaw.ETag.ToString(), restoredFirst.ETag);
        Assert.AreEqual(secondRaw.ETag.ToString(), restoredSecond.ETag);
        Assert.ThrowsExactly<ApplicationException>(() => firstStored.ReadLine(secondInvoice));
        Assert.ThrowsExactly<ApplicationException>(() => secondStored.ReadLine(firstInvoice));

        // Use the same open generic construction as the framework registration.
        Type legacyRepository = typeof(CloudTableRepository<>).MakeGenericType(typeof(InvoiceItem));
        IRepository<InvoiceItem> legacyReader = (IRepository<InvoiceItem>)ActivatorUtilities.CreateInstance(services, legacyRepository);
        legacyRepository.GetProperty(nameof(CloudTableRepository<BillerInvoiceItem>.TableName))!
            .SetValue(legacyReader, nameof(BillerInvoiceItem));
        await Assert.ThrowsExactlyAsync<FormatException>(() => legacyReader.RetrieveAsync(firstPartition, itemKey));

        InvoiceItem source = (await legacy.RetrieveAsync(legacyPartition, itemKey))!;
        Assert.IsTrue(InvoiceRevision.MatchesLines([source], [restoredFirst]));
        restoredFirst.Quantity = 2;
        restoredFirst.LineTotalCents = checked(restoredFirst.UnitPriceCents * restoredFirst.Quantity);
        await scoped.UpdateAsync([BillerInvoiceItem.ForInvoice(firstInvoice, restoredFirst)], preconditionCheck: true);
        InvoiceItem editedCopy = (await scoped.RetrieveAsync(firstPartition, itemKey))!.ReadLine(firstInvoice);
        InvoiceItem retainedSource = (await legacy.RetrieveAsync(legacyPartition, itemKey))!;
        Assert.IsTrue(InvoiceRevision.MatchesLines([restoredFirst], [editedCopy]));
        Assert.IsFalse(InvoiceRevision.MatchesLines([retainedSource], [editedCopy]));
        Assert.AreEqual(source.ETag, retainedSource.ETag);
        Assert.AreEqual(secondRaw.ETag, (await table.GetEntityAsync<TableEntity>(secondPartition, itemKey)).Value.ETag);

        async Task<Invoice> InvoiceFor(IssueInvoiceRequest request)
        {
            Biller owner = profiles[(request.Tenant, request.BillerID)];
            Billee billee = (await billees.RetrieveAsync(Billee.BuildPartitionKey(request.BillerID),
                Billee.BuildRowKey(request.BilleeID)))!;
            return Invoice.BuildNew(id, owner, billee);
        }
    }

    [TestMethod]
    public async Task Issue_edit_history_and_rendering_use_only_the_parent_selected_line_partition()
    {
        IssueInvoiceRequest legacy = await NewRequest();
        IssueInvoiceRequest scoped = await NewRequest();
        scoped.InvoiceID = legacy.InvoiceID;
        InvoiceItem proposed = scoped.InvoiceItems[0];
        proposed.Invoice = Invoice.ParseID(scoped.InvoiceID);
        proposed.Subject = "Scoped invoice line";
        IServiceProvider services = host!.Services;
        IssueFlow issue = services.GetRequiredService<IssueFlow>();
        await issue.RunAsync(legacy, null, default);
        IRepository<InvoiceItem> legacyLines = services.GetRequiredService<IRepository<InvoiceItem>>();
        string legacyPartition = InvoiceItem.BuildPartitionKey(legacy.InvoiceID);
        string lineKey = InvoiceItem.BuildRowKey(1);
        InvoiceItem source = (await legacyLines.RetrieveAsync(legacyPartition, lineKey))!;
        await CreateScopedInvoice(scoped);
        TableClient invoiceTable = tableService!.GetTableClient(prefix + nameof(Invoice));
        string owner = Invoice.BuildPartitionKey(scoped.BillerID);
        TableEntity before = (await invoiceTable.GetEntityAsync<TableEntity>(owner, legacyPartition)).Value;
        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            LifecycleV2Domain(owner, legacyPartition).UpdateAsync(scoped, [], default));
        Assert.AreEqual(InternalError.Conflict, rejected.ErrorCode);
        Assert.AreEqual(before.ETag, (await invoiceTable.GetEntityAsync<TableEntity>(owner, legacyPartition)).Value.ETag);
        await issue.RunAsync(scoped, null, default);

        proposed.Quantity = 3;
        scoped.NotifyBillee = true;
        await issue.RunAsync(scoped, null, default);
        await issue.RunAsync(scoped, null, default);
        Assert.HasCount(2, messages);
        Assert.AreEqual(messages[0].ID, messages[1].ID);
        string payload = JsonMarshaller.Marshall(messages[0].Value!);
        Assert.AreEqual(payload, JsonMarshaller.Marshall(messages[1].Value!));
        StringAssert.Contains(payload, proposed.Subject);
        Assert.IsFalse(payload.Contains(source.Subject, StringComparison.Ordinal));

        Invoice stored = (await services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(scoped.BillerID), Invoice.BuildRowKey(scoped.InvoiceID)))!;
        Assert.AreEqual(InvoiceItemLayout.BillerScoped, stored.GetItemLayout());
        Assert.AreEqual(InvoicePreparationStage.Frozen, stored.GetPreparationStage());
        InvoiceItem audited = (await History(stored))[0].Snapshot.Lines.Single();
        Assert.AreEqual(proposed.Subject, audited.Subject);
        Assert.AreEqual(3, audited.Quantity);
        string scopedPartition = BillerInvoiceItem.BuildPartitionKey(scoped.BillerID, scoped.InvoiceID);
        BillerInvoiceItem persisted = (await services.GetRequiredService<IRepository<BillerInvoiceItem>>()
            .RetrieveAsync(scopedPartition, lineKey))!;
        Assert.IsTrue(InvoiceRevision.MatchesLines([audited], [persisted.ReadLine(stored)]));
        InvoiceItem retained = (await legacyLines.RetrieveAsync(legacyPartition, lineKey))!;
        Assert.AreEqual(source.ETag, retained.ETag);
        Assert.IsTrue(InvoiceRevision.MatchesLines([source], [retained]));

        HTMLFlow view = services.GetRequiredService<HTMLFlow>();
        string debug = await view.RunForDebugAsync(scoped.BillerID, scoped.InvoiceID, default);
        StringAssert.Contains(debug, proposed.Subject);
        Assert.IsFalse(debug.Contains(source.Subject, StringComparison.Ordinal));
        Assert.AreEqual(debug, await view.RunAsync(scoped.BillerID, scoped.InvoiceID, stored.Token!, default));
        StringAssert.Contains(await view.RunForDebugAsync(legacy.BillerID, legacy.InvoiceID, default), source.Subject);
    }

    [TestMethod]
    public async Task New_pilot_invoice_uses_scoped_items_from_first_write_when_a_biller_shares_its_id()
    {
        IssueInvoiceRequest legacy = await NewRequest();
        IssueInvoiceRequest scoped = await NewRequest();
        scoped.InvoiceID = legacy.InvoiceID;
        scoped.InvoiceItems[0].Invoice = Invoice.ParseID(scoped.InvoiceID);
        scoped.InvoiceItems[0].Subject = "Pilot scoped line";
        IServiceProvider services = host!.Services;
        IssueFlow issue = services.GetRequiredService<IssueFlow>();
        await RunWithOrdinaryPlacement("test", false, () => issue.RunAsync(legacy, null, default));
        string invoiceKey = Invoice.BuildRowKey(legacy.InvoiceID);
        string lineKey = InvoiceItem.BuildRowKey(1);
        TableClient legacyLines = tableService!.GetTableClient(prefix + nameof(InvoiceItem));
        TableEntity first = (await legacyLines.GetEntityAsync<TableEntity>(invoiceKey, lineKey)).Value;

        await RunWithOrdinaryPlacement("prod", true, () => issue.RunAsync(scoped, null, default));

        IRepository<Invoice> invoices = services.GetRequiredService<IRepository<Invoice>>();
        Invoice saved = (await invoices.RetrieveAsync(Invoice.BuildPartitionKey(scoped.BillerID), invoiceKey))!;
        Assert.AreEqual(InvoiceItemLayout.BillerScoped, saved.GetItemLayout());
        Assert.AreEqual(InvoicePreparationStage.Ready, saved.GetPreparationStage());
        var history = await History(saved);
        Assert.HasCount(2, history);
        Assert.AreEqual(InvoiceChangeKind.PreparationStarted, history[1].Revision.ReadChange().Kind);
        Assert.AreEqual("Pilot scoped line", history[0].Snapshot.Lines.Single().Subject);
        TableClient pilot = tableService.GetTableClient(prefix + nameof(BillerInvoiceItem));
        TableEntity scopedLine = (await pilot.GetEntityAsync<TableEntity>(
            BillerInvoiceItem.BuildPartitionKey(scoped.BillerID, scoped.InvoiceID), lineKey)).Value;
        Assert.AreEqual("Pilot scoped line", scopedLine.GetString(nameof(InvoiceItem.Subject)));
        Assert.AreEqual(first.ETag, (await legacyLines.GetEntityAsync<TableEntity>(invoiceKey, lineKey)).Value.ETag);
    }

    [TestMethod]
    [DataRow("test", false)]
    [DataRow("test", true)]
    [DataRow("prod", false)]
    [DataRow("prod", true)]
    [DataRow("Development", false)]
    [DataRow("Development", true)]
    [DataRow(null, false)]
    [DataRow(null, true)]
    public async Task Ordinary_first_write_follows_configured_layout_not_environment(string? environment, bool useScoped)
    {
        IssueInvoiceRequest request = await NewRequest();
        IServiceProvider services = host!.Services;
        // This shared loopback fixture has no configured flag by default.
        Assert.IsFalse(services.GetRequiredService<IOptions<BillingOptions>>().Value.UseBillerScopedItemsForNewInvoices);
        IssueFlow issue = services.GetRequiredService<IssueFlow>();
        await RunWithOrdinaryPlacement(environment, useScoped, () => issue.RunAsync(request, null, default));

        string ownerKey = Invoice.BuildPartitionKey(request.BillerID);
        string invoiceKey = Invoice.BuildRowKey(request.InvoiceID);
        Invoice saved = (await services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(ownerKey, invoiceKey))!;
        Assert.AreEqual(useScoped ? InvoiceItemLayout.BillerScoped : InvoiceItemLayout.Legacy, saved.GetItemLayout());
        Assert.AreEqual(InvoicePreparationStage.Ready, saved.GetPreparationStage());

        string lineKey = InvoiceItem.BuildRowKey(1);
        string scopedKey = BillerInvoiceItem.BuildPartitionKey(request.BillerID, request.InvoiceID);
        var legacyClient = tableService!.GetTableClient(prefix + nameof(InvoiceItem));
        var scopedClient = tableService.GetTableClient(prefix + nameof(BillerInvoiceItem));
        var legacy = await legacyClient.GetEntityIfExistsAsync<TableEntity>(invoiceKey, lineKey);
        var scoped = await scopedClient.GetEntityIfExistsAsync<TableEntity>(scopedKey, lineKey);
        Assert.AreEqual(!useScoped, legacy.HasValue);
        Assert.AreEqual(useScoped, scoped.HasValue);
        TableEntity line = useScoped ? scoped.Value! : legacy.Value!;
        Assert.AreEqual(request.InvoiceItems[0].Subject, line.GetString(nameof(InvoiceItem.Subject)));
    }

    [TestMethod]
    public async Task New_pilot_invoice_rejects_unclaimed_scoped_lines_before_recording_preparation()
    {
        IssueInvoiceRequest request = await NewRequest();
        IServiceProvider services = host!.Services;
        Biller owner = profiles[(request.Tenant, request.BillerID)];
        Billee billee = (await services.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(request.BillerID), Billee.BuildRowKey(request.BilleeID)))!;
        Invoice unpublished = Invoice.BuildNew(request.InvoiceID, owner, billee);
        IRepository<BillerInvoiceItem> items = services.GetRequiredService<IRepository<BillerInvoiceItem>>();
        await items.CreateAsync([BillerInvoiceItem.ForInvoice(unpublished, request.InvoiceItems.Single())]);
        string partition = BillerInvoiceItem.BuildPartitionKey(request.BillerID, request.InvoiceID);
        string lineKey = InvoiceItem.BuildRowKey(1);
        string? version = (await items.RetrieveAsync(partition, lineKey))!.ETag;

        await RunWithOrdinaryPlacement("test", true, async () =>
        {
            IssueFlow issue = services.GetRequiredService<IssueFlow>();
            ApplicationException conflict = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
                issue.RunAsync(request, null, default));
            Assert.AreEqual(InternalError.Conflict, conflict.ErrorCode);
        });

        string ownerKey = Invoice.BuildPartitionKey(request.BillerID);
        Assert.IsFalse(await services.GetRequiredService<IRepository<Invoice>>()
            .ExistsAsync(ownerKey, Invoice.BuildRowKey(request.InvoiceID)));
        Assert.IsFalse(await services.GetRequiredService<IRepository<InvoiceRevision>>().GetAsync(ownerKey).AnyAsync());
        Assert.AreEqual(version, (await items.RetrieveAsync(partition, lineKey))!.ETag);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_first_scoped_line_collision_fences_retry_and_preserves_the_unclaimed_line(bool seededDraft)
    {
        IssueInvoiceRequest request = await NewRequest();
        if (seededDraft)
            await CreateScopedInvoice(request);
        IServiceProvider services = host!.Services;
        IRepository<Billee> billees = services.GetRequiredService<IRepository<Billee>>();
        Billee billee = (await billees.RetrieveAsync(
            Billee.BuildPartitionKey(request.BillerID), Billee.BuildRowKey(request.BilleeID)))!;
        Invoice unpublished = Invoice.BuildNew(request.InvoiceID, profiles[(request.Tenant, request.BillerID)], billee);
        InvoiceItem unrelated = request.InvoiceItems.Single();
        string expectedSubject = unrelated.Subject;
        unrelated.Subject = "Unclaimed scoped line";
        BillerInvoiceItem unclaimed = BillerInvoiceItem.ForInvoice(unpublished, unrelated);
        unrelated.Subject = expectedSubject;

        IRepository<BillerInvoiceItem> realItems = services.GetRequiredService<IRepository<BillerInvoiceItem>>();
        string partition = BillerInvoiceItem.BuildPartitionKey(request.BillerID, request.InvoiceID);
        Mock<IRepository<BillerInvoiceItem>> items = new(MockBehavior.Strict);
        items.Setup(repo => repo.GetAsync(partition, null, It.IsAny<CancellationToken>()))
            .Returns((string key, IList<string>? fields, CancellationToken token) => realItems.GetAsync(key, fields, token));
        items.Setup(repo => repo.CreateAsync(It.IsAny<IEnumerable<BillerInvoiceItem>>(), false, null, It.IsAny<CancellationToken>()))
            .Returns(async (IEnumerable<BillerInvoiceItem> proposed, bool _, DateTimeOffset? __, CancellationToken token) =>
            {
                await realItems.CreateAsync([unclaimed], cancellationToken: token);
                return await realItems.CreateAsync(proposed, cancellationToken: token);
            });
        InvoiceItemStore itemStore = new(services.GetRequiredService<IRepository<InvoiceItem>>(), items.Object,
            services.GetRequiredService<InvoiceItemPlacementPolicy>());
        UpsertFlow upsert = new(services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>(),
            itemStore, billees, services.GetRequiredService<IProfileService<Biller>>(), services.GetRequiredService<BilleeDisablementStore>());

        await RunWithOrdinaryPlacement("test", true, async () =>
        {
            RequestFailedException collision = await Assert.ThrowsAsync<RequestFailedException>(() =>
                upsert.RunAsync(request, null, default));
            Assert.AreEqual(409, collision.Status);
        });

        Invoice parent = (await services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID)))!;
        Assert.AreEqual(InvoiceItemLayout.BillerScoped, parent.GetItemLayout());
        Assert.AreEqual(InvoicePreparationStage.Preparing, parent.GetPreparationStage());
        string row = InvoiceItem.BuildRowKey(1);
        BillerInvoiceItem before = (await realItems.RetrieveAsync(partition, row))!;
        ApplicationException retry = await Assert.ThrowsExactlyAsync<ApplicationException>(() => upsert.RunAsync(request, null, default));
        Assert.AreEqual(InternalError.Conflict, retry.ErrorCode);
        BillerInvoiceItem after = (await realItems.RetrieveAsync(partition, row))!;
        Assert.AreEqual("Unclaimed scoped line", after.Subject);
        Assert.AreEqual(before.ETag, after.ETag);
    }

    [TestMethod]
    public async Task Legacy_attribution_keeps_raw_counts_for_a_matching_retained_copy_of_scoped_items()
    {
        IssueInvoiceRequest request = await NewRequest();
        await CreateScopedInvoice(request);
        IServiceProvider services = host!.Services;
        InvoiceChangeOrigin origin = new(InvoiceChangeAuthority.AuthenticatedBiller, request.BillerID.ToString());
        await services.GetRequiredService<IssueFlow>().RunAsync(request, null, origin, default);
        IRepository<Invoice> invoices = services.GetRequiredService<IRepository<Invoice>>();
        IRepository<InvoiceItem> legacy = services.GetRequiredService<IRepository<InvoiceItem>>();
        string owner = Invoice.BuildPartitionKey(request.BillerID);
        string invoiceKey = Invoice.BuildRowKey(request.InvoiceID);
        Invoice parent = (await invoices.RetrieveAsync(owner, invoiceKey))!;
        var committed = await History(parent);
        Assert.AreEqual(InvoiceChangeAuthority.AuthenticatedBiller, committed[0].Revision.ReadChange().Authority);
        Assert.AreEqual(InvoiceLineEvidence.Verified, committed[0].Snapshot.LineEvidence);

        string lineKey = InvoiceItem.BuildRowKey(1);
        BillerInvoiceItem scoped = (await services.GetRequiredService<IRepository<BillerInvoiceItem>>().RetrieveAsync(
            BillerInvoiceItem.BuildPartitionKey(request.BillerID, request.InvoiceID), lineKey))!;
        InvoiceItem retained = scoped.ReadLine(parent);
        Assert.IsTrue(InvoiceRevision.MatchesLines(committed[0].Snapshot.Lines, [retained]));
        await legacy.CreateAsync([retained]);

        TableClient invoiceTable = tableService!.GetTableClient(prefix + nameof(Invoice));
        TableClient itemTable = tableService.GetTableClient(prefix + nameof(InvoiceItem));
        ETag lineVersion = (await itemTable.GetEntityAsync<TableEntity>(invoiceKey, lineKey)).Value.ETag;
        LegacyInvoiceItemAttribution attribution = new(invoices, legacy,
            services.GetRequiredService<IRepository<InvoiceRevision>>(), services.GetRequiredService<IRepository<InvoiceRevisionPart>>());
        LegacyInvoiceItemBillerSample sample = await LegacyInvoiceItemInventory.ReadBillerSampleAsync(
            invoiceTable, itemTable, request.BillerID, 1, default, attribution);

        Assert.AreEqual(1, sample.SampledInvoiceRows);
        Assert.AreEqual(1, sample.SingleParentsRequiringAttribution);
        Assert.AreEqual(1L, sample.LineRows);
        Assert.AreEqual(0, sample.MatchingCommittedPreparations);
        Assert.AreEqual(lineVersion, (await itemTable.GetEntityAsync<TableEntity>(invoiceKey, lineKey)).Value.ETag);
        Assert.AreEqual(parent.ETag, (await invoiceTable.GetEntityAsync<TableEntity>(owner, invoiceKey)).Value.ETag.ToString());
    }

    private static async Task CreateScopedInvoice(IssueInvoiceRequest request)
    {
        IServiceProvider services = host!.Services;
        Biller owner = profiles[(request.Tenant, request.BillerID)];
        Billee billee = (await services.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(request.BillerID), Billee.BuildRowKey(request.BilleeID)))!;
        Invoice parent = Invoice.BuildNew(request.InvoiceID, owner, billee);
        parent.StoreLifecycle(InvoiceLifecycleSnapshot.Create(InvoicePreparationStage.Draft));
        string? initialCheckpoint = parent.IssuanceState;
        parent.IssuanceState = InvoiceCheckpoint.BillerScopedCheckpoint;
        Assert.ThrowsExactly<InvalidOperationException>(() => parent.GetItemLayout());
        parent.IssuanceState = initialCheckpoint;
        InvoiceRevision.Prepared baseline = InvoiceRevision.Capture(parent, [], InvoiceLineEvidence.Observed,
            new(InvoiceChangeKind.ObservedBaseline, InvoiceChangeAuthority.UnattributedCoreCaller,
                "Synthetic invoice fixture", "Initial empty scoped partition", DateTimeOffset.UtcNow));
        InvoiceHistoryDomain history = await services.GetRequiredService<IDomainRepository<InvoiceHistoryDomain, InvoiceRevision>>()
            .BuildAsync(baseline.Revision);
        await history.RecordAsync(baseline);
        parent.ReferenceHistory(baseline.Revision.ID);
        parent.IssuanceState = InvoiceCheckpoint.BillerScopedCheckpoint;
        await services.GetRequiredService<IRepository<Invoice>>().CreateAsync([parent]);
    }

    private static async Task RunWithOrdinaryPlacement(string? environment, bool useScoped, Func<Task> run)
    {
        IServiceProvider services = host!.Services;
        IConfiguration configuration = services.GetRequiredService<IConfiguration>();
        BillingOptions options = services.GetRequiredService<IOptions<BillingOptions>>().Value;
        string? previousEnvironment = configuration["AZURE_FUNCTIONS_ENVIRONMENT"];
        bool previousFlag = options.UseBillerScopedItemsForNewInvoices;
        try
        {
            configuration["AZURE_FUNCTIONS_ENVIRONMENT"] = environment;
            options.UseBillerScopedItemsForNewInvoices = useScoped;
            await run();
        }
        finally
        {
            configuration["AZURE_FUNCTIONS_ENVIRONMENT"] = previousEnvironment;
            options.UseBillerScopedItemsForNewInvoices = previousFlag;
        }
    }
}
