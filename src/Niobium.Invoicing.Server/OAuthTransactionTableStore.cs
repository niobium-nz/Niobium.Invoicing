using Azure;
using Azure.Data.Tables;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Projects expired transaction keys and deletes only the observed Table versions.</summary>
internal sealed class OAuthTransactionTableStore(IAzureTableClientFactory factory) : IOAuthTransactionExpiryStore
{
    public async Task<int> DeleteExpiredAsync(string shard, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        const string table = nameof(OAuthTransaction);
        TableServiceClient service = await factory.CreateClientAsync([DatabasePermissions.Query, DatabasePermissions.Delete],
            table, shard, cancellationToken);
        TableClient client = service.GetTableClient(table);
        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {shard} and ExpiresAt le {cutoff}");
        AsyncPageable<TableEntity> rows = client.QueryAsync<TableEntity>(filter, maxPerPage: OAuthTransactionRetention.PageSize,
            select: [nameof(ITableEntity.PartitionKey), nameof(ITableEntity.RowKey), nameof(OAuthTransaction.ExpiresAt)],
            cancellationToken: cancellationToken);
        int pages = 0, deleted = 0;
        await foreach (Page<TableEntity> page in rows.AsPages())
        {
            foreach (TableEntity row in page.Values)
            {
                ETag version = row.ETag;
                if (row.PartitionKey != shard || String.IsNullOrWhiteSpace(row.RowKey)
                    || version == ETag.All || String.IsNullOrWhiteSpace(version.ToString())
                    || row.GetDateTimeOffset(nameof(OAuthTransaction.ExpiresAt)) is not { } expires
                    || expires > cutoff)
                    continue;
                try
                {
                    await client.DeleteEntityAsync(row.PartitionKey, row.RowKey, version, cancellationToken);
                    deleted++;
                }
                catch (RequestFailedException error) when (error.Status is 404 or 412)
                {
                    // A different worker removed or advanced this row after the query.
                }
            }
            pages++;
            if (pages >= OAuthTransactionRetention.MaximumPages)
                break;
        }
        return deleted;
    }
}
