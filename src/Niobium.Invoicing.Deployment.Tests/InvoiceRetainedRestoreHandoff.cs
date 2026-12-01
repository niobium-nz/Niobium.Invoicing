using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private const string RecoveryPhaseSetting = "TEST_RECOVERY_DRILL_PHASE";
    private const string RecoveryRunSetting = "TEST_RECOVERY_DRILL_RUN";
    private const string RecoveryHandoffSetting = "TEST_RECOVERY_DRILL_HANDOFF";
    private const string RecoveryHandoffDigestSetting = "TEST_RECOVERY_DRILL_HANDOFF_DIGEST";
    private static readonly TimeSpan minimumRetainedAge = TimeSpan.FromMinutes(45);
    private static RecoveryDrillPhase recoveryDrill;

    private enum RecoveryDrillPhase { Inline, Capture, Restore, Cleanup }

    private static RecoveryDrillPhase ReadRecoveryDrillPhase()
    {
        string? phase = Environment.GetEnvironmentVariable(RecoveryPhaseSetting);
        if (String.IsNullOrEmpty(phase))
            return RecoveryDrillPhase.Inline;

        RecoveryDrillPhase selected = phase switch
        {
            "capture" => RecoveryDrillPhase.Capture,
            "restore" => RecoveryDrillPhase.Restore,
            "cleanup" => RecoveryDrillPhase.Cleanup,
            _ => throw new InvalidOperationException("The recovery phase must be capture, restore or cleanup."),
        };
        string run = Required(RecoveryRunSetting);
        string[] parts = run.Split('-');
        if (parts.Length != 2 || parts.Any(part => part.Length is < 1 or > 20 || !part.All(Char.IsAsciiDigit)))
            throw new InvalidOperationException("The recovery run must identify the workflow run and attempt.");
        (tenant, biller, customer) = (RecoveryScope(run, "group"), RecoveryScope(run, "biller"), RecoveryScope(run, "customer"));
        return selected;
    }

    private static Guid RecoveryScope(string run, string role)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"Niobium.Invoicing TEST recovery {run} {role}"));
        return new Guid(digest.AsSpan(0, 16));
    }

    private static async Task WriteRetainedHandoff(RestoreFixture fixture, RetainedInvoiceBlobReceipt copy, Guid archiveOperation)
    {
        RetainedRestoreHandoff handoff = new(2, Required(RecoveryRunSetting), Required("TEST_EXPECTED_COMMIT"),
            fixture.Invoice, copy, archiveOperation, ArchivedContentsDigest(fixture.OutageRows), OutageFingerprint(fixture.OutageRows),
            Convert.ToHexString(fixture.Render!.Digest), fixture.Payments!);
        if (Environment.GetEnvironmentVariable(RecoveryHandoffSetting) is { Length: > 0 } path)
        {
            await using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(file, handoff);
            return;
        }

        byte[] data = JsonSerializer.SerializeToUtf8Bytes(handoff);
        await using RetainedInvoiceBlob stored = await RetainedInvoiceBlob.Store(RecoveryBlobStorage(), data, copy.Cutoff,
            RecoveryScope(handoff.Run, "handoff"));
        string directory = Path.Combine(Required("GITHUB_WORKSPACE"), "artifacts", "deployed");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "test-invoice-retained-capture.json"),
            JsonSerializer.Serialize(new { cutoffUtc = copy.Cutoff, commit = handoff.Commit, handoffDigest = stored.Receipt.Sha256 }));
        stored.TransferOwnership();
    }

    private static async Task RestoreRetainedHandoff()
    {
        await VerifiedTestFunctionApp();
        BlobServiceClient storage = RecoveryBlobStorage();
        bool cleanup = recoveryDrill == RecoveryDrillPhase.Cleanup;
        if (cleanup && await ResumeCompletedCleanup(storage))
            return;

        var (handoff, transport) = await ReadRetainedHandoff();
        Task<byte[]> ReadCopy() => RetainedInvoiceBlob.Read(storage, handoff.Copy.Fixture, handoff.Copy);
        byte[] snapshot = await ReadCopy();
        RestoreRow[] rows = ReadRestoreRows(snapshot);
        Assert.IsTrue(rows.Length > 1 && rows[0].TableName == nameof(Invoice),
            "The retained copy must contain the drill's invoice and dependent rows.");
        Assert.IsEmpty(invoices, "Run the handoff drill as the only case on its runner.");

        TableEntity capturedInvoice = rows[0].BuildEntity();
        VerifyOwnedRestoreInvoice(capturedInvoice, handoff.Invoice);
        InvoiceLifecycleSnapshot capturedCheckpoint = InvoiceCheckpoint.ReadEvidence(capturedInvoice);
        Assert.AreEqual(3, capturedCheckpoint.Version);

        TableEntity current = await Read(handoff.Invoice);
        VerifyOwnedRestoreInvoice(current, handoff.Invoice);
        InvoiceLifecycleSnapshot checkpoint = InvoiceCheckpoint.ReadEvidence(current);
        if (cleanup && checkpoint.Version == capturedCheckpoint.Version)
        {
            var restoredHistory = await ReadHistory(handoff.Invoice, expectedLifecycleVersion: 3);
            List<CapturedRestoreRow> restored = await CaptureOwnedRestoreRows(handoff.Invoice, current,
                restoredHistory.Select(entry => entry.Revision), handoff.Payments);
            VerifyRecoverySnapshot(snapshot, JsonSerializer.SerializeToUtf8Bytes(restored.Select(row => row.Backup)));
            await RemoveVerifiedFixture(restored);
            return;
        }

        Assert.AreEqual<Guid?>(handoff.ArchiveOperation, checkpoint.SoftDeletion?.Operation);
        var history = await ReadHistory(handoff.Invoice, expectedLifecycleVersion: 4);
        Assert.IsTrue(history.Count == 8 && history[0].Revision.ID == checkpoint.HistoryRevision
            && history[1].Revision.ID == capturedCheckpoint.HistoryRevision,
            "The fixture must still have the capture followed by this drill's archive.");

        InvoiceRevision[] revisions = history.Skip(1).Select(entry => entry.Revision).ToArray();
        List<CapturedRestoreRow> outage = await CaptureOwnedRestoreRows(handoff.Invoice, current, revisions, handoff.Payments);
        byte[] retainedDependencies = JsonSerializer.SerializeToUtf8Bytes(rows.Skip(1));
        byte[] liveDependencies = JsonSerializer.SerializeToUtf8Bytes(outage.Skip(1).Select(row => row.Backup));
        Assert.IsTrue(retainedDependencies.AsSpan().SequenceEqual(liveDependencies),
            "Only the fixture's committed dependent rows may be restored.");
        List<CapturedRestoreRow> captured = [outage[0] with { Backup = rows[0] }, .. outage.Skip(1)];
        await CaptureRevision(history[0].Revision, outage);
        if (cleanup)
        {
            Assert.AreEqual(handoff.ArchivedDigest, ArchivedContentsDigest(outage),
                "Cleanup requires the complete, unchanged archived invoice contents.");
            await RemoveVerifiedFixture(outage);
            return;
        }
        Assert.AreEqual(handoff.OutageDigest, OutageFingerprint(outage),
            "The live fixture rows and versions must match the archive observed by capture.");
        await RequireCompleteRecoveryRows(outage, handoff.Invoice);
        await CleanupAfterVerifiedRestore(VerifyRestore, RemoveVerifiedFixture);

        async Task<List<CapturedRestoreRow>> VerifyRestore()
        {
            _ = BackupAgeAtOutage(handoff.Copy.Cutoff, DateTimeOffset.UtcNow, minimumRetainedAge);
            RestoreRendering render = new(await ReadExistingTestFunctionKey(), Convert.FromHexString(handoff.RenderDigest));
            RestoreFixture fixture = new(handoff.Invoice, handoff.Copy.Cutoff, snapshot, captured, outage,
                revisions, handoff.Payments, render);
            return await RestorePreparedInvoice(fixture, ReadCopy, requireAgedCopy: true);
        }

        async Task RemoveVerifiedFixture(List<CapturedRestoreRow> observed)
        {
            await RequireCompleteRecoveryRows(observed, handoff.Invoice);
            List<CapturedRestoreRow> removed = [];
            try
            {
                await RemoveRecoveryRows(observed, removed);
                await RequireCompleteRecoveryRows([], handoff.Invoice);
            }
            catch (Exception failure)
            {
                await RepairMissingRestoreRows(removed, failure);
                throw;
            }
            if (transport is null)
            {
                await RetainedInvoiceBlob.Remove(storage, handoff.Copy.Fixture, handoff.Copy);
                return;
            }

            RetainedCleanupReceipt completed = new(1, handoff.Run, handoff.Commit, handoff.Invoice, handoff.Copy, transport.Receipt);
            RetainedInvoiceBlob receipt = await RetainedInvoiceBlob.Store(storage, JsonSerializer.SerializeToUtf8Bytes(completed),
                DateTimeOffset.UtcNow, RecoveryScope(handoff.Run, "cleanup"));
            await RemoveCompletedCopies(storage, completed, receipt);
        }
    }

    private static async Task<bool> ResumeCompletedCleanup(BlobServiceClient storage)
    {
        if (Environment.GetEnvironmentVariable(RecoveryHandoffSetting) is { Length: > 0 })
            return false;
        string run = Required(RecoveryRunSetting);
        Guid fixture = RecoveryScope(run, "cleanup");
        RetainedInvoiceBlob? receipt = await RetainedInvoiceBlob.Observe(storage, fixture, 16384);
        if (receipt is null)
            return false;
        byte[] payload = await RetainedInvoiceBlob.Read(storage, fixture, receipt.Receipt);
        RetainedCleanupReceipt? completed = JsonSerializer.Deserialize<RetainedCleanupReceipt>(payload);
        if (completed is not { Version: 1, Copy: not null, Transport: not null }
            || completed.Run != run || completed.Commit != verifiedTestCommit || completed.Invoice <= 0
            || completed.Copy.Fixture != RecoveryScope(run, "snapshot")
            || completed.Transport.Fixture != RecoveryScope(run, "handoff")
            || completed.Transport.Sha256 != Required(RecoveryHandoffDigestSetting))
            throw new InvalidDataException("The cleanup receipt must match the original verified capture.");
        TableClient invoicesTable = tables.GetTableClient(nameof(Invoice));
        NullableResponse<TableEntity> parent = await invoicesTable.GetEntityIfExistsAsync<TableEntity>(
            Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(completed.Invoice));
        Assert.IsFalse(parent.HasValue, "The cleanup receipt requires the original fixture to remain removed.");
        await RequireCompleteRecoveryRows([], completed.Invoice);
        await RemoveCompletedCopies(storage, completed, receipt);
        return true;
    }

    private static async Task RemoveCompletedCopies(BlobServiceClient storage, RetainedCleanupReceipt completed, RetainedInvoiceBlob receipt)
    {
        await RetainedInvoiceBlob.Remove(storage, completed.Copy.Fixture, completed.Copy);
        await RetainedInvoiceBlob.Remove(storage, completed.Transport.Fixture, completed.Transport);
        await receipt.DisposeAsync();
    }

    private static async Task RequireCompleteRecoveryRows(List<CapturedRestoreRow> observed, long id)
    {
        string itemPartition = InvoiceItem.BuildPartitionKey(id);
        string owner = Invoice.BuildPartitionKey(biller);
        DateTimeOffset created = Invoice.ParseID(id);
        await InvoiceDeliveryFixture.RequireUnclaimedAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
            owner, Invoice.BuildRowKey(id));
        string ownedFilter = TableClient.CreateQueryFilter($"PartitionKey eq {owner} and InvoiceCreated eq {created}");
        await VerifyKeys(nameof(InvoiceItem), TableClient.CreateQueryFilter($"PartitionKey eq {itemPartition}"));
        await VerifyKeys(nameof(InvoiceRevision), ownedFilter);
        await VerifyKeys(nameof(InvoiceRevisionPart), ownedFilter);
        await VerifyKeys(InvoicePaymentFixture.PaymentsTable, ownedFilter);
        await VerifyKeys(InvoicePaymentFixture.PostingsTable, ownedFilter);
        await VerifyKeys(InvoicePaymentIndexFixture.Table, ownedFilter);

        async Task VerifyKeys(string name, string filter)
        {
            HashSet<string> expected = observed.Where(row => row.Backup.TableName == name)
                .Select(row => row.Backup.Row).ToHashSet(StringComparer.Ordinal);
            await foreach (TableEntity row in tables.GetTableClient(name).QueryAsync<TableEntity>(
                filter, select: [nameof(TableEntity.RowKey)]))
                Assert.IsTrue(expected.Remove(row.RowKey), "The recovery fixture has an unexpected dependent row.");
            Assert.IsEmpty(expected, "The recovery fixture is missing a dependent row.");
        }
    }

    internal static async Task CleanupAfterVerifiedRestore<T>(Func<Task<T>> verifyRestore, Func<T, Task> cleanup)
    {
        T verified = await verifyRestore();
        await cleanup(verified);
    }

    private static async Task<(RetainedRestoreHandoff Handoff, RetainedInvoiceBlob? Transport)> ReadRetainedHandoff()
    {
        const int maximumBytes = 16384;
        byte[] contents;
        RetainedInvoiceBlob? transport = null;
        if (Environment.GetEnvironmentVariable(RecoveryHandoffSetting) is { Length: > 0 } path)
        {
            await using FileStream file = File.OpenRead(path);
            if (file.Length is <= 0 or > maximumBytes)
                throw new InvalidDataException("The recovery handoff has an invalid size.");
            contents = new byte[file.Length];
            await file.ReadExactlyAsync(contents);
        }
        else
        {
            string digest = Required(RecoveryHandoffDigestSetting);
            if (!IsDigest(digest))
                throw new InvalidDataException("The retained handoff needs the capture job's digest.");
            BlobServiceClient storage = RecoveryBlobStorage();
            Guid fixture = RecoveryScope(Required(RecoveryRunSetting), "handoff");
            transport = await RetainedInvoiceBlob.Observe(storage, fixture, maximumBytes)
                ?? throw new InvalidDataException("The recovery handoff is missing.");
            if (transport.Receipt.Sha256 != digest)
                throw new InvalidDataException("The private handoff must match the capture job's digest.");
            contents = await RetainedInvoiceBlob.Read(storage, fixture, transport.Receipt);
        }
        RetainedRestoreHandoff? handoff = JsonSerializer.Deserialize<RetainedRestoreHandoff>(contents);
        if (handoff is not { Version: 2, Copy: not null, Payments.Receipt: not null, Payments.Reversal: not null }
            || handoff.Run != Required(RecoveryRunSetting) || handoff.Commit != verifiedTestCommit
            || handoff.Invoice <= 0 || handoff.Copy.Fixture != RecoveryScope(handoff.Run, "snapshot")
            || handoff.ArchiveOperation == Guid.Empty || !IsDigest(handoff.ArchivedDigest)
            || !IsDigest(handoff.OutageDigest) || !IsDigest(handoff.RenderDigest)
            || handoff.Payments.Receipt.Operation == Guid.Empty || handoff.Payments.Reversal.Operation == Guid.Empty
            || handoff.Payments.Reversal.Reverses != handoff.Payments.Receipt.Operation)
            throw new InvalidDataException("The recovery handoff does not match this drill and verified deployment.");
        return (handoff, transport);
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Char.IsAsciiHexDigitUpper);

    private static string ArchivedContentsDigest(IEnumerable<CapturedRestoreRow> rows)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows.Select(row => row.Backup))));

    private static string OutageFingerprint(IEnumerable<CapturedRestoreRow> rows)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            rows.Select(row => new { Row = row.Backup, Version = row.ETag.ToString() }))));

    private sealed record RetainedRestoreHandoff(int Version, string Run, string Commit, long Invoice,
        RetainedInvoiceBlobReceipt Copy, Guid ArchiveOperation, string ArchivedDigest, string OutageDigest, string RenderDigest,
        RestorePayment Payments);

    private sealed record RetainedCleanupReceipt(int Version, string Run, string Commit, long Invoice,
        RetainedInvoiceBlobReceipt Copy, RetainedInvoiceBlobReceipt Transport);
}
