using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;
using Niobium.Database.StorageTable;

namespace Niobium.Invoicing.Server;

/// <summary>Only the digest is persisted; the random browser capability is returned once.</summary>
internal readonly record struct InvoiceVisualLinkKey(string Shard, string Digest)
{
    internal static (string Handle, InvoiceVisualLinkKey Key) Generate()
    {
        string handle = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (handle, FromHandle(handle)!.Value);
    }

    internal static InvoiceVisualLinkKey? FromHandle(string? handle)
    {
        if (handle is not { Length: 43 } || !handle.All(character =>
            Char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            return null;
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(handle)));
        return new(digest[..2], digest);
    }

    internal string Header => Digest + ".h";
    internal string Part(int index) => Digest + "." + index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
}

internal sealed record InvoiceVisualLinkEntry(Guid Biller, Guid Group, DateTimeOffset ExpiresAt,
    long? InvoiceId, string? PreviewHtml);

internal interface IInvoiceVisualLinkStore
{
    Task CreateAsync(InvoiceVisualLinkKey key, InvoiceVisualLinkEntry entry, CancellationToken cancellationToken);
    Task<InvoiceVisualLinkEntry?> GetAsync(InvoiceVisualLinkKey key, DateTimeOffset now, CancellationToken cancellationToken);
    Task<int> DeleteExpiredAsync(string shard, DateTimeOffset cutoff, CancellationToken cancellationToken);
}

