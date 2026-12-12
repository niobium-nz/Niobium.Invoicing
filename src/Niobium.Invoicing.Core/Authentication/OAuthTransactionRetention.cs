namespace Niobium.Invoicing.Authentication;

/// <summary>Conditionally removes expired transactions from one shard within the sweep limits.</summary>
public interface IOAuthTransactionExpiryStore
{
    Task<int> DeleteExpiredAsync(string shard, DateTimeOffset cutoff, CancellationToken cancellationToken);
}

/// <summary>Selects the expiry cutoff, rotating shard and work budget for each sweep.</summary>
public sealed class OAuthTransactionRetention(IOAuthTransactionExpiryStore store, TimeProvider clock)
{
    public const int PageSize = 128;
    public const int MaximumPages = 8;
    // A uniformly distributed shard receives approximately one minute of admissions per full sweep.
    public const int MaximumSupportedAdmissionsPerMinute = PageSize;

    public Task<int> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset cutoff = clock.GetUtcNow();
        string shard = OAuthTransaction.RetentionShard(cutoff);
        return store.DeleteExpiredAsync(shard, cutoff, cancellationToken);
    }
}
