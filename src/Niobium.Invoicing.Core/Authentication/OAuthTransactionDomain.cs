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
        string transaction = OAuthTransaction.NewHandle();
        string browserSecret = OAuthTransaction.NewHandle();
        DateTimeOffset expiresAt = clock.GetUtcNow().AddMinutes(10);
        OAuthTransaction entity = OAuthTransaction.Capture(transaction, browserSecret, request, expiresAt);
        _ = await repository.CreateAsync([entity], replaceIfExist: false, cancellationToken: cancellationToken);
        return new OAuthLoginTicket(transaction, browserSecret, OAuthTransaction.Csrf(transaction, browserSecret), expiresAt);
    }

    public async Task<OAuthAuthorizationRequest?> ReadPendingAsync(string transaction, string browserSecret, CancellationToken cancellationToken)
    {
        OAuthTransaction? entity = await this.LoadAsync(transaction, cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        return stored.State == OAuthTransactionState.Pending && stored.Attempts < 5
            && OAuthTransaction.IsHandle(browserSecret) && OAuthTransaction.MatchesDigest(stored.BrowserDigest, browserSecret)
            ? stored.Request : null;
    }

    public async Task<OAuthAuthorizationRequest?> BeginLoginAttemptAsync(string transaction, string browserSecret,
        string csrf, CancellationToken cancellationToken)
    {
        if (!OAuthTransaction.IsHandle(transaction) || !OAuthTransaction.IsHandle(browserSecret)
            || !OAuthTransaction.IsHandle(csrf)
            || !OAuthTransaction.FixedEquals(OAuthTransaction.Csrf(transaction, browserSecret), csrf))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(transaction, cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts >= 5
            || !OAuthTransaction.MatchesDigest(stored.BrowserDigest, browserSecret))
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
        OAuthTransaction? entity = await this.LoadAsync(transaction, cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts is < 1 or > 5
            || !OAuthTransaction.IsHandle(browserSecret) || !OAuthTransaction.MatchesDigest(stored.BrowserDigest, browserSecret))
            return null;
        string code = transaction + "." + OAuthTransaction.NewHandle();
        OAuthTransaction updated = entity.Change(stored with
        {
            State = OAuthTransactionState.Authorized,
            CodeDigest = OAuthTransaction.Digest(code),
            Grant = grant,
        }, clock.GetUtcNow().AddMinutes(2));
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? code : null;
    }

    public async Task<OAuthBusinessGrant?> RedeemAsync(string code, string clientId, string redirectUri,
        string resource, string verifier, CancellationToken cancellationToken)
    {
        string[] parts = code.Split('.');
        if (parts.Length != 2 || !parts.All(OAuthTransaction.IsHandle) || !OAuthTransaction.IsVerifier(verifier))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(parts[0], cancellationToken);
        if (entity == null)
            return null;
        OAuthTransaction.StoredTransaction stored = entity.Read();
        if (stored.State != OAuthTransactionState.Authorized || stored.Grant == null || stored.CodeDigest == null
            || !OAuthTransaction.MatchesDigest(stored.CodeDigest, code)
            || stored.Request.ClientId != clientId || stored.Request.RedirectUri != redirectUri || stored.Request.Resource != resource
            || !OAuthTransaction.FixedEquals(stored.Request.CodeChallenge, OAuthTransaction.ProofChallenge(verifier)))
            return null;
        OAuthTransaction updated = entity.Change(stored with
        {
            State = OAuthTransactionState.Redeemed,
            CodeDigest = null,
        });
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? stored.Grant : null;
    }

    private async Task<OAuthTransaction?> LoadAsync(string transaction, CancellationToken cancellationToken)
    {
        if (!OAuthTransaction.IsHandle(transaction))
            return null;
        StorageKey key = OAuthTransaction.Key(transaction);
        OAuthTransaction? entity = await repository.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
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
