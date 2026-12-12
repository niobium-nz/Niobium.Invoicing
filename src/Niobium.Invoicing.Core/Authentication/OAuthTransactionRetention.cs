using Azure;
using Azure.Data.Tables;
using Niobium.Database.StorageTable;

namespace Niobium.Invoicing.Authentication;

/// <summary>Removes expired authorization and admission rows with their exact storage versions.</summary>
public sealed class OAuthTransactionRetention(IAzureTableClientFactory factory, TimeProvider clock)
{
    private const int PageSize = 128;
    private const int MaximumPages = 8;
    // A uniformly distributed shard receives approximately one minute of admissions per full sweep.
    public const int MaximumSupportedAdmissionsPerMinute = PageSize;

    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset cutoff = clock.GetUtcNow();
        string shard = OAuthTransaction.RetentionShard(cutoff);
        const string table = nameof(OAuthTransaction);
        TableServiceClient service = await factory.CreateClientAsync([DatabasePermissions.Query, DatabasePermissions.Delete],
            table, shard, cancellationToken);
        TableClient client = service.GetTableClient(table);
        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {shard} and ExpiresAt le {cutoff}");
        AsyncPageable<TableEntity> rows = client.QueryAsync<TableEntity>(filter, maxPerPage: PageSize,
            select: [nameof(ITableEntity.PartitionKey), nameof(ITableEntity.RowKey), nameof(OAuthTransaction.ExpiresAt)],
            cancellationToken: cancellationToken);
        int pages = 0, deleted = 0;
        await foreach (Page<TableEntity> page in rows.AsPages())
        {
            foreach (TableEntity row in page.Values)
            {
                if (row.PartitionKey != shard || String.IsNullOrWhiteSpace(row.RowKey) || row.ETag == default || row.ETag == ETag.All
                    || row.GetDateTimeOffset(nameof(OAuthTransaction.ExpiresAt)) is not { } expires
                    || expires > cutoff)
                    continue;
                try
                {
                    await client.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, cancellationToken);
                    deleted++;
                }
                catch (RequestFailedException error) when (error.Status is 404 or 412)
                {
                    // A different worker removed or advanced this row after the query.
                }
            }
            if (++pages >= MaximumPages)
                break;
        }
        return deleted;
    }
}
