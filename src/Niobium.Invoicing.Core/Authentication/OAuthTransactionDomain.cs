using System.Net;
using Azure;

namespace Niobium.Invoicing.Authentication;

/// <summary>
/// Owns authorization transaction transitions through the framework repository.
/// Every transition uses the previously read ETag; no upsert, local lock or read/delete pair establishes redemption.
/// </summary>
public sealed class OAuthTransactionDomain(IRepository<OAuthTransaction> repository, TimeProvider clock)
{
    public async Task<OAuthLoginTicket> CreateAsync(OAuthAuthorizationRequest request, CancellationToken cancellationToken)
    {
        DateTimeOffset expiresAt = clock.GetUtcNow().AddMinutes(10);
        OAuthTransaction entity = OAuthTransaction.Capture(request, expiresAt, out OAuthLoginTicket ticket);
        _ = await repository.CreateAsync([entity], replaceIfExist: false, cancellationToken: cancellationToken);
        return ticket;
    }

    public async Task<OAuthAuthorizationRequest?> ReadPendingAsync(string transaction, string browserSecret, CancellationToken cancellationToken)
    {
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        return stored.State == OAuthTransactionState.Pending && stored.Attempts < 5 && stored.MatchesBrowser(browserSecret)
            ? stored.Request : null;
    }

    public async Task<OAuthAuthorizationRequest?> BeginLoginAttemptAsync(string transaction, string browserSecret,
        string csrf, CancellationToken cancellationToken)
    {
        if (!OAuthTransaction.MatchesLoginProof(transaction, browserSecret, csrf))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts >= 5 || !stored.MatchesBrowser(browserSecret))
            return null;
        OAuthTransaction updated = entity.Change(stored with
        {
            Attempts = stored.Attempts + 1,
        });
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? stored.Request : null;
    }

    public async Task<string?> AuthorizeAsync(string transaction, string browserSecret, OAuthBusinessGrant grant,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.Subject == Guid.Empty || grant.Biller == Guid.Empty || grant.ManagementGroup == Guid.Empty
            || String.IsNullOrWhiteSpace(grant.Scope))
            throw new ArgumentException("The business grant must be resolved before code issuance.", nameof(grant));
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts is < 1 or > 5
            || !stored.MatchesBrowser(browserSecret))
            return null;
        OAuthTransaction updated = entity.CaptureAuthorizationCode(stored with
        {
            State = OAuthTransactionState.Authorized,
            Grant = grant,
        }, transaction, clock.GetUtcNow().AddMinutes(2), out string code);
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? code : null;
    }

    public async Task<OAuthBusinessGrant?> RedeemAsync(string code, string clientId, string redirectUri,
        string resource, string verifier, CancellationToken cancellationToken)
    {
        if (!OAuthTransaction.IsVerifier(verifier))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindAuthorizationCodeKey(code), cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        if (stored.State != OAuthTransactionState.Authorized || stored.Grant == null || !stored.MatchesAuthorizationCode(code)
            || stored.Request.ClientId != clientId || stored.Request.RedirectUri != redirectUri || stored.Request.Resource != resource
            || !stored.MatchesProof(verifier))
            return null;
        OAuthTransaction updated = entity.ClearAuthorizationCode(stored with
        {
            State = OAuthTransactionState.Redeemed,
        });
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? stored.Grant : null;
    }

    private async Task<OAuthTransaction?> LoadAsync(StorageKey? key, CancellationToken cancellationToken)
    {
        if (key is not { } lookup)
            return null;
        OAuthTransaction? entity = await repository.RetrieveAsync(lookup.PartitionKey, lookup.RowKey, cancellationToken: cancellationToken);
        return entity != null && entity.ExpiresAt > clock.GetUtcNow() ? entity : null;
    }

    private async Task<bool> TryUpdateAsync(OAuthTransaction entity, CancellationToken cancellationToken)
    {
        if (String.IsNullOrWhiteSpace(entity.ETag) || entity.ETag == "*")
            throw new InvalidDataException("A specific storage version is required for authorization transitions.");
        try
        {
            _ = await repository.UpdateAsync([entity], preconditionCheck: true, mergeIfExists: false, cancellationToken: cancellationToken);
            return true;
        }
        catch (RequestFailedException error) when (error.Status is 404 or 409 or 412)
        {
            return false;
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
        {
            return false;
        }
    }
}
