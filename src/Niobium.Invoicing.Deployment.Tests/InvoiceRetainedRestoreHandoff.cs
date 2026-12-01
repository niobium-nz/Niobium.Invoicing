using System.Globalization;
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
    private const string RecoveryHandoffDigestSetting = "TEST_RECOVERY_DRILL_HANDOFF_DIGEST";
    private const string RecoveryInvoiceSetting = "TEST_RECOVERY_DRILL_INVOICE";
    private const string RetainedRestoreReportName = "test-invoice-retained-restore.json";
    private const int maximumRecoveryMetadataBytes = 16384;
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
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(handoff);
        await using RetainedInvoiceBlob stored = await RetainedInvoiceBlob.Store(RecoveryBlobStorage(), data, copy.Cutoff,
            RecoveryScope(handoff.Run, "handoff"));
        string directory = Path.Combine(Required("GITHUB_WORKSPACE"), "artifacts", "deployed");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "test-invoice-retained-capture.json"),
            JsonSerializer.Serialize(new { cutoffUtc = copy.Cutoff, commit = handoff.Commit,
                handoffDigest = stored.Receipt.Sha256, invoice = handoff.Invoice }));
        stored.TransferOwnership();
    }

    private static async Task RestoreRetainedHandoff()
    {
        await VerifiedTestFunctionApp();
        BlobServiceClient storage = RecoveryBlobStorage();
        bool cleanup = recoveryDrill == RecoveryDrillPhase.Cleanup;
        long cleanupInvoice = 0;
        bool resumed;
        if (cleanup)
        {
            string invoiceSetting = Required(RecoveryInvoiceSetting);
            bool hasCapturedInvoice = long.TryParse(invoiceSetting, NumberStyles.None, CultureInfo.InvariantCulture, out cleanupInvoice);
            if (!hasCapturedInvoice || cleanupInvoice <= 0)
                throw new InvalidDataException("Cleanup requires the captured TEST invoice ID.");
            resumed = await ResumeCleanup(storage, cleanupInvoice);
        }
        else
            resumed = await ReplayVerifiedRestore(storage);
        if (resumed)
            return;

        var (handoff, transport) = await ReadRetainedHandoff(storage);
        if (cleanup && handoff.Invoice != cleanupInvoice)
            throw new InvalidDataException("The cleanup invoice must match the verified capture.");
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
        await RecordAfterVerifiedRestore(VerifyRestore, RecordReport);

        async Task<RestoreReport> VerifyRestore()
        {
            _ = BackupAgeAtOutage(handoff.Copy.Cutoff, DateTimeOffset.UtcNow, minimumRetainedAge);
            RestoreRendering render = new(await ReadExistingTestFunctionKey(), Convert.FromHexString(handoff.RenderDigest));
            RestoreFixture fixture = new(handoff.Invoice, handoff.Copy.Cutoff, snapshot, captured, outage,
                revisions, handoff.Payments, render);
            return await RestorePreparedInvoice(fixture, ReadCopy, requireAgedCopy: true);
        }

        async Task RecordReport(RestoreReport report)
        {
            RetainedRecoveryEvidence evidence = JsonSerializer.Deserialize<RetainedRecoveryEvidence>(
                report.Contents, recoveryReportJson) ?? throw new InvalidDataException("The restore report is missing.");
            VerifiedRestoreReport verified = new(1, handoff.Run, handoff.Commit, transport.Receipt.Sha256, evidence);
            _ = await RetainedInvoiceBlob.Store(storage, JsonSerializer.SerializeToUtf8Bytes(verified),
                handoff.Copy.Cutoff, RecoveryScope(handoff.Run, "report"));
            await WriteRestoreReport(report);
        }

        async Task RemoveVerifiedFixture(List<CapturedRestoreRow> observed)
        {
            await RequireCompleteRecoveryRows(observed, handoff.Invoice);
            RetainedInvoiceBlob? report = await RetainedInvoiceBlob.Observe(storage, RecoveryScope(handoff.Run, "report"),
                maximumRecoveryMetadataBytes);
            RecoveryCleanupRow[] plannedRows = observed.Select(row =>
                new RecoveryCleanupRow(row.Backup.TableName, row.Backup.Partition, row.Backup.Row, row.ETag.ToString())).ToArray();
            RetainedCleanupReceipt planned = new(2, handoff.Run, handoff.Commit, handoff.Invoice, handoff.Copy, transport.Receipt,
                report?.Receipt, plannedRows);
            byte[] plan = JsonSerializer.SerializeToUtf8Bytes(planned);
            if (plan.Length > maximumRecoveryMetadataBytes)
                throw new InvalidDataException("The cleanup plan exceeds the replay limit.");
            RetainedInvoiceBlob receipt = await RetainedInvoiceBlob.Store(storage, plan,
                DateTimeOffset.UtcNow, RecoveryScope(handoff.Run, "cleanup"), cleanupPlan: true);
            await FinishCleanup(storage, planned, receipt);
        }
    }

    private static async Task<bool> ReplayVerifiedRestore(BlobServiceClient storage)
    {
        string run = Required(RecoveryRunSetting);
        Guid fixture = RecoveryScope(run, "report");
        RetainedInvoiceBlob? saved = await RetainedInvoiceBlob.Observe(storage, fixture, maximumRecoveryMetadataBytes);
        if (saved is null)
            return false;
        byte[] payload = await RetainedInvoiceBlob.Read(storage, fixture, saved.Receipt);
        VerifiedRestoreReport? report = JsonSerializer.Deserialize<VerifiedRestoreReport>(payload);
        if (report is not { Version: 1, Evidence.UsedHandoff: true, Evidence.RestoreEvidence: { Schema: 1, Completed: true, Environment: "test" } }
            || report.Run != run || report.Commit != verifiedTestCommit || report.Evidence.RestoreEvidence.Commit != verifiedTestCommit
            || report.HandoffDigest != Required(RecoveryHandoffDigestSetting) || report.Evidence.CutoffUtc != saved.Receipt.Cutoff)
            throw new InvalidDataException("The saved restore report must match the verified capture.");
        _ = BackupAgeAtOutage(report.Evidence.CutoffUtc, report.Evidence.OutageUtc, minimumRetainedAge);
        await WriteRestoreReport(new(RetainedRestoreReportName, JsonSerializer.Serialize(report.Evidence, recoveryReportJson)));
        return true;
    }

    private static async Task<bool> ResumeCleanup(BlobServiceClient storage, long invoice)
    {
        string run = Required(RecoveryRunSetting);
        string digest = Required(RecoveryHandoffDigestSetting);
        if (!IsDigest(digest))
            throw new InvalidDataException("Cleanup requires the capture job's handoff digest.");
        Guid fixture = RecoveryScope(run, "cleanup");
        RetainedInvoiceBlob? receipt = await RetainedInvoiceBlob.Observe(storage, fixture, maximumRecoveryMetadataBytes, cleanupPlan: true);
        if (receipt is null)
        {
            bool handoffRemains = await RetainedInvoiceBlob.HasDedicatedContainer(storage, RecoveryScope(run, "handoff"));
            if (handoffRemains)
                return false;
            bool snapshotRemains = await RetainedInvoiceBlob.HasDedicatedContainer(storage, RecoveryScope(run, "snapshot"));
            bool reportRemains = await RetainedInvoiceBlob.HasDedicatedContainer(storage, RecoveryScope(run, "report"));
            if (snapshotRemains || reportRemains)
                throw new InvalidDataException("Private recovery containers remain without a cleanup plan.");
            // The final plan delete can commit without an acknowledgement. Check the
            // original capture's exact row scope before accepting a completed retry.
            await RequireRemovedRecoveryRows(invoice);
            return true;
        }
        byte[] payload = await RetainedInvoiceBlob.Read(storage, fixture, receipt.Receipt);
        RetainedCleanupReceipt? planned = JsonSerializer.Deserialize<RetainedCleanupReceipt>(payload);
        if (planned is not { Version: 2, Copy: not null, Transport: not null, Rows.Length: > 0 }
            || planned.Run != run || planned.Commit != verifiedTestCommit || planned.Invoice != invoice
            || planned.Copy.IsCleanupPlan || planned.Transport.IsCleanupPlan || planned.Report?.IsCleanupPlan == true
            || planned.Copy.Fixture != RecoveryScope(run, "snapshot")
            || planned.Transport.Fixture != RecoveryScope(run, "handoff")
            || planned.Transport.Sha256 != digest
            || (planned.Report is not null && planned.Report.Fixture != RecoveryScope(run, "report")))
            throw new InvalidDataException("The cleanup receipt must match the original verified capture.");
        await FinishCleanup(storage, planned, receipt);
        return true;
    }

    private static async Task FinishCleanup(BlobServiceClient storage, RetainedCleanupReceipt planned, RetainedInvoiceBlob receipt)
    {
        string owner = Invoice.BuildPartitionKey(biller);
        string invoiceKey = Invoice.BuildRowKey(planned.Invoice);
        RecoveryCleanupRow first = planned.Rows[0];
        if (first.TableName != nameof(Invoice) || first.Partition != owner || first.Row != invoiceKey
            || planned.Rows.Skip(1).Any(row => !OwnedDependency(row))
            || planned.Rows.Select(row => (row.TableName, row.Partition, row.Row)).Distinct().Count() != planned.Rows.Length)
            throw new InvalidDataException("The cleanup plan must address only distinct rows owned by the rehearsal.");

        List<CapturedRestoreRow> present = [];
        foreach (RecoveryCleanupRow row in planned.Rows)
        {
            TableClient table = tables.GetTableClient(row.TableName);
            NullableResponse<TableEntity> current = await table.GetEntityIfExistsAsync<TableEntity>(row.Partition, row.Row);
            if (!current.HasValue)
                continue;
            TableEntity entity = current.Value ?? throw new InvalidDataException("A planned recovery row needs a value.");
            Assert.AreEqual(row.ETag, entity.ETag.ToString(), "Cleanup requires the same planned version of every remaining row.");
            present.Add(CaptureRow(table, entity));
        }
        await RequireCompleteRecoveryRows(present, planned.Invoice);
        await RemoveRecoveryRows(present, []);
        await RequireRemovedRecoveryRows(planned.Invoice);
        await RetainedInvoiceBlob.Remove(storage, planned.Copy.Fixture, planned.Copy);
        await RetainedInvoiceBlob.Remove(storage, planned.Transport.Fixture, planned.Transport);
        if (planned.Report is not null)
            await RetainedInvoiceBlob.Remove(storage, planned.Report.Fixture, planned.Report);
        await receipt.DisposeAsync();

        bool OwnedDependency(RecoveryCleanupRow row) => row.TableName switch
        {
            nameof(InvoiceItem) => row.Partition == InvoiceItem.BuildPartitionKey(planned.Invoice),
            nameof(InvoiceRevision) or nameof(InvoiceRevisionPart) or InvoicePaymentFixture.PaymentsTable
                or InvoicePaymentFixture.PostingsTable or InvoicePaymentIndexFixture.Table => row.Partition == owner,
            _ => false,
        };
    }

    private static async Task RequireRemovedRecoveryRows(long invoice)
    {
        NullableResponse<TableEntity> parent = await tables.GetTableClient(nameof(Invoice)).GetEntityIfExistsAsync<TableEntity>(
            Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoice));
        Assert.IsFalse(parent.HasValue, "Cleanup requires the rehearsal invoice to be removed.");
        await RequireCompleteRecoveryRows([], invoice);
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

    internal static async Task RecordAfterVerifiedRestore<T>(Func<Task<T>> verifyRestore, Func<T, Task> record)
    {
        T verified = await verifyRestore();
        await record(verified);
    }

    private static async Task<(RetainedRestoreHandoff Handoff, RetainedInvoiceBlob Transport)> ReadRetainedHandoff(BlobServiceClient storage)
    {
        string run = Required(RecoveryRunSetting);
        string digest = Required(RecoveryHandoffDigestSetting);
        if (!IsDigest(digest))
            throw new InvalidDataException("The retained handoff needs the capture job's digest.");
        Guid fixture = RecoveryScope(run, "handoff");
        RetainedInvoiceBlob transport = await RetainedInvoiceBlob.Observe(storage, fixture, maximumRecoveryMetadataBytes)
            ?? throw new InvalidDataException("The recovery handoff is missing.");
        if (transport.Receipt.Sha256 != digest)
            throw new InvalidDataException("The private handoff must match the capture job's digest.");
        byte[] contents = await RetainedInvoiceBlob.Read(storage, fixture, transport.Receipt);
        return (ParseRetainedHandoff(contents, run), transport);
    }

    private static RetainedRestoreHandoff ParseRetainedHandoff(byte[] contents, string run)
    {
        if (contents.Length is <= 0 or > maximumRecoveryMetadataBytes)
            throw new InvalidDataException("The recovery handoff has an invalid size.");
        RetainedRestoreHandoff? handoff = JsonSerializer.Deserialize<RetainedRestoreHandoff>(contents);
        if (handoff is not { Version: 2, Copy: not null, Payments.Receipt: not null, Payments.Reversal: not null }
            || handoff.Run != run || handoff.Commit != verifiedTestCommit
            || handoff.Invoice <= 0 || handoff.Copy.IsCleanupPlan || handoff.Copy.Fixture != RecoveryScope(handoff.Run, "snapshot")
            || handoff.ArchiveOperation == Guid.Empty || !IsDigest(handoff.ArchivedDigest)
            || !IsDigest(handoff.OutageDigest) || !IsDigest(handoff.RenderDigest)
            || handoff.Payments.Receipt.Operation == Guid.Empty || handoff.Payments.Reversal.Operation == Guid.Empty
            || handoff.Payments.Reversal.Reverses != handoff.Payments.Receipt.Operation)
            throw new InvalidDataException("The recovery handoff does not match this drill and verified deployment.");
        return handoff;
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

    private sealed record VerifiedRestoreReport(int Version, string Run, string Commit, string HandoffDigest, RetainedRecoveryEvidence Evidence);

    private sealed record RetainedCleanupReceipt(int Version, string Run, string Commit, long Invoice,
        RetainedInvoiceBlobReceipt Copy, RetainedInvoiceBlobReceipt Transport, RetainedInvoiceBlobReceipt? Report,
        RecoveryCleanupRow[] Rows);

    private sealed record RecoveryCleanupRow(string TableName, string Partition, string Row, string ETag);
}
