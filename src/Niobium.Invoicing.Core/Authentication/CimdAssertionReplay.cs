using System.Net;
using System.Security.Cryptography;
using System.Text;
using Azure;

namespace Niobium.Invoicing.Authentication;

/// <summary>Durable, create-only replay admission; never retains a raw JWT, credential or jti.</summary>
internal sealed class CimdAssertionReplayStore(OAuthTransactionDomain transactions) : ICimdAssertionReplayStore
{
    internal const int MaximumAssertionsPerMinute = 64;
    // The registry allocates the signed-client admission budget together with
    // the existing browser admissions against the
    // reviewed OAuthTransactionRetention capacity.
    public Task<CimdReplayResult> ConsumeAsync(string clientId, string jti, DateTimeOffset retainUntil, CancellationToken cancellationToken)
        => transactions.ConsumeCimdAssertionAsync(clientId, jti, retainUntil, cancellationToken);
}

public sealed partial class OAuthTransaction
{
    private const int ClientAssertionVersion = 4;

    internal static StorageKey AssertionReplayKey(string clientId, string jti)
    {
        if (clientId != ChatGptCimd.ClientId || !CimdClientAssertionValidator.IsValidJti(jti))
            throw new ArgumentException("Invalid signed client assertion replay coordinates.");
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId + "\0" + jti)));
        return new StorageKey(digest[..2], "assertion-" + digest);
    }

    internal bool IsAssertionReplay(StorageKey key) => Version == ClientAssertionVersion && Shard == key.PartitionKey
        && HandleDigest == key.RowKey && TransactionData == "1";

    internal static OAuthTransaction CaptureAssertionReplay(StorageKey key, DateTimeOffset expiry) => new()
    {
        Shard = key.PartitionKey,
        HandleDigest = key.RowKey,
        ExpiresAt = expiry,
        Version = ClientAssertionVersion,
        TransactionData = "1",
    };
}

public sealed partial class OAuthTransactionDomain
{
    internal async Task<CimdReplayResult> ConsumeCimdAssertionAsync(string clientId, string jti, DateTimeOffset retainUntil,
        CancellationToken cancellationToken)
    {
        if (clientId != ChatGptCimd.ClientId || !CimdClientAssertionValidator.IsValidJti(jti))
            return CimdReplayResult.Repeated;
        DateTimeOffset now = clock.GetUtcNow();
        if (retainUntil <= now || retainUntil > now.AddSeconds(CimdClientAssertionValidator.MaximumLifetimeSeconds +
                                                         CimdClientAssertionValidator.ReplayRetentionSeconds))
            return CimdReplayResult.Repeated;
        StorageKey key = OAuthTransaction.AssertionReplayKey(clientId, jti);
        try
        {
            // A captured exact duplicate need not spend the shared admission
            // budget. This is only a fast rejection: a missing row can never
            // authorize an assertion; conditional create remains the decision.
            OAuthTransaction? existing = await repository.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
            if (existing is not null)
                return existing.IsAssertionReplay(key) ? CimdReplayResult.Repeated : CimdReplayResult.Unavailable;
            // Only authenticated assertions reach this domain. Bound both
            // replay ledger growth and repeated valid-client requests.
            if (!await TryAdmitAsync("cimd-assertion:" + clientId, CimdAssertionReplayStore.MaximumAssertionsPerMinute, cancellationToken))
                return CimdReplayResult.Unavailable;
            try
            {
                OAuthTransaction row = OAuthTransaction.CaptureAssertionReplay(key, retainUntil);
                _ = await repository.CreateAsync([row], replaceIfExist: false, cancellationToken: cancellationToken);
                return CimdReplayResult.Consumed;
            }
            catch (RequestFailedException error) when (error.Status == 409)
            {
                return CimdReplayResult.Repeated;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
            {
                return CimdReplayResult.Repeated;
            }
        }
        catch (Exception error) when (error is RequestFailedException or HttpRequestException or IOException or TimeoutException or InvalidDataException)
        {
            // No retry that could accept an uncertain duplicate after a
            // committed write. Client must mint a new assertion for retry.
            return CimdReplayResult.Unavailable;
        }
    }
}
