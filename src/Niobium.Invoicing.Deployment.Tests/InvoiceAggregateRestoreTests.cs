using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Storage;
using Azure.Storage.Blobs;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static readonly InvoicePaymentBalance recoveredPaymentBalance = new("NZD", 0, 0, 23000, 0, 2);
    private static readonly JsonSerializerOptions recoveryReportJson = new(JsonSerializerDefaults.Web);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Deployed_invoice_history_and_payment_evidence_restore_from_a_typed_file(bool withPayments)
        => RestoreOwnedInvoice(withPayments, useRetainedBlob: false);

    [TestMethod]
    public Task Deployed_retained_blob_restores_the_committed_invoice_cutoff()
        => recoveryDrill is RecoveryDrillPhase.Restore or RecoveryDrillPhase.Cleanup
            ? RestoreRetainedHandoff()
            : RestoreOwnedInvoice(withPayments: true, useRetainedBlob: true);

    [TestMethod]
    public Task Deployed_retained_blob_restores_the_scoped_item_checkpoint()
        => RestoreOwnedInvoice(withPayments: true, useRetainedBlob: true, layout: InvoiceItemLayout.BillerScoped);

    private static async Task RestoreOwnedInvoice(bool withPayments, bool useRetainedBlob,
        InvoiceItemLayout layout = InvoiceItemLayout.Legacy)
    {
        await VerifiedTestFunctionApp();
        long id = await SeedOwnedRestoreInvoice();
        IssueInvoiceRequest request = Request(id);
        request.InvoiceItems[0].Description = new String('x', 20000);
        request.ChangeReason = "Synthetic initial backup revision";
        using (HttpResponseMessage created = await Post(request, Token(biller, tenant)))
            Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        TableEntity? retainedLegacy = layout == InvoiceItemLayout.BillerScoped ? await ScopeIssuedFixtureItems(id) : null;
        request.InvoiceItems[0].Quantity = 2;
        request.ChangeReason = "Synthetic backup quantity edit";
        using (HttpResponseMessage updated = await Post(request, Token(biller, tenant)))
            Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);

        RecordInvoicePaymentRequest receipt = ManualReceipt(12000);
        ReverseInvoicePaymentRequest reversal = ManualReversal(receipt, receipt.AmountCents);
        if (withPayments)
        {
            string credential = Token(biller, tenant);
            using HttpResponseMessage received = await LifecycleRequest(id, "payments", receipt, credential);
            Assert.IsTrue(await PaymentResult(received) == new InvoicePaymentBalance("NZD", 0, 12000, 11000, 0, 1),
                "The synthetic payment must be committed before the reversal.");
            using HttpResponseMessage reversed = await LifecycleRequest(id, "payments/reversals", reversal, credential);
            Assert.IsTrue(await PaymentResult(reversed) == recoveredPaymentBalance,
                "The synthetic reversal must restore the full outstanding balance.");
        }

        TableEntity owner = await Read(id);
        VerifyOwnedRestoreInvoice(owner, id, layout);
        int lifecycleVersion = withPayments ? 3 : 2;
        InvoiceRevision[] revisions = (await ReadHistory(id, expectedLifecycleVersion: lifecycleVersion))
            .Select(entry => entry.Revision).ToArray();
        Assert.IsTrue(revisions.Length == (withPayments ? 7 : 5) && revisions.Any(revision => revision.PartCount > 1),
            "The fixture must have its committed edits and multipart history.");

        RestorePayment? payments = withPayments ? new(receipt, reversal) : null;
        List<CapturedRestoreRow> captured = await CaptureOwnedRestoreRows(id, owner, revisions, payments, layout);
        Assert.IsTrue(owner.ETag == (await Read(id)).ETag, "The captured invoice must retain its observed version.");

        DateTimeOffset cutoff = DateTimeOffset.UtcNow;
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(captured.Select(row => row.Backup).ToArray());
        Guid? retainedIdentity = useRetainedBlob && recoveryDrill == RecoveryDrillPhase.Capture
            ? RecoveryScope(Required(RecoveryRunSetting), "snapshot") : null;
        await using RetainedInvoiceBlob? blob = useRetainedBlob
            ? await RetainedInvoiceBlob.Store(RecoveryBlobStorage(), snapshot, cutoff, retainedIdentity) : null;
        string temporaryPath = Path.Combine(Path.GetTempPath(), $"invoice-restore-{Guid.NewGuid():N}.json");
        await using FileStream? file = useRetainedBlob ? null : new(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        if (file is not null)
        {
            await file.WriteAsync(snapshot);
            await file.FlushAsync();
        }

        List<CapturedRestoreRow> outageRows = captured;
        string? functionKey = null;
        byte[]? expectedHtml = null;
        Guid archiveOperation = Guid.Empty;
        if (useRetainedBlob)
        {
            functionKey = await ReadExistingTestFunctionKey();
            expectedHtml = await ReadRenderedInvoiceDigest(id, functionKey);
            Assert.IsTrue(owner.ETag == (await Read(id)).ETag, "The committed capture must precede the fixture change.");

            SoftDeleteInvoiceRequest archive = new() { Operation = Guid.NewGuid(), Reason = "Synthetic post-capture change" };
            archiveOperation = archive.Operation;
            InvoiceSoftDeletion deletion = await SoftDelete(id, archive, Token(biller, tenant));
            Assert.AreEqual(archive.Operation, deletion.Operation);
            TableEntity archived = await Read(id);
            VerifyOwnedRestoreInvoice(archived, id, layout);
            Assert.AreNotEqual(owner.ETag, archived.ETag);
            InvoiceLifecycleSnapshot archivedCheckpoint = InvoiceCheckpoint.ReadEvidence(archived);
            Assert.AreEqual(deletion, archivedCheckpoint.SoftDeletion,
                "The observed archive version must contain this drill's exact change.");
            var changedHistory = await ReadHistory(id, expectedLifecycleVersion: 4);
            Assert.AreEqual(revisions.Length + 1, changedHistory.Count);
            Assert.AreEqual(archivedCheckpoint.HistoryRevision, changedHistory[0].Revision.ID,
                "The archived parent and new revision must refer to the same checkpoint.");
            Assert.IsTrue(changedHistory.Skip(1).Select(entry => entry.Revision.ID).SequenceEqual(revisions.Select(revision => revision.ID)),
                "The post-capture revision must follow the retained checkpoint.");

            outageRows = [CaptureRow(captured[0].Table, archived), .. captured.Skip(1)];
            await CaptureRevision(changedHistory[0].Revision, outageRows);
            Assert.AreEqual(archived.ETag, (await Read(id)).ETag, "The archive must retain its observed version before the fault.");
            Assert.ThrowsExactly<InvalidDataException>(() => BackupAgeAtOutage(cutoff, cutoff.AddMinutes(61)));
            Assert.ThrowsExactly<InvalidDataException>(() => BackupAgeAtOutage(cutoff, cutoff.AddMinutes(44), minimumRetainedAge));
            Assert.AreEqual(minimumRetainedAge, BackupAgeAtOutage(cutoff, cutoff.AddMinutes(45), minimumRetainedAge));
        }

        RestoreFixture fixture = new(id, cutoff, snapshot, captured, outageRows, revisions,
            payments, useRetainedBlob ? new(functionKey!, expectedHtml!) : null);
        if (retainedLegacy is not null)
            await RequireCompleteRecoveryRows(outageRows, id, layout);
        if (blob is not null && recoveryDrill == RecoveryDrillPhase.Capture)
        {
            await WriteRetainedHandoff(fixture, blob.Receipt, archiveOperation);
            bool transferred = invoices.Remove((biller, id));
            Assert.IsTrue(transferred, "The capture must own the retained invoice.");
            blob.TransferOwnership();
            return;
        }
        RestoreReport report = await RestorePreparedInvoice(fixture, ReadRetained, requireAgedCopy: false);
        if (retainedLegacy is not null)
        {
            TableEntity currentLegacy = (await tables.GetTableClient(nameof(InvoiceItem)).GetEntityAsync<TableEntity>(
                retainedLegacy.PartitionKey, retainedLegacy.RowKey)).Value;
            Assert.AreEqual(retainedLegacy.ETag, currentLegacy.ETag,
                "The retained legacy line must keep its version during scoped recovery.");
            report = report with { Name = "test-invoice-scoped-item-restore.json" };
        }
        await WriteRestoreReport(report);

        async Task<byte[]> ReadRetained()
        {
            if (blob is not null)
                return await RetainedInvoiceBlob.Read(RecoveryBlobStorage(), blob.Receipt.Fixture, blob.Receipt);
            file!.Position = 0;
            byte[] retained = new byte[snapshot.Length];
            await file.ReadExactlyAsync(retained);
            return retained;
        }
    }

    private static async Task<long> SeedOwnedRestoreInvoice()
    {
        long id = await SeedInvoice(recipient: String.Empty);
        TableEntity seed = await Read(id);
        VerifyOwnedRestoreInvoice(seed, id);
        await RequireUnsharedFixtureParent(biller, id, seed.ETag);
        return id;
    }

    private static async Task<List<CapturedRestoreRow>> CaptureOwnedRestoreRows(long id, TableEntity owner,
        IEnumerable<InvoiceRevision> revisions, RestorePayment? operations,
        InvoiceItemLayout layout = InvoiceItemLayout.Legacy)
    {
        await RequireUnsharedFixtureParent(biller, id, owner.ETag);
        List<CapturedRestoreRow> captured = [CaptureRow(tables.GetTableClient(nameof(Invoice)), owner)];
        (string tableName, string partition) = RecoveryItemLocation(id, layout);
        TableClient items = tables.GetTableClient(tableName);
        TableEntity line = (await items.GetEntityAsync<TableEntity>(partition, InvoiceItem.BuildRowKey(1))).Value;
        Assert.IsTrue(line.GetString(nameof(InvoiceItem.Subject)) == itemSubject
            && line.GetInt32(nameof(InvoiceItem.Quantity)) == 2, "The copy must contain the owned edited line.");
        captured.Add(CaptureRow(items, line));
        foreach (InvoiceRevision revision in revisions)
            await CaptureRevision(revision, captured);
        if (operations is null)
            return captured;

        TableClient payments = tables.GetTableClient(InvoicePaymentFixture.PaymentsTable);
        TableClient postings = tables.GetTableClient(InvoicePaymentFixture.PostingsTable);
        TableClient indexes = tables.GetTableClient(InvoicePaymentIndexFixture.Table);
        var evidence = await InvoicePaymentFixture.ReadOwnedAsync(payments, postings, indexes,
            owner, biller, id, billee, includeAllProperties: true);
        Assert.IsTrue(evidence.Receipts.Count == 2 && evidence.Postings.Count == 2 && evidence.Indexes.Count > 0
            && evidence.Receipts.Select(row => row.GetGuid("Operation")).ToHashSet().SetEquals([operations.Receipt.Operation, operations.Reversal.Operation]),
            "The capture requires the two owned payment operations, their postings and the operation index.");
        captured.AddRange(evidence.Postings.Select(row => CaptureRow(postings, row)));
        captured.AddRange(evidence.Indexes.Select(row => CaptureRow(indexes, row)));
        captured.AddRange(evidence.Receipts.Select(row => CaptureRow(payments, row)));
        return captured;
    }

    private static (string Table, string Partition) RecoveryItemLocation(long id, InvoiceItemLayout layout)
        => layout == InvoiceItemLayout.BillerScoped
            ? (nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(biller, id))
            : (nameof(InvoiceItem), InvoiceItem.BuildPartitionKey(id));

    private static async Task<RestoreReport> RestorePreparedInvoice(
        RestoreFixture fixture, Func<Task<byte[]>> readRetained, bool requireAgedCopy)
    {
        var (id, cutoff, snapshot, captured, outageRows, revisions, payments, render) = fixture;
        bool useRetainedBlob = render is not null;
        int lifecycleVersion = payments is not null ? 3 : 2;
        string commit = verifiedTestCommit ?? throw new InvalidOperationException("A verified test deployment is required.");
        byte[] verified = await readRetained();
        Assert.IsTrue(snapshot.AsSpan().SequenceEqual(verified), "The full retained copy must match before the outage begins.");

        List<CapturedRestoreRow> removed = [];
        bool restoringCapturedVersion = false;
        Stopwatch restoreTime = new();
        DateTimeOffset outage = DateTimeOffset.UtcNow;
        TimeSpan backupAge = useRetainedBlob
            ? BackupAgeAtOutage(cutoff, outage, requireAgedCopy ? minimumRetainedAge : TimeSpan.Zero)
            : TimeSpan.Zero;
        Stopwatch outageTime = Stopwatch.StartNew();
        List<RestoreRow> restored = [];
        try
        {
            await RemoveRecoveryRows(id, outageRows, removed);

            restoreTime.Start();
            byte[] retained = await readRetained();
            Assert.IsTrue(snapshot.AsSpan().SequenceEqual(retained), "The retained copy must match the captured contents.");
            RestoreRow[] restore = ReadRestoreRows(retained);
            restoringCapturedVersion = true;
            // Restore the dependencies first so an invoice lookup sees the complete history and payment evidence.
            for (int index = restore.Length - 1; index >= 0; index--)
            {
                await RequireRetainedTestReleaseAsync();
                await tables.GetTableClient(restore[index].TableName).AddEntityAsync(restore[index].BuildEntity());
            }

            foreach (CapturedRestoreRow row in captured)
            {
                TableEntity value = (await row.Table.GetEntityAsync<TableEntity>(row.Backup.Partition, row.Backup.Row)).Value;
                restored.Add(Backup(row.Table, value));
            }
            VerifyRecoverySnapshot(snapshot, JsonSerializer.SerializeToUtf8Bytes(restored));
            var restoredHistory = await ReadHistory(id, expectedLifecycleVersion: lifecycleVersion);
            Assert.IsTrue(revisions.Select(revision => revision.ID)
                .SequenceEqual(restoredHistory.Select(entry => entry.Revision.ID)),
                "The history reader must resolve and validate the restored chain.");
            Assert.IsTrue(restoredHistory[0].Snapshot.Invoice.GrandTotalCents == 23000L,
                "The latest restored snapshot must retain its committed total.");
            if (payments is not null)
                await VerifyRestoredPayments(id, payments.Receipt, payments.Reversal, recoveredPaymentBalance);
            if (render is not null)
            {
                InvoiceHistoryPage latest = await HistoryPage(id);
                Assert.AreEqual(revisions[0].ID, latest.Entry?.ID, "The history API must expose the retained checkpoint.");
                Assert.IsTrue((await ReadRenderedInvoiceDigest(id, render.FunctionKey)).SequenceEqual(render.Digest),
                    "The test service must render the retained invoice.");
            }
            restoreTime.Stop();
            outageTime.Stop();
            if (useRetainedBlob)
                Assert.IsTrue(outageTime.Elapsed <= TimeSpan.FromHours(4), "The drill must finish within the restore target.");
        }
        catch (Exception failure)
        {
            // Repair only missing rows within the acknowledged fixture. Add preserves any
            // concurrent row, including one that arrived after the point read.
            await RepairMissingRestoreRows(restoringCapturedVersion ? captured : removed, failure);
            throw;
        }

        RecoveryEvidence restoreEvidence = new(1, "test", commit, true, captured.Count, revisions.Length,
            payments is not null ? recoveredPaymentBalance.Entries : 0,
            captured.Count(row => row.Backup.TableName == InvoicePaymentIndexFixture.Table), restoreTime.Elapsed.TotalMilliseconds);
        string reportName = payments is not null ? "test-invoice-payment-restore.json" : "test-invoice-aggregate-restore.json";
        string report = JsonSerializer.Serialize(restoreEvidence, recoveryReportJson);
        if (useRetainedBlob)
        {
            reportName = RetainedRestoreReportName;
            RetainedRecoveryEvidence evidence = new(restoreEvidence, cutoff, outage, backupAge.TotalMilliseconds,
                outageTime.Elapsed.TotalMilliseconds, snapshot.Length, outageRows.Count, true, requireAgedCopy);
            report = JsonSerializer.Serialize(evidence, recoveryReportJson);
        }
        return new(reportName, report);
    }

    private static async Task WriteRestoreReport(RestoreReport report)
    {
        string directory = Path.Combine(Required("GITHUB_WORKSPACE"), "artifacts", "deployed");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, report.Name), report.Contents);
    }

    private static async Task RepairMissingRestoreRows(List<CapturedRestoreRow> rows, Exception failure)
    {
        List<Exception> failures = [failure];
        for (int index = rows.Count - 1; index >= 0; index--)
        {
            CapturedRestoreRow row = rows[index];
            try
            {
                NullableResponse<TableEntity> existing = await row.Table.GetEntityIfExistsAsync<TableEntity>(
                    row.Backup.Partition, row.Backup.Row);
                if (!existing.HasValue)
                {
                    await RequireRetainedTestReleaseAsync();
                    await row.Table.AddEntityAsync(row.Backup.BuildEntity());
                }
            }
            catch (Exception repairFailure) when (repairFailure is not TestReleaseDriftException)
            {
                failures.Add(repairFailure);
            }
        }
        if (failures.Count > 1)
            throw new AggregateException("The drill and owned-fixture repair failed.", failures);
    }

    private static async Task RemoveRecoveryRows(long id, List<CapturedRestoreRow> rows, List<CapturedRestoreRow> removed)
    {
        CapturedRestoreRow? parent = rows.Find(row => row.Backup.TableName == nameof(Invoice));
        await RequireUnsharedFixtureParent(biller, id, parent?.ETag);

        TableClientOptions options = new();
        // A retry could replace an acknowledged removal with a subsequent 404.
        options.Retry.MaxRetries = 0;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
        TableServiceClient deletes = new(tables.Uri,
            new TableSharedKeyCredential(Required("TEST_STORAGE_ACCOUNT"), Required("TEST_STORAGE_KEY")), options);
        // A successful parent removal is required before any child is removed.
        foreach (CapturedRestoreRow row in rows)
        {
            TableClient table = deletes.GetTableClient(row.Table.Name);
            Response response;
            await RequireRetainedTestReleaseAsync();
            try
            {
                response = await table.DeleteEntityAsync(row.Backup.Partition, row.Backup.Row, row.ETag);
            }
            catch (RequestFailedException error) when (error.Status is 404 or 412)
            {
                // This runner did not remove that row. Re-creating it could undo another writer.
                throw;
            }
            catch
            {
                // An unobserved outcome can have committed. Repair only this exact row if absent.
                removed.Add(row);
                throw;
            }
            // Azure.Data.Tables can return 404 without throwing when the row has vanished.
            if (response.Status != 204)
                throw new InvalidDataException("Each conditional recovery removal must be acknowledged.");
            removed.Add(row);
        }

        foreach (CapturedRestoreRow row in rows)
        {
            NullableResponse<TableEntity> remaining = await row.Table.GetEntityIfExistsAsync<TableEntity>(
                row.Backup.Partition, row.Backup.Row);
            Assert.IsFalse(remaining.HasValue, "Each selected recovery row must be absent after conditional removal.");
        }
    }

    private static async Task RequireUnsharedFixtureParent(Guid owner, long id, ETag? observedVersion)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await LegacyInvoiceItemInventory.RequireOnlyObservedParentAsync(tables.GetTableClient(nameof(Invoice)), owner, id,
            observedVersion, deadline.Token);
    }

    internal static void VerifyRecoverySnapshot(byte[] retained, byte[] observed)
    {
        if (!retained.AsSpan().SequenceEqual(observed))
            throw new InvalidDataException("The complete invoice rows must match the retained checkpoint.");
    }

    private static async Task CaptureRevision(InvoiceRevision revision, List<CapturedRestoreRow> rows)
    {
        TableClient history = tables.GetTableClient(nameof(InvoiceRevision));
        TableClient parts = tables.GetTableClient(nameof(InvoiceRevisionPart));
        StorageKey header = revision.GetKey();
        rows.Add(CaptureRow(history, (await history.GetEntityAsync<TableEntity>(header.PartitionKey, header.RowKey)).Value));
        for (int index = 0; index < revision.PartCount; index++)
        {
            StorageKey part = revision.GetPartKey(index);
            rows.Add(CaptureRow(parts, (await parts.GetEntityAsync<TableEntity>(part.PartitionKey, part.RowKey)).Value));
        }
    }

    private static RestoreRow[] ReadRestoreRows(byte[] contents) => JsonSerializer.Deserialize<RestoreRow[]>(contents)
        ?? throw new InvalidDataException("The retained copy could not be read.");

    private static BlobServiceClient RecoveryBlobStorage()
    {
        string account = Required("TEST_STORAGE_ACCOUNT");
        Assert.AreEqual($"{account}.table.core.windows.net", tables.Uri.Host);
        Assert.IsTrue(account.EndsWith("test", StringComparison.Ordinal), "The copy belongs to the test data account.");
        BlobClientOptions options = new();
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
        options.Retry.MaxRetries = 2;
        return new(new Uri($"https://{account}.blob.core.windows.net"),
            new StorageSharedKeyCredential(account, Required("TEST_STORAGE_KEY")), options);
    }

    private static TimeSpan BackupAgeAtOutage(DateTimeOffset cutoff, DateTimeOffset outage, TimeSpan minimumAge = default)
    {
        TimeSpan age = outage - cutoff;
        if (age < minimumAge || age > TimeSpan.FromHours(1))
            throw new InvalidDataException("The verified cutoff is outside the recovery-point target.");
        return age;
    }

    private static void VerifyOwnedRestoreInvoice(TableEntity invoice, long id,
        InvoiceItemLayout layout = InvoiceItemLayout.Legacy)
    {
        Assert.IsTrue(invoice.PartitionKey == Invoice.BuildPartitionKey(biller) && invoice.RowKey == Invoice.BuildRowKey(id)
            && invoice.GetGuid(nameof(Invoice.Billee)) == billee && invoice.GetGuid(nameof(Invoice.Tenant)) == tenant
            && InvoiceCheckpoint.HasBillerScopedItems(invoice) == (layout == InvoiceItemLayout.BillerScoped)
            && !invoice.ContainsKey(nameof(Invoice.Token)) && !invoice.ContainsKey(nameof(Invoice.Delivered)),
            "The drill requires this test's own unsent invoice and the expected item layout.");
    }

    private static async Task<byte[]> ReadRenderedInvoiceDigest(long id, string functionKey)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"/debug/{biller}/invoices/{id}");
        request.Headers.Add("x-functions-key", functionKey);
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
        return SHA256.HashData(await response.Content.ReadAsByteArrayAsync());
    }

    private static CapturedRestoreRow CaptureRow(TableClient table, TableEntity entity)
    {
        Assert.IsTrue(entity.ETag != ETag.All && !String.IsNullOrWhiteSpace(entity.ETag.ToString()),
            "Each captured row requires an observed conditional version.");
        return new(table, entity.ETag, Backup(table, entity));
    }

    private static async Task VerifyRestoredPayments(long id, RecordInvoicePaymentRequest receipt,
        ReverseInvoicePaymentRequest reversal, InvoicePaymentBalance expected)
    {
        string credential = Token(biller, tenant);
        ETag observed = (await Read(id)).ETag;
        using (HttpResponseMessage balance = await LifecycleRequest(id, "payments/balance", null, credential))
            Assert.IsTrue(await PaymentResult(balance) == expected, "The restored payment balance must match.");
        InvoicePaymentEntry original = await ReadPayment(receipt.Operation);
        InvoicePaymentEntry reversed = await ReadPayment(reversal.Operation);
        Assert.IsTrue(original.Kind == InvoicePaymentKind.Received && original.Reverses == null
            && original.AmountCents == receipt.AmountCents && original.Evidence == receipt.Evidence,
            "The operation index must resolve the original receipt.");
        Assert.IsTrue(reversed.Kind == InvoicePaymentKind.Reversed && reversed.Reverses == original.Operation
            && reversed.AmountCents == reversal.AmountCents && reversed.Evidence == reversal.Evidence,
            "The operation index must resolve the reversal and its receipt link.");
        using (HttpResponseMessage replay = await LifecycleRequest(id, "payments", receipt, credential))
            Assert.IsTrue(await PaymentResult(replay) == expected, "The restored receipt must remain idempotent.");
        using (HttpResponseMessage replay = await LifecycleRequest(id, "payments/reversals", reversal, credential))
            Assert.IsTrue(await PaymentResult(replay) == expected, "The restored reversal must remain idempotent.");
        using (HttpResponseMessage excess = await LifecycleRequest(id, "payments/reversals", ManualReversal(receipt, 1), credential))
            Assert.AreEqual(HttpStatusCode.Conflict, excess.StatusCode, "The index must retain the full reversed amount.");
        InvoiceLifecycleStatus status = await LifecycleStatus(id);
        Assert.IsTrue(status.PaymentHistory == InvoicePaymentHistory.PaymentOccurred && !status.CanCancel,
            "The restored invoice must retain the history of its fully reversed payment.");
        Assert.IsTrue(observed == (await Read(id)).ETag, "The verification must preserve the restored invoice version.");

        async Task<InvoicePaymentEntry> ReadPayment(Guid operation)
        {
            using HttpResponseMessage result = await LifecycleRequest(id, "payments/" + operation, null, credential);
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.IsTrue(result.Headers.CacheControl?.NoStore == true);
            InvoicePaymentEntry? entry = JsonSerializer.Deserialize<InvoicePaymentEntry>(await result.Content.ReadAsStringAsync(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (entry == null || entry.Operation != operation || entry.Actor != biller)
                throw new InvalidOperationException("The restored payment must match the authenticated operation.");
            return entry;
        }
    }

    private static RestoreRow Backup(TableClient table, TableEntity entity) => new(table.Name, entity.PartitionKey, entity.RowKey,
        entity.Where(property => property.Key is not ("PartitionKey" or "RowKey" or "Timestamp" or "ETag" or "odata.etag"))
            .OrderBy(property => property.Key, StringComparer.Ordinal)
            .Select(property => RestoreProperty.Capture(property.Key, property.Value))
            .ToArray());

    private sealed record CapturedRestoreRow(TableClient Table, ETag ETag, RestoreRow Backup);

    private sealed record RestorePayment(RecordInvoicePaymentRequest Receipt, ReverseInvoicePaymentRequest Reversal);

    private sealed record RestoreRendering(string FunctionKey, byte[] Digest);

    private sealed record RestoreReport(string Name, string Contents);

    private sealed record RecoveryEvidence(int Schema, string Environment, string Commit, bool Completed, int RestoredRows,
        int RestoredRevisions, long RestoredPaymentOperations, int RestoredPaymentIndexRows, double RestoreMilliseconds);

    private sealed record RetainedRecoveryEvidence(RecoveryEvidence RestoreEvidence, DateTimeOffset CutoffUtc, DateTimeOffset OutageUtc,
        double BackupAgeMilliseconds, double OutageToVerifiedMilliseconds, int BackupBytes, int RemovedRows,
        bool StaleCutoffRejected, bool UsedHandoff);

    private sealed record RestoreFixture(long Invoice, DateTimeOffset Cutoff, byte[] Snapshot,
        List<CapturedRestoreRow> Captured, List<CapturedRestoreRow> OutageRows, InvoiceRevision[] Revisions,
        RestorePayment? Payments, RestoreRendering? Render);

    private sealed record RestoreRow(string TableName, string Partition, string Row, RestoreProperty[] Properties)
    {
        public TableEntity BuildEntity()
        {
            TableEntity entity = new(Partition, Row);
            foreach (RestoreProperty property in Properties)
                entity.Add(property.Name, property.ReadValue());
            return entity;
        }
    }

    private sealed record RestoreProperty(string Name, string Kind, JsonElement Data)
    {
        public static RestoreProperty Capture(string name, object value) => value switch
        {
            string text => new(name, "string", JsonSerializer.SerializeToElement(text)),
            bool flag => new(name, "boolean", JsonSerializer.SerializeToElement(flag)),
            int integer => new(name, "int32", JsonSerializer.SerializeToElement(integer)),
            long integer => new(name, "int64", JsonSerializer.SerializeToElement(integer)),
            double number => new(name, "double", JsonSerializer.SerializeToElement(number)),
            DateTimeOffset timestamp => new(name, "dateTime", JsonSerializer.SerializeToElement(timestamp)),
            DateTime timestamp => new(name, "dateTime", JsonSerializer.SerializeToElement(new DateTimeOffset(timestamp))),
            Guid id => new(name, "guid", JsonSerializer.SerializeToElement(id)),
            byte[] bytes => new(name, "binary", JsonSerializer.SerializeToElement(bytes)),
            BinaryData bytes => new(name, "binary", JsonSerializer.SerializeToElement(bytes.ToArray())),
            _ => throw new InvalidOperationException("The test row contains an unsupported Table property type."),
        };

        public object ReadValue() => Kind switch
        {
            "string" => Data.GetString() ?? throw new InvalidOperationException("A retained string is required."),
            "boolean" => Data.GetBoolean(),
            "int32" => Data.GetInt32(),
            "int64" => Data.GetInt64(),
            "double" => Data.GetDouble(),
            "dateTime" => Data.GetDateTimeOffset(),
            "guid" => Data.GetGuid(),
            "binary" => Data.GetBytesFromBase64(),
            _ => throw new InvalidOperationException("The retained row contains an unsupported Table property type."),
        };
    }
}
