using System.Globalization;
using System.Security.Cryptography;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private sealed class RetainedInvoiceBlob(BlobContainerClient container, BlobContainerProperties ownedContainer,
        BlobClient blob, ETag blobVersion, DateTimeOffset cutoff, byte[] digest) : IAsyncDisposable
    {
        public static async Task<RetainedInvoiceBlob> Store(byte[] contents, DateTimeOffset cutoff, byte[] digest)
        {
            string account = Required("TEST_STORAGE_ACCOUNT");
            Assert.AreEqual($"{account}.table.core.windows.net", tables.Uri.Host);
            Assert.IsTrue(account.EndsWith("test", StringComparison.Ordinal), "The copy belongs to the test data account.");
            string fixture = Guid.NewGuid().ToString("N");
            string name = $"invoice-restore-{fixture}";
            BlobClientOptions options = new();
            options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
            options.Retry.MaxRetries = 2;
            BlobContainerClient container = new(new Uri($"https://{account}.blob.core.windows.net/{name}"),
                new StorageSharedKeyCredential(account, Required("TEST_STORAGE_KEY")), options);
            BlobContainerInfo? created = null;
            BlobContainerProperties? properties = null;
            try
            {
                Response<BlobContainerInfo>? creation = await container.CreateIfNotExistsAsync(PublicAccessType.None,
                    metadata: new Dictionary<string, string> { ["fixture"] = fixture });
                created = creation?.Value;
                properties = await ReadOwnedContainer(container, fixture, created)
                    ?? throw new InvalidOperationException("The drill's recovery container was not found after creation.");
                Assert.AreEqual(PublicAccessType.None, properties.PublicAccess, "The recovery container must be private.");
                BlobClient blob = container.GetBlobClient("invoice.json");
                Response<BlobContentInfo> stored = await blob.UploadAsync(BinaryData.FromBytes(contents), new BlobUploadOptions
                {
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                    Metadata = new Dictionary<string, string>
                    {
                        ["cutoffutc"] = cutoff.ToString("O", CultureInfo.InvariantCulture),
                        ["sha256"] = Convert.ToHexString(digest),
                    },
                });
                Assert.IsTrue(HasObservedVersion(stored.Value.ETag), "The retained Blob must have a concrete version.");
                RetainedInvoiceBlob copy = new(container, properties, blob, stored.Value.ETag, cutoff, digest);
                _ = await copy.Read();
                return copy;
            }
            catch (Exception failure)
            {
                try
                {
                    // Creation or the first read may have succeeded without returning a usable response.
                    BlobContainerProperties? cleanup = properties ?? await ReadOwnedContainer(container, fixture, created);
                    if (cleanup is not null)
                        await DeleteContainer(container, cleanup);
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException("Retaining or cleaning the test copy failed.", failure, cleanupFailure);
                }
                throw;
            }
        }

        public async Task<byte[]> Read()
        {
            Response<BlobDownloadResult> downloaded = await blob.DownloadContentAsync(new BlobDownloadOptions
            {
                Conditions = new BlobRequestConditions { IfMatch = blobVersion },
            });
            IDictionary<string, string> metadata = downloaded.Value.Details.Metadata;
            Assert.IsTrue(metadata.TryGetValue("cutoffutc", out string? recordedCutoff)
                && recordedCutoff == cutoff.ToString("O", CultureInfo.InvariantCulture), "The backup must preserve the verified cutoff.");
            Assert.IsTrue(metadata.TryGetValue("sha256", out string? recordedDigest)
                && recordedDigest == Convert.ToHexString(digest), "The backup must preserve the expected digest.");
            byte[] contents = downloaded.Value.Content.ToArray();
            Assert.IsTrue(SHA256.HashData(contents).SequenceEqual(digest), "The retained backup must match the committed capture.");
            return contents;
        }

        public async ValueTask DisposeAsync() => await DeleteContainer(container, ownedContainer);

        private static bool HasObservedVersion(ETag version) => version != ETag.All && !String.IsNullOrWhiteSpace(version.ToString());

        private static async Task<BlobContainerProperties?> ReadOwnedContainer(BlobContainerClient container, string fixture,
            BlobContainerInfo? created)
        {
            try
            {
                BlobContainerProperties properties = (await container.GetPropertiesAsync()).Value;
                Assert.IsTrue(properties.Metadata.TryGetValue("fixture", out string? owner) && owner == fixture,
                    "The recovery container must belong to this drill.");
                Assert.IsTrue(HasObservedVersion(properties.ETag) && properties.LastModified != default,
                    "The owned recovery container needs a concrete version and modification time.");
                if (created is not null && HasObservedVersion(created.ETag) && created.LastModified != default)
                {
                    Assert.AreEqual(created.ETag, properties.ETag, "The container must retain the acknowledged creation version.");
                    Assert.AreEqual(created.LastModified, properties.LastModified, "The container must retain the acknowledged modification time.");
                }
                return properties;
            }
            catch (RequestFailedException failure) when (failure.Status == 404) { return null; }
        }

        private static async Task DeleteContainer(BlobContainerClient container, BlobContainerProperties owned)
        {
            try
            {
                BlobContainerProperties current = (await container.GetPropertiesAsync()).Value;
                Assert.AreEqual(owned.ETag, current.ETag, "Only the drill's observed recovery container can be deleted.");
                await container.DeleteIfExistsAsync(new BlobRequestConditions { IfUnmodifiedSince = owned.LastModified });
            }
            catch (RequestFailedException failure) when (failure.Status == 404) { }
        }
    }
}
