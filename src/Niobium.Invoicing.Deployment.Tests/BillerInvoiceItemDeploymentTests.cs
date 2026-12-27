using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_scoped_checkpoint_selects_the_owned_line_for_edits_history_rendering_and_grants()
    {
        long id = await SeedInvoice(recipient: String.Empty);
        IssueInvoiceRequest request = Request(id);
        string credential = Token(biller, tenant);
        using (HttpResponseMessage issued = await Post(request, credential))
            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);

        TableEntity retained = await ScopeIssuedFixtureItems(id);
        TableEntity selected = await Read(id);
        VerifyOwnedRestoreInvoice(selected, id, InvoiceItemLayout.BillerScoped);
        string invoiceKey = Invoice.BuildRowKey(id);
        string rowKey = InvoiceItem.BuildRowKey(1);
        TableClient legacy = tables.GetTableClient(nameof(InvoiceItem));
        string partition = BillerInvoiceItem.BuildPartitionKey(biller, id);

        const string description = "Scoped TEST quantity edit";
        request.InvoiceItems[0].Quantity = 3;
        request.InvoiceItems[0].Description = description;
        using (HttpResponseMessage edited = await Post(request, credential))
            Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode);

        TableEntity checkpoint = await Read(id);
        Assert.IsTrue(InvoiceCheckpoint.HasBillerScopedItems(checkpoint));
        Assert.AreNotEqual(selected.ETag, checkpoint.ETag);
        var history = (await ReadHistory(id))[0];
        Assert.AreEqual(InvoiceCheckpoint.ReadHistoryReference(checkpoint), history.Revision.ID);
        InvoiceItem line = history.Snapshot.Lines.Single();
        Assert.AreEqual(description, line.Description);
        Assert.AreEqual(3, line.Quantity);
        TableEntity unchanged = (await legacy.GetEntityAsync<TableEntity>(invoiceKey, rowKey)).Value;
        Assert.AreEqual(retained.ETag, unchanged.ETag);
        Assert.AreEqual(1, unchanged.GetInt32(nameof(InvoiceItem.Quantity)));

        using (HttpRequestMessage render = new(HttpMethod.Get, $"/debug/{biller}/invoices/{id}"))
        {
            render.Headers.Add("x-functions-key", await ReadExistingTestFunctionKey());
            using HttpResponseMessage html = await http.SendAsync(render);
            Assert.AreEqual(HttpStatusCode.OK, html.StatusCode);
            Assert.IsTrue((await html.Content.ReadAsStringAsync()).Contains(description, StringComparison.Ordinal),
                "The debug view must render the scoped line edit.");
        }

        using HttpResponseMessage response = await ItemResourceToken(invoiceKey, credential, nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StorageSignature signature = await ReadStorageSignature(response);
        Assert.IsFalse(String.IsNullOrWhiteSpace(signature.Signature));
        Assert.AreEqual(nameof(BillerInvoiceItem), signature.Control.Resource);
        Assert.AreEqual((int)DatabasePermissions.Query, signature.Control.Permission);
        Assert.AreEqual(partition, signature.Control.StartPartitionKey);
        Assert.AreEqual(partition, signature.Control.EndPartitionKey);

        TableClientOptions options = new();
        options.Retry.MaxRetries = 0;
        TableClient reader = new(new Uri(tables.Uri, nameof(BillerInvoiceItem)),
            new AzureSasCredential(signature.Signature), options);
        (int status, TableEntity? editedLine) = await SasRead(reader, partition, rowKey);
        Assert.AreEqual(200, status);
        Assert.IsNotNull(editedLine);
        Assert.AreEqual(3, editedLine.GetInt32(nameof(InvoiceItem.Quantity)));
        Assert.AreEqual(description, editedLine.GetString(nameof(InvoiceItem.Description)));
        // The row already exists. An unexpectedly writable grant still cannot create a duplicate.
        TableEntity duplicate = new(partition, rowKey) { [nameof(InvoiceItem.Subject)] = itemSubject };
        Assert.AreEqual(403, await SasInsert(reader, duplicate));

        using HttpResponseMessage oldGrant = await ItemResourceToken(invoiceKey, credential);
        Assert.AreEqual(HttpStatusCode.Forbidden, oldGrant.StatusCode);
        using HttpResponseMessage wrongOwner = await ItemResourceToken(invoiceKey, Token(Guid.NewGuid(), tenant), nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOwner.StatusCode);
        using HttpResponseMessage wrongGroup = await ItemResourceToken(invoiceKey, Token(biller, Guid.NewGuid()), nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongGroup.StatusCode);
    }

    [TestMethod]
    public async Task Deployed_test_issuance_writes_the_first_line_in_the_scoped_layout()
    {
        if (configuredReferenceBiller is not Guid owner)
        {
            Assert.IsFalse(restoredAdmission, "Restored-writer first issuance needs the configured synthetic TEST owner; a seeded historical draft cannot substitute.");
            await VerifyFirstScopedWriteWithSeededParent();
            TestContext.WriteLine("First scoped line verified with a seeded synthetic parent.");
            return;
        }
        TableEntity reference = await Read(referenceInvoice, owner);
        Guid group = reference.GetGuid(nameof(Invoice.Tenant)) ?? Guid.Empty;
        Assert.AreNotEqual(Guid.Empty, group, "The TEST reference invoice must identify its management group.");
        string? currency = reference.GetString(nameof(Invoice.GrandTotalCurrency));
        Assert.IsTrue(currency is "NZD" or "AUD", "The TEST reference invoice must use a supported currency.");

        long id = Invoice.ParseID(DateTimeOffset.UtcNow.AddMilliseconds(invoices.Count));
        string billerKey = Invoice.BuildPartitionKey(owner);
        string invoiceKey = Invoice.BuildRowKey(id);
        const string marker = "Synthetic first invoice placement verification";
        await RequireUnsharedFixtureParent(owner, id, observedVersion: null);
        await RequireNoAdmissionClaim(id);
        await AssertEmptyItemPartition(nameof(InvoiceItem), invoiceKey);
        await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(owner, id));

        Billee fixtureBillee = BuildFixtureBillee(owner, String.Empty);
        fixtureBillee.Name = "Synthetic scoped pilot billee " + billee.ToString("N");
        fixtureBillee.Currency = currency!;
        TableClient billees = tables.GetTableClient(nameof(Billee));
        await AdmitSyntheticCreateAsync(RequireRetainedTestReleaseAsync,
            () => RememberSyntheticCleanup(owner,null,billee,null,"pilot-billee",false),
            () => services.GetRequiredService<IRepository<Billee>>().CreateAsync([fixtureBillee], replaceIfExist: false),
            () => RememberSyntheticCleanup(owner,null,billee,null,"pilot-billee",true));
        HttpStatusCode? status = null;
        bool requestStarted = false;
        try
        {
            IssueInvoiceRequest request = Request(id);
            request.BillerID = owner;
            request.Tenant = group;
            request.Terms = marker;
            request.InvoiceItems[0].UnitPriceCurrency = request.InvoiceItems[0].LineTotalCurrency = currency!;
            requestStarted = true;
            RememberSyntheticCleanup(owner,id,billee,null,"pilot-invoice",false);
            using HttpResponseMessage issued = await Post(request, Token(owner, group));
            status = issued.StatusCode;
            Assert.AreEqual(HttpStatusCode.OK, status);
            if (restoredAdmission)
                await VerifyFirstOriginalLine(id, owner, group);
            else
                await VerifyFirstScopedLine(id, owner, expectedRevisions: 2);
            RememberSyntheticCleanup(owner,id,billee,null,"pilot-invoice",true);
            TestContext.WriteLine("Fresh issuance verified against the exact running storage contract.");
        }
        finally
        {
            await RequireRetainedTestReleaseAsync();
            TableClient parents = tables.GetTableClient(nameof(Invoice));
            NullableResponse<TableEntity> observed = await parents.GetEntityIfExistsAsync<TableEntity>(billerKey, invoiceKey);
            bool mayRemoveBillee = !requestStarted
                || (!observed.HasValue && status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                    or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
            if (observed.HasValue)
            {
                TableEntity saved = observed.Value;
                Assert.IsTrue(saved.GetGuid(nameof(Invoice.Billee)) == billee
                    && saved.GetGuid(nameof(Invoice.Tenant)) == group
                    && saved.GetString(nameof(Invoice.Terms)) == marker,
                    "The pilot runner may clean up only its own invoice.");
                RememberSyntheticCleanup(owner,id,billee,null,"pilot-invoice",true);
                if (InvoiceCheckpoint.ReadActive(saved) != PreparationCheckpoint.Preparing)
                {
                    invoices.Add((owner, id));
                    bool scoped = InvoiceCheckpoint.HasBillerScopedItems(saved);
                    if (scoped)
                        Assert.IsTrue(scopedItemFixtures.Add((owner, id)));
                    await DeleteOwnedInvoice(owner, id);
                    ForgetSyntheticCleanup(owner,id,billee,null,"pilot-invoice");
                    Assert.IsTrue(invoices.Remove((owner, id)));
                    if (scoped)
                        Assert.IsTrue(scopedItemFixtures.Remove((owner, id)));
                    mayRemoveBillee = true;
                }
            }
            if (mayRemoveBillee)
            {
                TableEntity createdBillee = (await billees.GetEntityAsync<TableEntity>(billerKey, Billee.BuildRowKey(billee))).Value;
                Assert.IsTrue(createdBillee.GetString(nameof(Billee.Name)) == fixtureBillee.Name
                    && createdBillee.ETag != ETag.All && !String.IsNullOrWhiteSpace(createdBillee.ETag.ToString()),
                    "Billee cleanup requires the fixture identity and observed version.");
                await RequireRetainedTestReleaseAsync();
                Response removed = await billees.DeleteEntityAsync(
                    createdBillee.PartitionKey, createdBillee.RowKey, createdBillee.ETag);
                Assert.AreEqual((int)HttpStatusCode.NoContent, removed.Status);
                ForgetSyntheticCleanup(owner,null,billee,null,"pilot-billee");
                if (!observed.HasValue) ForgetSyntheticCleanup(owner,id,billee,null,"pilot-invoice");
            }
            else
            {
                TestContext.WriteLine("Pilot fixture needs reconciliation before cleanup.");
            }
        }
    }

    private static async Task VerifyFirstOriginalLine(long id, Guid owner, Guid group)
    {
        TableEntity saved = await Read(id, owner);
        Assert.IsFalse(InvoiceCheckpoint.HasBillerScopedItems(saved));
        Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(saved));
        string key = Invoice.BuildRowKey(id);
        TableClient items = tables.GetTableClient(nameof(InvoiceItem));
        TableEntity stored = (await items.GetEntityAsync<TableEntity>(key, InvoiceItem.BuildRowKey(1))).Value;
        Assert.AreEqual(itemSubject, stored.GetString(nameof(InvoiceItem.Subject)));
        Assert.AreEqual(1, stored.GetInt32(nameof(InvoiceItem.Quantity)));
        await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(owner, id));
        var history = await ReadHistory(id, owner);
        Assert.HasCount(2, history);
        Assert.AreEqual(itemSubject, history[0].Snapshot.Lines.Single().Subject);
        await VerifyFreshAdmission(owner, group, id, operation: "");
        // The historical logical scoped-row route must never reinterpret original
        // rows as scoped. Existing verified history-based application reads remain.
        using HttpRequestMessage request = new(HttpMethod.Get, $"/{owner:D}/invoices/{id}/items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(owner, group));
        using HttpResponseMessage reply = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Conflict, reply.StatusCode);
        Assert.AreEqual(saved.ETag, (await Read(id, owner)).ETag);
        Assert.AreEqual(stored.ETag, (await items.GetEntityAsync<TableEntity>(key, stored.RowKey)).Value.ETag);
    }

    private static async Task VerifyFirstScopedWriteWithSeededParent()
    {
        long id = await SeedInvoice(recipient: String.Empty);
        string invoiceKey = Invoice.BuildRowKey(id);
        IRepository<Invoice> invoices = services.GetRequiredService<IRepository<Invoice>>();
        Invoice draft = (await invoices.RetrieveAsync(Invoice.BuildPartitionKey(biller), invoiceKey))!;
        draft.StoreLifecycle(InvoiceLifecycleSnapshot.Create(InvoicePreparationStage.Draft));
        InvoiceRevision.Prepared baseline = InvoiceRevision.Capture(draft, [], InvoiceLineEvidence.Observed,
            new(InvoiceChangeKind.ObservedBaseline, InvoiceChangeAuthority.UnattributedCoreCaller,
                "Synthetic TEST fixture", "Initial empty scoped invoice", DateTimeOffset.UtcNow));
        InvoiceHistoryDomain history = new(new(() => services.GetRequiredService<IRepository<InvoiceRevision>>()),
            new(() => services.GetRequiredService<IRepository<InvoiceRevisionPart>>()), []);
        history.Initialize(baseline.Revision);
        await RequireRetainedTestReleaseAsync();
        await history.RecordAsync(baseline);
        draft.ReferenceHistory(baseline.Revision.ID);
        draft.IssuanceState = InvoiceCheckpoint.BillerScopedCheckpoint;
        await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(biller, id));
        await RequireRetainedTestReleaseAsync();
        await invoices.UpdateAsync([draft], preconditionCheck: true);
        Assert.IsTrue(scopedItemFixtures.Add((biller, id)));
        using HttpResponseMessage issued = await Post(Request(id), Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        await VerifyFirstScopedLine(id, biller, expectedRevisions: 3);
    }

    private static async Task VerifyFirstScopedLine(long id, Guid owner, int expectedRevisions)
    {
        TableEntity saved = await Read(id, owner);
        Assert.IsTrue(InvoiceCheckpoint.HasBillerScopedItems(saved));
        Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(saved));
        TableEntity stored = (await tables.GetTableClient(nameof(BillerInvoiceItem)).GetEntityAsync<TableEntity>(
            BillerInvoiceItem.BuildPartitionKey(owner, id), InvoiceItem.BuildRowKey(1))).Value;
        Assert.AreEqual(itemSubject, stored.GetString(nameof(InvoiceItem.Subject)));
        Assert.AreEqual(1, stored.GetInt32(nameof(InvoiceItem.Quantity)));
        await AssertEmptyItemPartition(nameof(InvoiceItem), Invoice.BuildRowKey(id));
        var history = await ReadHistory(id, owner);
        Assert.HasCount(expectedRevisions, history);
        Assert.AreEqual(itemSubject, history[0].Snapshot.Lines.Single().Subject);

        // Candidate TEST checks exercise the real app bearer and HTTP serializer,
        // using the same email-free synthetic invoice as the existing pilot proof.
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        string path = $"/{owner:D}/invoices/{id}/items";
        Guid group = saved.GetGuid(nameof(Invoice.Tenant)) ?? Guid.Empty;
        Assert.AreNotEqual(Guid.Empty, group);
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(owner, group));
        using HttpResponseMessage reply = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode);
        Assert.IsTrue(reply.Headers.CacheControl?.NoStore == true);
        using JsonDocument body = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync());
        JsonElement returned = body.RootElement.EnumerateArray().Single();
        Assert.AreEqual(1L, returned.GetProperty("id").GetInt64());
        Assert.AreEqual(itemSubject, returned.GetProperty("subject").GetString());
        Assert.AreEqual(stored.GetInt64(nameof(InvoiceItem.LineTotalCents)), returned.GetProperty("lineTotalCents").GetInt64());
        Assert.IsFalse(returned.TryGetProperty("invoiceIdentity", out _) || returned.TryGetProperty("eTag", out _));
        Assert.AreEqual(saved.ETag, (await Read(id, owner)).ETag);
        Assert.AreEqual(stored.ETag, (await tables.GetTableClient(nameof(BillerInvoiceItem)).GetEntityAsync<TableEntity>(
            stored.PartitionKey, stored.RowKey)).Value.ETag);
    }

    private static async Task AssertEmptyItemPartition(string table, string partition)
    {
        await foreach (TableEntity _ in tables.GetTableClient(table).QueryAsync<TableEntity>(
            TableClient.CreateQueryFilter($"PartitionKey eq {partition}"), maxPerPage: 1))
        {
            Assert.Fail("The pilot requires an empty item partition.");
        }
    }

    private static async Task<TableEntity> ScopeIssuedFixtureItems(long id)
    {
        Assert.Contains((biller, id), invoices, "The runner must own the seeded invoice.");
        TableEntity parent = await Read(id);
        VerifyOwnedRestoreInvoice(parent, id);
        Assert.IsTrue(String.IsNullOrWhiteSpace(parent.GetString(nameof(Invoice.RecipientEmail))),
            "The scoped fixture must have a blank recipient.");
        string invoiceKey = Invoice.BuildRowKey(id);
        string rowKey = InvoiceItem.BuildRowKey(1);
        TableClient legacy = tables.GetTableClient(nameof(InvoiceItem));
        TableEntity retained = (await legacy.GetEntityAsync<TableEntity>(invoiceKey, rowKey)).Value;
        Assert.AreEqual(itemSubject, retained.GetString(nameof(InvoiceItem.Subject)));
        await RequireUnsharedFixtureParent(biller, id, parent.ETag);

        string partition = BillerInvoiceItem.BuildPartitionKey(biller, id);
        TableEntity copy = (Backup(legacy, retained) with { Partition = partition }).BuildEntity();
        await RequireRetainedTestReleaseAsync();
        await tables.GetTableClient(nameof(BillerInvoiceItem)).AddEntityAsync(copy);
        Assert.IsTrue(scopedItemFixtures.Add((biller, id)));
        InvoiceCheckpoint.SelectBillerScopedFixtureItems(parent);
        await RequireRetainedTestReleaseAsync();
        await tables.GetTableClient(nameof(Invoice)).UpdateEntityAsync(parent, parent.ETag, TableUpdateMode.Merge);
        return retained;
    }
}
