using Azure;
using Azure.Data.Tables;
using System.Globalization;
using System.Runtime.CompilerServices;
using Niobium.Database.StorageTable;

namespace Niobium.Invoicing.Authentication;

/// <summary>Projects active refresh-family keys only; the domain reads a candidate's exact current row separately.</summary>
public sealed class OAuthRefreshFamilyTableInventory : IOAuthRefreshFamilyInventory
{
    private readonly IAzureTableClientFactory factory;
    private readonly string tableName;

    public OAuthRefreshFamilyTableInventory(IAzureTableClientFactory factory)
        : this(factory, nameof(OAuthTransaction))
    {
    }

    internal OAuthRefreshFamilyTableInventory(IAzureTableClientFactory factory, string isolatedTableName)
    {
        this.factory = factory;
        tableName = isolatedTableName;
    }

    public async IAsyncEnumerable<StorageKey> GetActiveFamilyKeysAsync(DateTimeOffset cutoff,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using IAsyncEnumerator<StorageKey> rows = ReadKeysAsync(cutoff, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool available;
            try
            {
                available = await rows.MoveNextAsync();
            }
            catch (RequestFailedException failure)
            {
                // This is a direct, narrow, read-only storage adapter (not a
                // generic repository mapper). Keep native provider details here.
                throw new RepositoryFailureException(
                    failure.Status is 401 or 403 ? RepositoryFailureKind.AccessDenied : RepositoryFailureKind.Unavailable,
                    RepositoryWriteOutcome.NotApplicable, failure);
            }
            catch (Exception failure) when (failure is HttpRequestException or IOException or TimeoutException)
            {
                throw new RepositoryFailureException(RepositoryFailureKind.Unavailable,
                    RepositoryWriteOutcome.NotApplicable, failure);
            }
            if (!available) yield break;
            yield return rows.Current;
        }
    }

    private async IAsyncEnumerable<StorageKey> ReadKeysAsync(DateTimeOffset cutoff,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (int index = 0; index < 256; index++)
        {
            string shard = index.ToString("X2", CultureInfo.InvariantCulture);
            TableServiceClient service = await factory.CreateClientAsync([DatabasePermissions.Query],
                tableName, shard, cancellationToken);
            TableClient table = service.GetTableClient(tableName);
            string filter = TableClient.CreateQueryFilter(
                $"PartitionKey eq {shard} and Version eq {OAuthTransaction.RefreshVersion} and ExpiresAt gt {cutoff}");
            AsyncPageable<TableEntity> query = table.QueryAsync<TableEntity>(filter,
                maxPerPage: OAuthTransactionRetention.PageSize,
                select: [nameof(ITableEntity.PartitionKey), nameof(ITableEntity.RowKey), nameof(OAuthTransaction.Version), nameof(OAuthTransaction.ExpiresAt)],
                cancellationToken: cancellationToken);
            await foreach (TableEntity row in query.WithCancellation(cancellationToken))
            {
                StorageKey key = new(row.PartitionKey, row.RowKey);
                // A malformed response must fail closed rather than direct a write
                // to a different shard or to any non-refresh authorization row.
                if (row.PartitionKey != shard || !OAuthTransaction.IsRefreshFamilyKey(key)
                    || row.GetInt32(nameof(OAuthTransaction.Version)) != OAuthTransaction.RefreshVersion
                    || row.GetDateTimeOffset(nameof(OAuthTransaction.ExpiresAt)) is not { } expiry || expiry <= cutoff)
                    throw new InvalidDataException("Invalid active refresh-family inventory.");
                yield return key;
            }
        }
    }
}
