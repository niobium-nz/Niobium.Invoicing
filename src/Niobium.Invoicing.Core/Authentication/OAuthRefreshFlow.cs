namespace Niobium.Invoicing.Authentication;

public sealed record OAuthTokenResult(InvoiceMcpAccessToken? Token, string? Error);

public sealed partial class OAuthAuthorizationCodeFlow
{
    public bool SupportsRefresh => clients.Values.Any(client => client.RefreshBinding != null);

    public async Task<OAuthTokenResult> ExchangeAsync(OAuthCodeRedemption request, InvoiceMcpOAuthTokenService tokens,
        CancellationToken cancellationToken)
    {
        OAuthCodeRedemptionResult result = await RedeemAsync(request, cancellationToken);
        if (result.Code is not { } code || !tokens.Accepts(code.Grant))
            return new(null, result.Error ?? "invalid_grant");

        // Public clients keep the original PKCE-only, short-lived access grant.
        // Static confidential clients preserve the same MAC binding, while
        // signed-client bindings are stable across the provider's key rotation.
        byte[]? digest = clients[code.ClientId].RefreshBinding;
        if (digest == null)
            return new(tokens.Issue(code), null);

        string refresh = await transactions.StartRefreshAsync(code, request.RedirectUri, tokens, digest, cancellationToken);
        return new(tokens.Issue(code, refresh), null);
    }

    public Task<OAuthTokenResult> RefreshAsync(string clientId, string? secret, string token, string? target,
        string? scope, InvoiceMcpOAuthTokenService tokens, IBillerRegistration registration, CancellationToken cancellationToken)
        => RefreshAsync(clientId, secret, null, null, token, target, scope, tokens, registration, cancellationToken);

    public async Task<OAuthTokenResult> RefreshAsync(string clientId, string? secret, string? assertionType, string? assertion,
        string token, string? target, string? scope, InvoiceMcpOAuthTokenService tokens, IBillerRegistration registration,
        CancellationToken cancellationToken)
    {
        if (!clients.TryGetValue(clientId, out RegisteredClient? client) || client.RefreshBinding == null)
            return new(null, "invalid_client");
        string? authentication = await AuthenticateAsync(clientId, client, secret, assertionType, assertion,
            CimdAssertionEndpoint.Token, cancellationToken);
        if (authentication != null)
            return new(null, authentication);
        if (target != null && target != resource)
            return new(null, "invalid_target");

        return await transactions.RedeemRefreshAsync(clientId, client, token, scope, tokens, registration, cancellationToken);
    }

    public Task<string?> RevokeAsync(string clientId, string? secret, string token,
        InvoiceMcpOAuthTokenService tokens, CancellationToken cancellationToken)
        => RevokeAsync(clientId, secret, null, null, token, tokens, cancellationToken);

    public async Task<string?> RevokeAsync(string clientId, string? secret, string? assertionType, string? assertion,
        string token, InvoiceMcpOAuthTokenService tokens, CancellationToken cancellationToken)
    {
        if (!clients.TryGetValue(clientId, out RegisteredClient? client) || client.RefreshBinding is not { } binding)
            return "invalid_client";
        string? authentication = await AuthenticateAsync(clientId, client, secret, assertionType, assertion,
            CimdAssertionEndpoint.Revoke, cancellationToken);
        if (authentication != null)
            return authentication;
        // An untrusted token_type_hint cannot establish whether this is a live access JWT (RFC 7009 section 2.2.1).
        if (token.Count(character => character == '.') == 2)
        {
            var access = await tokens.AuthenticateAsync(token, clientId);
            return access == null ? null : "unsupported_token_type";
        }
        return await transactions.RevokeRefreshAsync(token, clientId, binding, tokens, cancellationToken);
    }
}

