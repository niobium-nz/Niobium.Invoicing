using System.Globalization;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Niobium.Invoicing.Deployment.Tests;

internal sealed record RetainedInvoiceBlobReceipt(Guid Fixture, string StorageAccount, string ContainerETag,
    DateTimeOffset ContainerLastModified, string BlobETag, DateTimeOffset Cutoff, string Sha256, bool KeepContainer = false);

internal sealed class RetainedInvoiceBlob(BlobServiceClient storage, RetainedInvoiceBlobReceipt receipt) : IAsyncDisposable
{
    private const string BlobName = "invoice.json";
    private bool transferred;

    public RetainedInvoiceBlobReceipt Receipt { get; } = receipt;

    public static async Task<RetainedInvoiceBlob> Store(BlobServiceClient storage, byte[] contents, DateTimeOffset cutoff,
        Guid? identity = null, bool retryEmptyContainer = false)
    {
        if (cutoff == default || cutoff.Offset != TimeSpan.Zero)
            throw new InvalidDataException("The retained copy needs a verified UTC cutoff.");

        Guid fixture = identity ?? Guid.NewGuid();
        if (fixture == Guid.Empty)
            throw new InvalidDataException("The retained copy needs a fixture identity.");
        if (retryEmptyContainer && !identity.HasValue)
            throw new InvalidDataException("A resumable empty container needs a deterministic fixture identity.");
        string digest = Convert.ToHexString(SHA256.HashData(contents));
        BlobContainerClient container = GetContainer(storage, fixture);
        BlobContainerInfo? created = null;
        BlobContainerProperties? owned = null;
        RetainedInvoiceBlob? copy = null;
        bool uploadAttempted = false;
        try
        {
            Response<BlobContainerInfo>? creation = await container.CreateIfNotExistsAsync(PublicAccessType.None,
                metadata: new Dictionary<string, string> { ["fixture"] = fixture.ToString("N") });
            created = creation?.Value;
            if (created is null && !retryEmptyContainer)
                throw new InvalidOperationException("This recovery copy already exists.");
            owned = await ReadCreatedContainer(container, fixture, created)
                ?? throw new InvalidOperationException("The recovery container was not found after creation.");
            if (created is null)
            {
                await foreach (BlobItem _ in container.GetBlobsAsync())
                    throw new InvalidDataException("A recovery retry requires an owned empty container.");
            }
            BlobClient blob = container.GetBlobClient(BlobName);
            uploadAttempted = true;
            Response<BlobContentInfo> stored = await blob.UploadAsync(BinaryData.FromBytes(contents), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                Metadata = new Dictionary<string, string>
                {
                    ["cutoffutc"] = Format(cutoff),
                    ["sha256"] = digest,
                    ["keepcontainer"] = retryEmptyContainer ? "1" : "0",
                },
            });
            if (!HasObservedVersion(stored.Value.ETag))
                throw new InvalidOperationException("The retained Blob must have a concrete version.");

            RetainedInvoiceBlobReceipt captured = new(fixture, storage.AccountName, owned.ETag.ToString(),
                owned.LastModified, stored.Value.ETag.ToString(), cutoff, digest, retryEmptyContainer);
            copy = new(storage, captured);
            _ = await Read(storage, fixture, captured);
            return copy;
        }
        catch (Exception failure)
        {
            try
            {
                if (copy is not null && created is not null)
                    await copy.DisposeAsync();
                else if (created is not null && !uploadAttempted && !retryEmptyContainer)
                {
                    // An attempted upload may still commit after returning a failure.
                    // Empty-container cleanup is safe only before the first upload attempt.
                    BlobContainerProperties? cleanup = owned ?? await ReadCreatedContainer(container, fixture, created);
                    if (cleanup is not null)
                        await RemoveEmptyContainer(container, fixture, cleanup.ETag, cleanup.LastModified);
                }
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Retaining or cleaning the test copy failed.", failure, cleanupFailure);
            }
            throw;
        }
    }

    public static async Task<RetainedInvoiceBlob?> Observe(BlobServiceClient storage, Guid fixture, int maximumBytes)
    {
        BlobContainerClient container = GetContainer(storage, fixture);
        BlobContainerProperties? owned = await ReadOwnedContainer(container, fixture);
        if (owned is null)
            return null;
        BlobProperties blob;
        try
        {
            blob = (await container.GetBlobClient(BlobName).GetPropertiesAsync()).Value;
        }
        catch (RequestFailedException failure) when (failure.Status == 404)
        {
            // An absent observation cannot establish the outcome of an earlier upload.
            return null;
        }
        if (blob.ContentLength <= 0 || blob.ContentLength > maximumBytes
            || !blob.Metadata.TryGetValue("cutoffutc", out string? value)
            || !DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset cutoff)
            || !blob.Metadata.TryGetValue("sha256", out string? digest))
            throw new InvalidDataException("The observed recovery handoff has invalid metadata.");
        return new(storage, new(fixture, storage.AccountName, owned.ETag.ToString(), owned.LastModified,
            blob.ETag.ToString(), cutoff, digest, KeepContainer(blob.Metadata)));
    }

    public static async Task<byte[]> Read(BlobServiceClient storage, Guid expectedFixture, RetainedInvoiceBlobReceipt receipt)
    {
        BlobContainerClient container = OpenContainer(storage, expectedFixture, receipt);
        BlobContainerProperties owned = await ReadOwnedContainer(container, expectedFixture)
            ?? throw new InvalidOperationException("The recovery container is missing.");
        VerifyContainerVersion(owned, new ETag(receipt.ContainerETag), receipt.ContainerLastModified);
        BlobClient blob = container.GetBlobClient(BlobName);
        Response<BlobDownloadResult> downloaded = await blob.DownloadContentAsync(new BlobDownloadOptions
        {
            Conditions = new BlobRequestConditions { IfMatch = new ETag(receipt.BlobETag) },
        });
        IDictionary<string, string> metadata = downloaded.Value.Details.Metadata;
        if (!metadata.TryGetValue("cutoffutc", out string? cutoff) || cutoff != Format(receipt.Cutoff)
            || !metadata.TryGetValue("sha256", out string? digest) || digest != receipt.Sha256
            || KeepContainer(metadata) != receipt.KeepContainer)
            throw new InvalidDataException("The retained copy must match the recorded cutoff and digest.");
        byte[] contents = downloaded.Value.Content.ToArray();
        if (Convert.ToHexString(SHA256.HashData(contents)) != receipt.Sha256)
            throw new InvalidDataException("The retained Blob must match the committed capture.");
        return contents;
    }

    public static async Task Remove(BlobServiceClient storage, Guid expectedFixture, RetainedInvoiceBlobReceipt receipt)
    {
        BlobContainerClient container = OpenContainer(storage, expectedFixture, receipt);
        BlobContainerProperties? owned = await ReadOwnedContainer(container, expectedFixture);
        if (owned is null)
            return;
        VerifyContainerVersion(owned, new ETag(receipt.ContainerETag), receipt.ContainerLastModified);
        BlobClient blob = container.GetBlobClient(BlobName);
        try
        {
            await blob.DeleteIfExistsAsync(conditions: new BlobRequestConditions { IfMatch = new ETag(receipt.BlobETag) });
        }
        catch (RequestFailedException failure) when (failure.Status == 412)
        {
            // A retry may see a Blob already removed by the preceding attempt.
            bool exists = await blob.ExistsAsync();
            if (exists)
                throw;
        }
        if (!receipt.KeepContainer)
            await RemoveEmptyContainer(container, expectedFixture, owned.ETag, owned.LastModified);
    }

    public void TransferOwnership() => transferred = true;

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
        return GetContainer(storage, expectedFixture);
    }

    private static BlobContainerClient GetContainer(BlobServiceClient storage, Guid fixture)
        => storage.GetBlobContainerClient($"invoice-restore-{fixture:N}");

    private static string Format(DateTimeOffset cutoff) => cutoff.ToString("O", CultureInfo.InvariantCulture);

    private static bool KeepContainer(IDictionary<string, string> metadata)
        => metadata.TryGetValue("keepcontainer", out string? value) && value == "1";

    private static bool HasObservedVersion(ETag version) => version != ETag.All && !String.IsNullOrWhiteSpace(version.ToString());

    private static async Task<BlobContainerProperties?> ReadCreatedContainer(BlobContainerClient container, Guid fixture,
        BlobContainerInfo? created)
    {
        BlobContainerProperties? owned = await ReadOwnedContainer(container, fixture);
        if (owned is not null && created is not null && HasObservedVersion(created.ETag) && created.LastModified != default)
            VerifyContainerVersion(owned, created.ETag, created.LastModified);
        return owned;
    }

    private static async Task<BlobContainerProperties?> ReadOwnedContainer(BlobContainerClient container, Guid fixture)
    {
        try
        {
            BlobContainerProperties result = (await container.GetPropertiesAsync()).Value;
            if (result.PublicAccess != PublicAccessType.None || !result.Metadata.TryGetValue("fixture", out string? owner)
                || owner != fixture.ToString("N") || !HasObservedVersion(result.ETag) || result.LastModified == default)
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

    private static async Task RemoveEmptyContainer(BlobContainerClient container, Guid fixture, ETag version, DateTimeOffset lastModified)
    {
        BlobContainerProperties? current = await ReadOwnedContainer(container, fixture);
        if (current is null)
            return;
        VerifyContainerVersion(current, version, lastModified);
        await foreach (BlobItem _ in container.GetBlobsAsync())
            throw new InvalidDataException("The private recovery container still has Blob data.");
        await container.DeleteIfExistsAsync(new BlobRequestConditions { IfUnmodifiedSince = lastModified });
    }
}
