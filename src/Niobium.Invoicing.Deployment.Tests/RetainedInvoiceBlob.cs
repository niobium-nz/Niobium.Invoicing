using System.Globalization;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Niobium.Invoicing.Deployment.Tests;

internal sealed record RetainedInvoiceBlobReceipt(Guid Fixture, string StorageAccount, string ContainerETag,
    DateTimeOffset ContainerLastModified, string BlobETag, DateTimeOffset Cutoff, string Sha256, bool IsCleanupPlan = false);

internal sealed class RetainedInvoiceBlob(BlobServiceClient storage, RetainedInvoiceBlobReceipt receipt) : IAsyncDisposable
{
    private const string BlobName = "invoice.json";
    private const string CleanupPlansContainer = "invoice-recovery-cleanup-plans";
    private bool transferred;

    public RetainedInvoiceBlobReceipt Receipt { get; } = receipt;

    public static async Task<RetainedInvoiceBlob> Store(BlobServiceClient storage, byte[] contents, DateTimeOffset cutoff,
        Guid? identity = null, bool cleanupPlan = false, bool preservationOnly = false, CancellationToken cancellationToken = default)
    {
        if (preservationOnly && (storage.AccountName != "niobiuminvoicingstdtest" || cleanupPlan || !identity.HasValue || contents.Length > 65536))
            throw new InvalidDataException("Wrong bounded private TEST preservation target.");
        if (cutoff == default || cutoff.Offset != TimeSpan.Zero)
            throw new InvalidDataException("The retained copy needs a verified UTC cutoff.");

        Guid fixture = identity ?? Guid.NewGuid();
        if (fixture == Guid.Empty)
            throw new InvalidDataException("The retained copy needs a fixture identity.");
        if (cleanupPlan && !identity.HasValue)
            throw new InvalidDataException("A cleanup plan needs a deterministic attempt identity.");
        string digest = Convert.ToHexString(SHA256.HashData(contents));
        BlobContainerClient container = GetContainer(storage, fixture, cleanupPlan);
        string owner = ContainerOwner(fixture, cleanupPlan);
        BlobContainerInfo? created = null;
        BlobContainerProperties? owned = null;
        RetainedInvoiceBlob? copy = null;
        bool uploadAttempted = false;
        BlobClient blob = GetBlob(container, fixture, cleanupPlan);
        try
        {
            if (!preservationOnly)
            {
                await DeployedInvoiceTests.RequireRetainedTestReleaseAsync();
                Remember(container,blob,false);
            }
            Response<BlobContainerInfo>? creation = await container.CreateIfNotExistsAsync(PublicAccessType.None,
                metadata: new Dictionary<string, string> { ["fixture"] = owner }, cancellationToken: cancellationToken);
            created = creation?.Value;
            if (created is null && !cleanupPlan)
                throw new InvalidOperationException("This recovery copy already exists.");
            owned = await ReadCreatedContainer(container, owner, created, cancellationToken)
                ?? throw new InvalidOperationException("The recovery container was not found after creation.");
            if (!preservationOnly) await DeployedInvoiceTests.RequireRetainedTestReleaseAsync();
            uploadAttempted = true;
            Response<BlobContentInfo> stored = await blob.UploadAsync(BinaryData.FromBytes(contents), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                Metadata = new Dictionary<string, string>
                {
                    ["cutoffutc"] = Format(cutoff),
                    ["sha256"] = digest,
                    ["cleanupplan"] = cleanupPlan ? "1" : "0",
                },
            }, cancellationToken);
            if (!HasObservedVersion(stored.Value.ETag))
                throw new InvalidOperationException("The retained Blob must have a concrete version.");

            RetainedInvoiceBlobReceipt captured = new(fixture, storage.AccountName, owned.ETag.ToString(),
                owned.LastModified, stored.Value.ETag.ToString(), cutoff, digest, cleanupPlan);
            copy = new(storage, captured);
            _ = await Read(storage, fixture, captured, cancellationToken);
            if (!preservationOnly) Remember(container,blob,true);
            return copy;
        }
        catch (Exception failure)
        {
            // Drift custody is preservation-only. A lost acknowledgement or
            // failed readback leaves the narrow private object/container intact.
            if (preservationOnly) throw;
            try
            {
                if (copy is not null && created is not null && !cleanupPlan)
                    await copy.DisposeAsync();
                else if (created is not null && !uploadAttempted && !cleanupPlan)
                {
                    // An attempted upload may still commit after returning a failure.
                    // Empty-container cleanup is safe only before the first upload attempt.
                    BlobContainerProperties? cleanup = owned ?? await ReadCreatedContainer(container, owner, created);
                    if (cleanup is not null)
                    {
                        await RemoveEmptyContainer(container, owner, cleanup.ETag, cleanup.LastModified);
                        Forget(container,blob);
                    }
                }
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Retaining or cleaning the test copy failed.", failure, cleanupFailure);
            }
            throw;
        }
    }

    public static async Task<RetainedInvoiceBlob?> Observe(BlobServiceClient storage, Guid fixture, int maximumBytes, bool cleanupPlan = false)
    {
        BlobContainerClient container = GetContainer(storage, fixture, cleanupPlan);
        BlobContainerProperties? owned = await ReadOwnedContainer(container, ContainerOwner(fixture, cleanupPlan));
        if (owned is null)
            return null;
        BlobProperties blob;
        try
        {
            blob = (await GetBlob(container, fixture, cleanupPlan).GetPropertiesAsync()).Value;
        }
        catch (RequestFailedException failure) when (failure.Status == 404)
        {
            // An absent observation cannot establish the outcome of an earlier upload.
            return null;
        }
        if (blob.ContentLength <= 0 || blob.ContentLength > maximumBytes
            || !blob.Metadata.TryGetValue("cutoffutc", out string? value)
            || !DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset cutoff)
            || !blob.Metadata.TryGetValue("sha256", out string? digest) || IsPlan(blob.Metadata) != cleanupPlan)
            throw new InvalidDataException("The observed recovery handoff has invalid metadata.");
        return new(storage, new(fixture, storage.AccountName, owned.ETag.ToString(), owned.LastModified,
            blob.ETag.ToString(), cutoff, digest, cleanupPlan));
    }

    public static async Task<bool> HasDedicatedContainer(BlobServiceClient storage, Guid fixture)
        => await ReadOwnedContainer(GetContainer(storage, fixture, false), ContainerOwner(fixture, false)) is not null;

    public static async Task<byte[]> Read(BlobServiceClient storage, Guid expectedFixture, RetainedInvoiceBlobReceipt receipt, CancellationToken cancellationToken = default)
    {
        BlobContainerClient container = OpenContainer(storage, expectedFixture, receipt);
        BlobContainerProperties owned = await ReadOwnedContainer(container, ContainerOwner(expectedFixture, receipt.IsCleanupPlan), cancellationToken)
            ?? throw new InvalidOperationException("The recovery container is missing.");
        VerifyContainerVersion(owned, new ETag(receipt.ContainerETag), receipt.ContainerLastModified);
        BlobClient blob = GetBlob(container, expectedFixture, receipt.IsCleanupPlan);
        Response<BlobDownloadResult> downloaded = await blob.DownloadContentAsync(new BlobDownloadOptions
        {
            Conditions = new BlobRequestConditions { IfMatch = new ETag(receipt.BlobETag) },
        }, cancellationToken);
        IDictionary<string, string> metadata = downloaded.Value.Details.Metadata;
        if (!metadata.TryGetValue("cutoffutc", out string? cutoff) || cutoff != Format(receipt.Cutoff)
            || !metadata.TryGetValue("sha256", out string? digest) || digest != receipt.Sha256
            || IsPlan(metadata) != receipt.IsCleanupPlan)
            throw new InvalidDataException("The retained copy must match the recorded cutoff and digest.");
        byte[] contents = downloaded.Value.Content.ToArray();
        if (Convert.ToHexString(SHA256.HashData(contents)) != receipt.Sha256)
            throw new InvalidDataException("The retained Blob must match the committed capture.");
        return contents;
    }

    public static async Task Remove(BlobServiceClient storage, Guid expectedFixture, RetainedInvoiceBlobReceipt receipt)
    {
        BlobContainerClient container = OpenContainer(storage, expectedFixture, receipt);
        string owner = ContainerOwner(expectedFixture, receipt.IsCleanupPlan);
        BlobContainerProperties? owned = await ReadOwnedContainer(container, owner);
        BlobClient blob = GetBlob(container, expectedFixture, receipt.IsCleanupPlan);
        if (owned is null)
        {
            Forget(container,blob);
            return;
        }
        VerifyContainerVersion(owned, new ETag(receipt.ContainerETag), receipt.ContainerLastModified);
        try
        {
            await DeployedInvoiceTests.RequireRetainedTestReleaseAsync();
            await blob.DeleteIfExistsAsync(conditions: new BlobRequestConditions { IfMatch = new ETag(receipt.BlobETag) });
        }
        catch (RequestFailedException failure) when (failure.Status == 412)
        {
            // A retry may see a Blob already removed by the preceding attempt.
            bool exists = await blob.ExistsAsync();
            if (exists)
                throw;
        }
        if (!receipt.IsCleanupPlan)
            await RemoveEmptyContainer(container, owner, owned.ETag, owned.LastModified);
        Forget(container,blob);
    }

    public void TransferOwnership()
    {
        transferred = true;
        // Existing authenticated split-recovery handoff owns this retained
        // object. No ordinary cleanup or drift receipt should claim it again.
        BlobContainerClient container = GetContainer(storage,Receipt.Fixture,Receipt.IsCleanupPlan);
        Forget(container,GetBlob(container,Receipt.Fixture,Receipt.IsCleanupPlan));
    }

    private static void Remember(BlobContainerClient container,BlobClient blob,bool acknowledged)
        => DeployedInvoiceTests.RememberRawCleanup("RecoveryBlob",container.Name,blob.Name,"recovery-object",acknowledged);
    private static void Forget(BlobContainerClient container,BlobClient blob)
        => DeployedInvoiceTests.ForgetRawCleanup("RecoveryBlob",container.Name,blob.Name,"recovery-object");

    public async ValueTask DisposeAsync()
    {
        if (!transferred)
            await Remove(storage, Receipt.Fixture, Receipt);
    }

    private static BlobContainerClient OpenContainer(BlobServiceClient storage, Guid expectedFixture, RetainedInvoiceBlobReceipt receipt)
    {
        if (expectedFixture == Guid.Empty || receipt.Fixture != expectedFixture || receipt.StorageAccount != storage.AccountName
            || !HasObservedVersion(new ETag(receipt.ContainerETag)) || receipt.ContainerLastModified == default
            || !HasObservedVersion(new ETag(receipt.BlobETag)) || receipt.Cutoff == default || receipt.Cutoff.Offset != TimeSpan.Zero
            || receipt.Sha256 is not { Length: 64 } || !receipt.Sha256.All(Char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("The recovery receipt does not match the expected fixture and storage account.");
        return GetContainer(storage, expectedFixture, receipt.IsCleanupPlan);
    }

    private static BlobContainerClient GetContainer(BlobServiceClient storage, Guid fixture, bool cleanupPlan)
        => storage.GetBlobContainerClient(cleanupPlan ? CleanupPlansContainer : $"invoice-restore-{fixture:N}");

    private static BlobClient GetBlob(BlobContainerClient container, Guid fixture, bool cleanupPlan)
        => container.GetBlobClient(cleanupPlan ? $"{fixture:N}.json" : BlobName);

    private static string ContainerOwner(Guid fixture, bool cleanupPlan)
        => cleanupPlan ? CleanupPlansContainer : fixture.ToString("N");

    private static string Format(DateTimeOffset cutoff) => cutoff.ToString("O", CultureInfo.InvariantCulture);

    private static bool IsPlan(IDictionary<string, string> metadata)
        => metadata.TryGetValue("cleanupplan", out string? value) && value == "1";

    private static bool HasObservedVersion(ETag version) => version != ETag.All && !String.IsNullOrWhiteSpace(version.ToString());

    private static async Task<BlobContainerProperties?> ReadCreatedContainer(BlobContainerClient container, string owner,
        BlobContainerInfo? created, CancellationToken cancellationToken = default)
    {
        BlobContainerProperties? owned = await ReadOwnedContainer(container, owner, cancellationToken);
        if (owned is not null && created is not null && HasObservedVersion(created.ETag) && created.LastModified != default)
            VerifyContainerVersion(owned, created.ETag, created.LastModified);
        return owned;
    }

    private static async Task<BlobContainerProperties?> ReadOwnedContainer(BlobContainerClient container, string owner, CancellationToken cancellationToken = default)
    {
        try
        {
            BlobContainerProperties result = (await container.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
            if (result.PublicAccess != PublicAccessType.None || !result.Metadata.TryGetValue("fixture", out string? observedOwner)
                || observedOwner != owner || !HasObservedVersion(result.ETag) || result.LastModified == default)
                throw new InvalidDataException("The private recovery container must belong to this drill and have an observed version.");
            return result;
        }
        catch (RequestFailedException failure) when (failure.Status == 404) { return null; }
    }

    private static void VerifyContainerVersion(BlobContainerProperties observed, ETag expected, DateTimeOffset lastModified)
    {
        if (observed.ETag != expected || observed.LastModified != lastModified)
            throw new InvalidDataException("The private container must retain its observed version.");
    }

    private static async Task RemoveEmptyContainer(BlobContainerClient container, string owner, ETag version, DateTimeOffset lastModified)
    {
        BlobContainerProperties? current = await ReadOwnedContainer(container, owner);
        if (current is null)
            return;
        VerifyContainerVersion(current, version, lastModified);
        await foreach (BlobItem _ in container.GetBlobsAsync())
            throw new InvalidDataException("The private recovery container still has Blob data.");
        await DeployedInvoiceTests.RequireRetainedTestReleaseAsync();
        await container.DeleteIfExistsAsync(new BlobRequestConditions { IfUnmodifiedSince = lastModified });
    }
}
