using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private static RetainedInvoiceBlob? retainedRecoveryCopy;
    private static RetainedInvoiceBlob? retainedRecoveryHandoff;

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
        RetainedRestoreHandoff handoff = new(1, Required(RecoveryRunSetting), Required("TEST_EXPECTED_COMMIT"),
            fixture.Invoice, copy, archiveOperation, OutageFingerprint(fixture.OutageRows),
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
        RetainedRestoreHandoff handoff = await ReadRetainedHandoff();
        BlobServiceClient storage = RecoveryBlobStorage();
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

        TableEntity archivedInvoice = await Read(handoff.Invoice);
        VerifyOwnedRestoreInvoice(archivedInvoice, handoff.Invoice);
        InvoiceLifecycleSnapshot archivedCheckpoint = InvoiceCheckpoint.ReadEvidence(archivedInvoice);
        Assert.AreEqual<Guid?>(handoff.ArchiveOperation, archivedCheckpoint.SoftDeletion?.Operation);
        var history = await ReadHistory(handoff.Invoice, expectedLifecycleVersion: 4);
        Assert.IsTrue(history.Count == 8 && history[0].Revision.ID == archivedCheckpoint.HistoryRevision
            && history[1].Revision.ID == capturedCheckpoint.HistoryRevision,
            "The fixture must still have the capture followed by this drill's archive.");

        InvoiceRevision[] revisions = history.Skip(1).Select(entry => entry.Revision).ToArray();
        List<CapturedRestoreRow> outage = await CaptureOwnedRestoreRows(handoff.Invoice, archivedInvoice, revisions, handoff.Payments);
        byte[] retainedDependencies = JsonSerializer.SerializeToUtf8Bytes(rows.Skip(1));
        byte[] liveDependencies = JsonSerializer.SerializeToUtf8Bytes(outage.Skip(1).Select(row => row.Backup));
        Assert.IsTrue(retainedDependencies.AsSpan().SequenceEqual(liveDependencies),
            "Only the fixture's committed dependent rows may be restored.");
        List<CapturedRestoreRow> captured = [outage[0] with { Backup = rows[0] }, .. outage.Skip(1)];
        await CaptureRevision(history[0].Revision, outage);
        Assert.AreEqual(handoff.OutageDigest, OutageFingerprint(outage),
            "The live fixture rows and versions must match the archive observed by capture.");

        if (recoveryDrill == RecoveryDrillPhase.Cleanup)
        {
            ScheduleCleanup();
            return;
        }
        await ScheduleCleanupAfterRestore(VerifyRestore, ScheduleCleanup);

        async Task VerifyRestore()
        {
            _ = BackupAgeAtOutage(handoff.Copy.Cutoff, DateTimeOffset.UtcNow, minimumRetainedAge);
            RestoreRendering render = new(await ReadExistingTestFunctionKey(), Convert.FromHexString(handoff.RenderDigest));
            RestoreFixture fixture = new(handoff.Invoice, handoff.Copy.Cutoff, snapshot, captured, outage,
                revisions, handoff.Payments, render);
            await RestorePreparedInvoice(fixture, ReadCopy, requireAgedCopy: true);
        }

        void ScheduleCleanup()
        {
            invoices.Add((biller, handoff.Invoice));
            retainedRecoveryCopy = new(storage, handoff.Copy);
        }
    }

    internal static async Task ScheduleCleanupAfterRestore(Func<Task> verifyRestore, Action scheduleCleanup)
    {
        await verifyRestore();
        scheduleCleanup();
    }

    private static async Task<RetainedRestoreHandoff> ReadRetainedHandoff()
    {
        const int maximumBytes = 16384;
        byte[] contents;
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
            retainedRecoveryHandoff = await RetainedInvoiceBlob.Observe(storage, fixture, maximumBytes);
            if (retainedRecoveryHandoff.Receipt.Sha256 != digest)
                throw new InvalidDataException("The private handoff must match the capture job's digest.");
            contents = await RetainedInvoiceBlob.Read(storage, fixture, retainedRecoveryHandoff.Receipt);
        }
        RetainedRestoreHandoff? handoff = JsonSerializer.Deserialize<RetainedRestoreHandoff>(contents);
        if (handoff is not { Version: 1, Copy: not null, Payments.Receipt: not null, Payments.Reversal: not null }
            || handoff.Run != Required(RecoveryRunSetting) || handoff.Commit != verifiedTestCommit
            || handoff.Invoice <= 0
            || handoff.ArchiveOperation == Guid.Empty || !IsDigest(handoff.OutageDigest) || !IsDigest(handoff.RenderDigest)
            || handoff.Payments.Receipt.Operation == Guid.Empty || handoff.Payments.Reversal.Operation == Guid.Empty
            || handoff.Payments.Reversal.Reverses != handoff.Payments.Receipt.Operation)
            throw new InvalidDataException("The recovery handoff does not match this drill and verified deployment.");
        return handoff;
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Char.IsAsciiHexDigitUpper);

    private static string OutageFingerprint(IEnumerable<CapturedRestoreRow> rows)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            rows.Select(row => new { Row = row.Backup, Version = row.ETag.ToString() }))));

    private sealed record RetainedRestoreHandoff(int Version, string Run, string Commit, long Invoice,
        RetainedInvoiceBlobReceipt Copy, Guid ArchiveOperation, string OutageDigest, string RenderDigest,
        RestorePayment Payments);
}
