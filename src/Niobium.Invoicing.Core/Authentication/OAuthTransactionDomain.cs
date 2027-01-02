using System.Net;
using Azure;

namespace Niobium.Invoicing.Authentication;

/// <summary>
/// Owns authorization transaction transitions through the framework repository.
/// Every transition uses the previously read ETag; no upsert, local lock or read/delete pair establishes redemption.
/// </summary>
public sealed partial class OAuthTransactionDomain(IRepository<OAuthTransaction> repository, TimeProvider clock)
{
    internal async Task<OAuthLoginTicket> CreateAsync(OAuthAuthorizationRequest request, CancellationToken cancellationToken)
    {
        DateTimeOffset expiresAt = clock.GetUtcNow().AddMinutes(10);
        OAuthTransaction entity = OAuthTransaction.Capture(request, expiresAt, out OAuthLoginTicket ticket);
        _ = await repository.CreateAsync([entity], replaceIfExist: false, cancellationToken: cancellationToken);
        return ticket;
    }

    internal async Task<bool> TryAdmitAsync(string clientId, int maximum, CancellationToken cancellationToken)
    {
        StorageKey key = OAuthTransaction.AdmissionKey(clientId);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            OAuthTransaction? current = await repository.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
            DateTimeOffset now = clock.GetUtcNow();
            long nextMinute = now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute + TimeSpan.TicksPerMinute;
            DateTimeOffset windowEnd = new(nextMinute, TimeSpan.Zero);
            if (current == null)
            {
                OAuthTransaction admission = OAuthTransaction.StartAdmission(key, windowEnd);
                bool created = await this.TryCreateAdmissionAsync(admission, cancellationToken);
                if (created)
                    return true;
                continue;
            }
            OAuthTransaction? reserved = current.ReserveAdmission(now, windowEnd, maximum);
            if (reserved == null)
                return false;
            bool updated = await this.TryUpdateAsync(reserved, cancellationToken);
            if (updated)
                return true;
        }
        return false;
    }

    private async Task<bool> TryCreateAdmissionAsync(OAuthTransaction admission, CancellationToken cancellationToken)
    {
        try
        {
            _ = await repository.CreateAsync([admission], replaceIfExist: false, cancellationToken: cancellationToken);
            return true;
        }
        catch (RequestFailedException error) when (error.Status == 409)
        {
            return false;
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    public async Task<OAuthAuthorizationRequest?> ReadPendingAsync(string transaction, string browserSecret, CancellationToken cancellationToken)
    {
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return null;
        return stored.State == OAuthTransactionState.Pending && stored.Attempts < 5 && stored.MatchesBrowser(browserSecret)
            ? stored.Request : null;
    }

    public async Task<OAuthLoginAttempt?> BeginLoginAttemptAsync(string transaction, string browserSecret,
        string csrf, CancellationToken cancellationToken, Guid? application = null, OAuthLoginAction action = OAuthLoginAction.Password)
    {
        if (!OAuthTransaction.MatchesLoginProof(transaction, browserSecret, csrf))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return null;
        // A code request also needs a later attempt to redeem it. Check before calling Identity.
        bool verifying = action == OAuthLoginAction.VerifyEmail;
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts >= 5 || !stored.MatchesBrowser(browserSecret)
            || (action == OAuthLoginAction.RequestEmail && stored.Attempts >= 4)
            || (verifying && !stored.TypedEmailDeliveryAccepted)
            || application == Guid.Empty || (stored.Application != null && stored.Application != application))
            return null;
        OAuthTransaction updated = entity.Change(stored with
        {
            Attempts = stored.Attempts + 1,
            Application = application,
            EmailChallenge = null,
            EmailDigest = null,
            TypedEmailDeliveryAccepted = verifying && stored.TypedEmailDeliveryAccepted,
            TypedEmailDigest = verifying ? stored.TypedEmailDigest : null,
        });
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? new OAuthLoginAttempt(stored.Request, stored.Attempts + 1) : null;
    }

    /// <summary>Bind accepted typed delivery to the same browser and app without storing email or code.</summary>
    public async Task<bool> BindEmailAsync(string transaction, string browserSecret, Guid application,
        string email, int attempt, CancellationToken cancellationToken)
    {
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored || application == Guid.Empty || !OAuthTransaction.IsEmailIdentity(email))
            return false;
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts != attempt || stored.Attempts is < 1 or >= 5
            || stored.TypedEmailDeliveryAccepted
            || stored.Application != application || !stored.MatchesBrowser(browserSecret))
            return false;
        return await this.TryUpdateAsync(entity.Change(stored.WithEmail(browserSecret, email)), cancellationToken);
    }

    public async Task<bool> HasBoundEmailAsync(string transaction, string browserSecret, Guid application,
        string email, int attempt, CancellationToken cancellationToken)
    {
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return false;
        return stored.State == OAuthTransactionState.Pending && stored.Attempts == attempt && stored.Attempts is >= 2 and <= 5
            && stored.Application == application && stored.MatchesBrowser(browserSecret)
            && stored.EmailMatches(browserSecret, email);
    }

    public async Task<bool> RequireRegistrationAsync(string transaction, string browserSecret, OAuthBusinessGrant grant,
        int attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return false;
        if (stored.State != OAuthTransactionState.Pending || stored.Attempts < 1 || stored.Attempts != attempt
            || !stored.MatchesBrowser(browserSecret)
            || stored.Application != grant.ManagementGroup || grant.Subject != grant.Biller || grant.Subject == Guid.Empty
            || stored.Request.Scope != grant.Scope)
            return false;
        OAuthTransaction updated = entity.Change(stored with
        {
            State = OAuthTransactionState.AwaitingRegistration,
            EmailChallenge = null,
            EmailDigest = null,
            TypedEmailDeliveryAccepted = false,
            TypedEmailDigest = null,
            Grant = grant,
        });
        return await this.TryUpdateAsync(updated, cancellationToken);
    }

    public async Task<OAuthRegistration?> RegistrationAsync(string transaction, string browserSecret, string csrf,
        RegistrationAction action, CancellationToken cancellationToken)
    {
        if (!OAuthTransaction.MatchesLoginProof(transaction, browserSecret, csrf))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return null;
        if (stored.State != OAuthTransactionState.AwaitingRegistration || !stored.MatchesBrowser(browserSecret)
            || stored.Grant is not { } grant || stored.Application != grant.ManagementGroup || grant.Subject != grant.Biller
            || grant.Subject == Guid.Empty || grant.ManagementGroup == Guid.Empty || stored.Request.Scope != grant.Scope)
            return null;
        if (action != RegistrationAction.Inspect)
        {
            OAuthTransaction updated = entity.Change(stored with
            {
                State = action == RegistrationAction.Submit ? OAuthTransactionState.Registering : OAuthTransactionState.Cancelled,
            });
            bool saved = await this.TryUpdateAsync(updated, cancellationToken);
            if (!saved)
                return null;
        }
        return new OAuthRegistration(stored.Request, grant, stored.Attempts);
    }

    public async Task<string?> AuthorizeAsync(string transaction, string browserSecret, OAuthBusinessGrant grant,
        int attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.Subject == Guid.Empty || grant.Biller == Guid.Empty || grant.ManagementGroup == Guid.Empty
            || String.IsNullOrWhiteSpace(grant.Scope))
            throw new ArgumentException("The business grant must be resolved before code issuance.", nameof(grant));
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindTransactionKey(transaction), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return null;
        if ((stored.State != OAuthTransactionState.Pending && !(stored.State == OAuthTransactionState.Registering && stored.Grant == grant))
            || (stored.Application != null && (stored.Application != grant.ManagementGroup || grant.Subject != grant.Biller))
            || stored.Attempts != attempt || stored.Attempts is < 1 or > 5
            || !stored.MatchesBrowser(browserSecret)
            || !InvoiceMcpScopePolicy.Allows(InvoiceMcpScopePolicy.Parse(stored.Request.Scope), InvoiceMcpScopePolicy.Parse(grant.Scope)))
            return null;
        OAuthTransaction updated = entity.CaptureAuthorizationCode(stored with
        {
            State = OAuthTransactionState.Authorized,
            EmailChallenge = null,
            EmailDigest = null,
            TypedEmailDeliveryAccepted = false,
            TypedEmailDigest = null,
            Grant = grant,
        }, transaction, clock.GetUtcNow().AddMinutes(2), out string code);
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? code : null;
    }

    internal async Task<OAuthRedeemedCode?> RedeemAsync(string code, string clientId, string redirectUri,
        string resource, string verifier, CancellationToken cancellationToken)
    {
        if (!OAuthTransaction.IsVerifier(verifier))
            return null;
        OAuthTransaction? entity = await this.LoadAsync(OAuthTransaction.FindAuthorizationCodeKey(code), cancellationToken);
        if (entity == null || entity.ReadBrowser() is not { } stored)
            return null;
        if (stored.State != OAuthTransactionState.Authorized || stored.Grant == null || !stored.MatchesAuthorizationCode(code)
            || stored.Request.ClientId != clientId || stored.Request.RedirectUri != redirectUri || stored.Request.Resource != resource
            || !stored.MatchesProof(verifier))
            return null;
        OAuthTransaction updated = entity.ClearAuthorizationCode(stored with
        {
            State = OAuthTransactionState.Redeemed,
        });
        bool persisted = await this.TryUpdateAsync(updated, cancellationToken);
        return persisted ? new OAuthRedeemedCode(stored.Request.ClientId, stored.Request.Resource, stored.Grant) : null;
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
