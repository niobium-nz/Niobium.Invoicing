using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Describes the configured Invoicing server and MCP resource for OAuth discovery.</summary>
public sealed class InvoiceMcpOAuthMetadata
{
    internal const string ProtectedResourceRoute = ".well-known/oauth-protected-resource/mcp";
    private readonly bool refresh;
    private readonly OAuthAuthorizationCodeFlow codes;
    private readonly string resourceMetadata;
    private readonly string issuer;
    private readonly Uri issuerOrigin;
    private readonly string resourceIdentifier;
    private readonly IReadOnlyList<string> clientAuthentication;
    private readonly IReadOnlyList<string> scopes;

    public InvoiceMcpOAuthMetadata(OAuthAuthorizationCodeFlow codes, InvoiceMcpOAuthTokenService tokens)
    {
        ArgumentNullException.ThrowIfNull(codes);
        ArgumentNullException.ThrowIfNull(tokens);
        this.codes = codes;
        refresh = codes.SupportsRefresh;
        issuer = tokens.Issuer;
        issuerOrigin = new(issuer);
        Uri resource = new(tokens.Resource);
        clientAuthentication = codes.TokenEndpointAuthenticationMethods;
        scopes = codes.SupportedScopes;
        if (issuerOrigin.AbsolutePath != "/" || resource.AbsolutePath != "/mcp" || resource.Query.Length != 0
            || tokens.Resource != codes.Resource || clientAuthentication.Count == 0)
            throw new ArgumentException("MCP OAuth discovery requires an issuer at the origin, an exact MCP resource and registered clients.", nameof(codes));
        resourceIdentifier = tokens.Resource;
        resourceMetadata = Url(resource, ProtectedResourceRoute);
        Challenge = $"Bearer resource_metadata=\"{resourceMetadata}\", scope=\"{codes.DefaultScopes}\"";
    }

    internal string Challenge { get; }

    internal string InvalidTokenChallenge => $"{Challenge}, error=\"invalid_token\"";

    internal string? MissingScopeChallenge(System.Security.Claims.ClaimsPrincipal principal, string required)
    {
        string? client = principal.FindFirst(InvoiceMcpOAuthTokenService.ClientClaim)?.Value;
        string? current = principal.FindFirst(InvoiceMcpOAuthTokenService.ScopeClaim)?.Value;
        if (client == null || current == null)
            return null;
        // Preserve all existing grant permissions, not just the new workflow scope.
        HashSet<string> union = new(current.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal)
            { InvoiceMcpScopePolicy.Read, required };
        string requested = String.Join(' ', scopes.Where(union.Contains));
        // A challenge asking for disallowed scopes cannot be satisfied by this client.
        if (union.Count != requested.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length
            || !codes.AllowsClientScopes(client, requested))
            return null;
        return $"Bearer resource_metadata=\"{resourceMetadata}\", error=\"insufficient_scope\", scope=\"{requested}\"";
    }

    internal object AuthorizationServer()
    {
        Dictionary<string, object> metadata = new()
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = Url(issuerOrigin, InvoiceMcpOAuthBrowser.AuthorizeRoute),
            ["token_endpoint"] = Url(issuerOrigin, InvoiceMcpOAuthToken.Route),
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = refresh ? new[] { "authorization_code", "refresh_token" } : new[] { "authorization_code" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = clientAuthentication,
            ["authorization_response_iss_parameter_supported"] = true,
            ["scopes_supported"] = scopes,
        };
        if (codes.SupportsClientIdMetadataDocument)
        {
            metadata["client_id_metadata_document_supported"] = true;
            metadata["token_endpoint_auth_signing_alg_values_supported"] = new[] { OAuthChatGptSignedClient.SigningAlgorithm };
            metadata["revocation_endpoint_auth_signing_alg_values_supported"] = new[] { OAuthChatGptSignedClient.SigningAlgorithm };
        }
        if (refresh)
        {
            metadata["revocation_endpoint"] = Url(issuerOrigin, InvoiceMcpOAuthToken.RevokeRoute);
            metadata["revocation_endpoint_auth_methods_supported"] = clientAuthentication.Where(method => method != "none").ToArray();
        }
        return metadata;
    }

    internal object ProtectedResource() => new
    {
        resource = resourceIdentifier,
        authorization_servers = new[] { issuer },
        scopes_supported = scopes,
        bearer_methods_supported = new[] { "header" },
    };

    private static string Url(Uri origin, string path) => new Uri(origin, "/" + path).AbsoluteUri;
}

public sealed class InvoiceMcpOAuthDiscovery(InvoiceMcpOAuthMetadata? metadata = null)
{
    [Function(nameof(InvoiceMcpOAuthAuthorizationServer))]
    public IActionResult InvoiceMcpOAuthAuthorizationServer(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = ".well-known/oauth-authorization-server")] HttpRequest request)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        return metadata == null ? new NotFoundResult() : new JsonResult(metadata.AuthorizationServer());
    }
}
