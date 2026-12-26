using System.Text.Json;

namespace Niobium.Invoicing.Authentication;

/// <summary>Lists only active refresh-family lookup keys; never browser/login, code or admission rows.</summary>
public interface IOAuthRefreshFamilyInventory
{
    IAsyncEnumerable<StorageKey> GetActiveFamilyKeysAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}

public enum OAuthReconciliationFailure
{
    None,
    StoragePermissionDenied,
    StorageUnavailable,
    InvalidFamily,
    Interrupted,
}

public sealed record OAuthRefreshReconciliationReport(int Examined, int Compatible, int UnknownCredentialBinding,
    int Incompatible, int Revoked, int Inactive, int Failed, OAuthReconciliationFailure Failure, bool Complete);

internal enum RefreshGrantCompatibility
{
    Compatible,
    UnknownCredentialBinding,
    Incompatible,
}

public sealed partial class OAuthAuthorizationCodeFlow
{
    /// <summary>
    /// Inspect current saved OAuth family metadata against the exact target registered
    /// client policy; optionally invalidate proven incompatible families.
    /// This is an internal operator-domain API, not an HTTP token endpoint.
    /// </summary>
    public Task<OAuthRefreshReconciliationReport> ReconcileRefreshFamiliesAsync(
        IOAuthRefreshFamilyInventory inventory, InvoiceMcpOAuthTokenService tokens, bool revokeIncompatible,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(tokens);
        if (!SupportsRefresh || tokens.Resource != resource)
            throw new InvalidOperationException("The target OAuth configuration cannot accept refresh-capable reauthorization.");
        return transactions.ReconcileRefreshFamiliesAsync(inventory, Classify, revokeIncompatible, cancellationToken);

        RefreshGrantCompatibility Classify(OAuthTransaction.RefreshSession session)
        {
            if (!clients.TryGetValue(session.ClientId, out RegisteredClient? client) || client.RefreshBinding is not { } binding
                || session.Resource != resource || !client.RedirectUris.Contains(session.RedirectUri)
                || !InvoiceMcpScopePolicy.Allows(client.Scopes, InvoiceMcpScopePolicy.Parse(session.Grant.Scope))
                || !tokens.Accepts(session.Grant))
                return RefreshGrantCompatibility.Incompatible;
            return OAuthTransaction.MatchesRefreshBinding(session, binding, tokens) switch
            {
                true => RefreshGrantCompatibility.Compatible,
                false => RefreshGrantCompatibility.Incompatible,
                null => RefreshGrantCompatibility.UnknownCredentialBinding,
            };
        }
    }
}

public sealed partial class OAuthTransactionDomain
{
    internal async Task<OAuthRefreshReconciliationReport> ReconcileRefreshFamiliesAsync(
        IOAuthRefreshFamilyInventory inventory, Func<OAuthTransaction.RefreshSession, RefreshGrantCompatibility> classify,
        bool revokeIncompatible, CancellationToken cancellationToken)
    {
        int examined = 0, compatible = 0, unknown = 0, incompatible = 0, revoked = 0, inactive = 0, failed = 0;
        OAuthReconciliationFailure failure = OAuthReconciliationFailure.None;
        bool complete = false;
        try
        {
            DateTimeOffset cutoff = clock.GetUtcNow();
            await foreach (StorageKey key in inventory.GetActiveFamilyKeysAsync(cutoff, cancellationToken)
                .WithCancellation(cancellationToken))
            {
                examined++;
                if (!OAuthTransaction.IsRefreshFamilyKey(key))
                {
                    failed++;
                    failure = OAuthReconciliationFailure.InvalidFamily;
                    continue;
                }

                bool resolved = false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    OAuthTransaction? row = await LoadAsync(key, cancellationToken);
                    if (row == null)
                    {
                        inactive++;
                        resolved = true;
                        break;
                    }

                    if (row.Shard != key.PartitionKey || row.HandleDigest != key.RowKey)
                    {
                        failed++;
                        failure = OAuthReconciliationFailure.InvalidFamily;
                        resolved = true;
                        break;
                    }
                    RefreshGrantCompatibility classification;
                    try
                    {
                        classification = classify(row.ReadRefresh());
                    }
                    catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
                    {
                        failed++;
                        failure = OAuthReconciliationFailure.InvalidFamily;
                        resolved = true;
                        break;
                    }

                    if (classification == RefreshGrantCompatibility.Compatible)
                    {
                        compatible++;
                        resolved = true;
                        break;
                    }
                    if (classification == RefreshGrantCompatibility.UnknownCredentialBinding)
                    {
                        // A legacy v3 row might still be perfectly healthy. Never
                        // infer revocation from an unknown credential history.
                        unknown++;
                        resolved = true;
                        break;
                    }
                    if (!revokeIncompatible)
                    {
                        incompatible++;
                        resolved = true;
                        break;
                    }

                    // Use the existing conditional family invalidation primitive,
                    // reloading and reclassifying after any competing rotation.
                    bool saved = await TryUpdateAsync(row.RevokeRefresh(DateTimeOffset.UnixEpoch), cancellationToken);
                    if (saved)
                    {
                        incompatible++;
                        revoked++;
                        resolved = true;
                        break;
                    }
                }
                if (!resolved)
                {
                    failed++;
                    failure = OAuthReconciliationFailure.StorageUnavailable;
                }
            }
            complete = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            failed++;
            failure = OAuthReconciliationFailure.Interrupted;
        }
        catch (RepositoryFailureException error) when (error.Kind == RepositoryFailureKind.Cancelled && cancellationToken.IsCancellationRequested)
        {
            failed++;
            failure = OAuthReconciliationFailure.Interrupted;
        }
        catch (InvalidDataException)
        {
            failed++;
            failure = OAuthReconciliationFailure.InvalidFamily;
        }
        catch (Exception error) when (error is RepositoryFailureException or IOException or TimeoutException)
        {
            failed++;
            failure = error is RepositoryFailureException { Kind: RepositoryFailureKind.AccessDenied }
                ? OAuthReconciliationFailure.StoragePermissionDenied : OAuthReconciliationFailure.StorageUnavailable;
        }

        return new(examined, compatible, unknown, incompatible, revoked, inactive, failed, failure, complete);
    }
}