public sealed partial class OAuthTransactionDomain
{
    internal async Task<string> StartRefreshAsync(OAuthRedeemedCode code, string callback,
        InvoiceMcpOAuthTokenService tokens, byte[] clientDigest, CancellationToken cancellationToken)
    {
        OAuthTransaction row = OAuthTransaction.StartRefresh(code, callback, clock.GetUtcNow(), tokens, clientDigest, out string token);
        _ = await repository.CreateAsync([row], replaceIfExist: false, cancellationToken: cancellationToken);
        return token;
    }

    internal async Task<OAuthTokenResult> RedeemRefreshAsync(string clientId, OAuthAuthorizationCodeFlow.RegisteredClient client,
        string token, string? scope, InvoiceMcpOAuthTokenService tokens, IBillerRegistration registration,
        CancellationToken cancellationToken)
    {
        byte[] binding = client.RefreshBinding ?? throw new InvalidOperationException("Refresh requires an authenticated client binding.");
        StorageKey? key = OAuthTransaction.FindRefreshKey(token, clientId, binding, tokens, out string family);
        OAuthTransaction? row = await LoadAsync(key, cancellationToken);
        if (row == null)
            return new(null, "invalid_grant");

        OAuthTransaction.RefreshSession session = row.ReadRefresh();
        OAuthBusinessGrant grant = session.Grant;
        InvoiceMcpScopes original = InvoiceMcpScopePolicy.Parse(grant.Scope);
        if (session.ClientId != clientId || session.Resource != tokens.Resource)
            return new(null, "invalid_grant");
        if (!OAuthTransaction.IsCurrent(session, token) || !client.RedirectUris.Contains(session.RedirectUri)
            || !InvoiceMcpScopePolicy.Allows(client.Scopes, original) || !tokens.Accepts(grant))
            return await InvalidateAsync();

        // An explicit subset narrows this access token only. Rotation retains the consented ceiling.
        if (scope != null && !InvoiceMcpScopePolicy.Allows(original, InvoiceMcpScopePolicy.Parse(scope)))
            return new(null, "invalid_scope");
        RegistrationStatus status = await registration.CheckAsync(new BillerAccount(grant.ManagementGroup, grant.Subject), cancellationToken);
        if (status == RegistrationStatus.Unavailable)
            return new(null, "temporarily_unavailable");
        if (status != RegistrationStatus.Active)
            return await InvalidateAsync();

        DateTimeOffset now = clock.GetUtcNow();
        if (row.ExpiresAt <= now)
            return new(null, "invalid_grant");
        OAuthTransaction next = row.RotateRefresh(session, family, now, tokens, binding, out string replacement);
        bool rotated = await TryUpdateAsync(next, cancellationToken);
        // A competing redemption won the ETag. Treat the duplicate as replay and revoke its successor too.
        if (!rotated)
            return await InvalidateAsync();

        OAuthRedeemedCode renewal = new(clientId, tokens.Resource, grant with
        {
            Scope = scope ?? grant.Scope,
        });
        return new(tokens.Issue(renewal, replacement), null);

        async Task<OAuthTokenResult> InvalidateAsync()
        {
            string? failure = await InvalidateFamilyAsync(key, cancellationToken);
            return new(null, failure ?? "invalid_grant");
        }
    }

    internal async Task<string?> RevokeRefreshAsync(string token, string clientId, byte[] digest,
        InvoiceMcpOAuthTokenService tokens, CancellationToken cancellationToken)
    {
        StorageKey? key = OAuthTransaction.FindRefreshKey(token, clientId, digest, tokens, out _);
        return await InvalidateFamilyAsync(key, cancellationToken);
    }

    private async Task<string?> InvalidateFamilyAsync(StorageKey? key, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            OAuthTransaction? current = await LoadAsync(key, cancellationToken);
            if (current == null)
                return null;
            bool revoked = await TryUpdateAsync(current.RevokeRefresh(DateTimeOffset.UnixEpoch), cancellationToken);
            if (revoked)
                return null;
        }
        return "temporarily_unavailable";
    }
}