/// <summary>
/// Private, expiring preview cache. Saved invoice links retain only owned identifiers;
/// preview HTML is bounded and stored atomically in private Table rows. No invoice
/// business entity, draft, notification or recipient-link token is touched.
/// </summary>
internal sealed class InvoiceVisualLinkTableStore(IAzureTableClientFactory factory) : IInvoiceVisualLinkStore
{
    internal const string Table = "InvoiceVisualLink";
    internal const int ChunkSize = 32 * 1024;
    internal const int MaximumBytes = 2 * 1024 * 1024;
    internal const int MaximumParts = MaximumBytes / ChunkSize;
    private const int Version = 1;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public async Task CreateAsync(InvoiceVisualLinkKey key, InvoiceVisualLinkEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Biller == Guid.Empty || entry.Group == Guid.Empty || entry.ExpiresAt == default
            || (entry.PreviewHtml != null && entry.InvoiceId != null)
            || (entry.PreviewHtml == null && entry.InvoiceId is not > 0))
            throw new InvalidOperationException("Invalid invoice visual-link snapshot.");
        byte[] html = entry.PreviewHtml == null ? [] : Utf8.GetBytes(entry.PreviewHtml);
        if (html.Length > MaximumBytes || (entry.PreviewHtml != null && html.Length == 0))
            throw new ApplicationException(InternalError.BadRequest, "The rendered invoice preview is too large.");
        int partCount = (html.Length + ChunkSize - 1) / ChunkSize;
        TableEntity header = new(key.Shard, key.Header)
        {
            ["Version"] = Version,
            ["Biller"] = entry.Biller,
            ["ManagementGroup"] = entry.Group,
            ["ExpiresAt"] = entry.ExpiresAt,
            ["PartCount"] = partCount,
            ["ByteLength"] = html.Length,
            ["Kind"] = entry.InvoiceId.HasValue ? "invoice" : "preview"
        };
        if (entry.InvoiceId.HasValue)
            header["InvoiceId"] = entry.InvoiceId.Value;
        else
            header["ContentDigest"] = Convert.ToHexString(SHA256.HashData(html));
        List<TableTransactionAction> actions = [new(TableTransactionActionType.Add, header)];
        for (int index = 0; index < partCount; index++)
        {
            int offset = index * ChunkSize;
            byte[] bytes = html.AsSpan(offset, Math.Min(ChunkSize, html.Length - offset)).ToArray();
            TableEntity part = new(key.Shard, key.Part(index))
            {
                ["Version"] = Version,
                ["ExpiresAt"] = entry.ExpiresAt,
                ["Index"] = index,
                ["Content"] = bytes
            };
            actions.Add(new(TableTransactionActionType.Add, part));
        }
        TableClient client = await ClientAsync(key.Shard, [DatabasePermissions.Add], cancellationToken);
        // All actions share the same partition, at most 65 rows / <4 MiB
        // including base64 payload. A failed insert exposes no half-written link.
        await client.SubmitTransactionAsync(actions, cancellationToken);
    }

    public async Task<InvoiceVisualLinkEntry?> GetAsync(InvoiceVisualLinkKey key, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        TableClient client = await ClientAsync(key.Shard, [DatabasePermissions.Query], cancellationToken);
        NullableResponse<TableEntity> response = await client.GetEntityIfExistsAsync<TableEntity>(key.Shard, key.Header,
            cancellationToken: cancellationToken);
        if (!response.HasValue || response.Value == null)
            return null;

        TableEntity header = response.Value;
        try
        {
            if (header.PartitionKey != key.Shard || header.RowKey != key.Header || header.GetInt32("Version") != Version
                || header.GetGuid("Biller") is not Guid biller || biller == Guid.Empty
                || header.GetGuid("ManagementGroup") is not Guid group || group == Guid.Empty
                || header.GetDateTimeOffset("ExpiresAt") is not DateTimeOffset expiry || expiry <= now
                || header.GetInt32("PartCount") is not int count || header.GetInt32("ByteLength") is not int length)
                return null;
            long? invoice = header.GetInt64("InvoiceId");
            string? kind = header.GetString("Kind");
            if (kind == "invoice")
                return invoice is > 0 && count == 0 && length == 0
                    ? new(biller, group, expiry, invoice, null) : null;
            if (kind != "preview" || invoice != null || length is < 1 or > MaximumBytes
                || count is < 1 or > MaximumParts || count != (length + ChunkSize - 1) / ChunkSize
                || header.GetString("ContentDigest") is not string digest || digest.Length != 64)
                return null;

            string first = key.Part(0), last = key.Part(count - 1);
            string filter = TableClient.CreateQueryFilter($"PartitionKey eq {key.Shard} and RowKey ge {first} and RowKey le {last}");
            byte[] html = new byte[length];
            int nextIndex = 0, offset = 0;
            await foreach (TableEntity part in client.QueryAsync<TableEntity>(filter, maxPerPage: MaximumParts,
                cancellationToken: cancellationToken))
            {
                if (nextIndex >= count || part.PartitionKey != key.Shard || part.RowKey != key.Part(nextIndex)
                    || part.GetInt32("Version") != Version || part.GetInt32("Index") != nextIndex
                    || part.GetDateTimeOffset("ExpiresAt") != expiry
                    || !part.TryGetValue("Content", out object? raw))
                    return null;
                byte[]? chunk = raw switch { byte[] bytes => bytes, BinaryData data => data.ToArray(), _ => null };
                int expected = Math.Min(ChunkSize, length - offset);
                if (chunk == null || chunk.Length != expected)
                    return null;
                chunk.CopyTo(html, offset);
                offset += chunk.Length;
                nextIndex++;
            }
            if (nextIndex != count || offset != length
                || !String.Equals(digest, Convert.ToHexString(SHA256.HashData(html)), StringComparison.Ordinal))
                return null;
            return new(biller, group, expiry, null, Utf8.GetString(html));
        }
        catch (Exception format) when (format is InvalidOperationException or InvalidCastException or FormatException or DecoderFallbackException or ArgumentException)
        {
            // Malformed or incomplete private cache data never establishes access.
            return null;
        }
    }

    public async Task<int> DeleteExpiredAsync(string shard, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        TableClient client = await ClientAsync(shard, [DatabasePermissions.Query, DatabasePermissions.Delete], cancellationToken);
        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {shard} and ExpiresAt le {cutoff}");
        int pages = 0, removed = 0;
        await foreach (Page<TableEntity> page in client.QueryAsync<TableEntity>(filter, maxPerPage: 128,
            select: [nameof(ITableEntity.PartitionKey), nameof(ITableEntity.RowKey), "ExpiresAt"],
            cancellationToken: cancellationToken).AsPages())
        {
            foreach (TableEntity row in page.Values)
            {
                DateTimeOffset? expiry;
                try { expiry = row.GetDateTimeOffset("ExpiresAt"); }
                catch (InvalidOperationException) { continue; }
                if (row.PartitionKey != shard || String.IsNullOrWhiteSpace(row.RowKey)
                    || row.ETag == ETag.All || String.IsNullOrWhiteSpace(row.ETag.ToString())
                    || expiry == null || expiry > cutoff)
                    continue;
                try
                {
                    await client.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, cancellationToken);
                    removed++;
                }
                catch (RequestFailedException changed) when (changed.Status is 404 or 412)
                {
                    // A concurrent cleanup or changed version is never wildcard-deleted.
                }
            }
            if (++pages >= 2)
                break;
        }
        return removed;
    }

    private async Task<TableClient> ClientAsync(string shard, DatabasePermissions[] permissions,
        CancellationToken cancellationToken)
    {
        TableServiceClient service = await factory.CreateClientAsync(permissions, Table, shard, cancellationToken);
        return service.GetTableClient(Table);
    }
}
