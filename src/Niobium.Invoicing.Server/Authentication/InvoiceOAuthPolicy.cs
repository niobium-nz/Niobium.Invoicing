using System.Security.Claims;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server.Authentication;

public sealed class InvoiceOAuthException(string error) : Exception("OAuth request was rejected.")
{
    public string Error { get; } = error;
}

/// <summary>Resolves business identity and the intersection of requested, client, resource and user scopes.</summary>
public sealed class InvoiceOAuthPolicy(IOptions<InvoiceOAuthOptions> options)
{
    public InvoiceOAuthOptions Settings
    {
        get
        {
            InvoiceOAuthOptions configured = options.Value;
            if (!configured.Enabled || !configured.IsValid())
                throw new InvoiceOAuthException("temporarily_unavailable");
            return configured;
        }
    }

    public InvoiceOAuthClient Client(string clientId, string grantType)
    {
        InvoiceOAuthClient? client = Settings.Clients.SingleOrDefault(entry => entry.ClientId == clientId);
        if (client == null)
            throw new InvoiceOAuthException("invalid_client");
        if (!client.AllowedGrantTypes.Contains(grantType, StringComparer.Ordinal))
            throw new InvoiceOAuthException("unauthorized_client");
        return client;
    }

    public void Resource(string resource)
    {
        if (resource != Settings.Resource)
            throw new InvoiceOAuthException("invalid_target");
    }

    public OAuthAuthorizationRequest Authorization(InvoiceOAuthClient client, string redirectUri, string resource,
        string? scope, string state, string challenge, string method)
    {
        // Never redirect an error to an unregistered callback.
        if (!client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
            throw new InvoiceOAuthException("invalid_request");
        Resource(resource);
        if (String.IsNullOrWhiteSpace(state) || state.Length > 1024 || method != "S256" || !OAuthTransaction.IsHandle(challenge))
            throw new InvoiceOAuthException("invalid_request");
        string[] requested = ParseScopes(scope);
        return new OAuthAuthorizationRequest(client.ClientId, redirectUri, resource, String.Join(' ', requested), state, challenge);
    }

    public OAuthBusinessGrant Resolve(ClaimsPrincipal assertion, InvoiceOAuthClient client, string? requestedScope)
    {
        if (assertion.Identity?.IsAuthenticated != true
            || !Guid.TryParse(Single(assertion, ClaimTypes.Sid), out Guid subject)
            || !Guid.TryParse(Single(assertion, ClaimTypes.GroupSid), out Guid application)
            || application != Settings.IdentityApplicationId)
            throw new InvoiceOAuthException("invalid_grant");
        return Resolve(subject, client, requestedScope);
    }

    public OAuthBusinessGrant Resolve(Guid subject, InvoiceOAuthClient client, string? requestedScope)
    {
        InvoiceOAuthBiller? biller = Settings.Billers.SingleOrDefault(entry => entry.SubjectId == subject);
        if (biller == null)
            throw new InvoiceOAuthException("access_denied");
        string[] requested = ParseScopes(requestedScope);
        string[] granted = InvoiceOAuthOptions.SupportedScopes.Where(scope => requested.Contains(scope, StringComparer.Ordinal)
            && client.AllowedScopes.Contains(scope, StringComparer.Ordinal)
            && biller.AllowedScopes.Contains(scope, StringComparer.Ordinal)).ToArray();
        if (!granted.Contains(InvoiceOAuthOptions.ReadScope, StringComparer.Ordinal))
            throw new InvoiceOAuthException("invalid_scope");
        return new OAuthBusinessGrant(subject, biller.BillerId, biller.ManagementGroupId, String.Join(' ', granted));
    }

    public static string? Single(ClaimsPrincipal principal, string type)
    {
        Claim[] claims = principal.FindAll(type).ToArray();
        return claims.Length == 1 ? claims[0].Value : null;
    }

    public static string[] ParseScopes(string? scope)
    {
        if (scope == null)
            return [InvoiceOAuthOptions.ReadScope];
        if (scope.Length is 0 or > 1024)
            throw new InvoiceOAuthException("invalid_scope");
        string[] scopes = scope.Split(' ', StringSplitOptions.None);
        if (scopes.Any(value => !InvoiceOAuthOptions.SupportedScopes.Contains(value, StringComparer.Ordinal))
            || scopes.Distinct(StringComparer.Ordinal).Count() != scopes.Length)
            throw new InvoiceOAuthException("invalid_scope");
        return scopes;
    }
}
