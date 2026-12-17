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
    private readonly string issuer;
    private readonly Uri issuerOrigin;
    private readonly string resourceIdentifier;
    private readonly IReadOnlyList<string> clientAuthentication;
    private static readonly string[] Scopes = [InvoiceMcpTools.ReadRole, InvoiceMcpTools.DraftRole];

    public InvoiceMcpOAuthMetadata(OAuthAuthorizationCodeFlow codes, InvoiceMcpOAuthTokenService tokens)
    {
        ArgumentNullException.ThrowIfNull(codes);
        ArgumentNullException.ThrowIfNull(tokens);
        refresh = codes.SupportsRefresh;
        issuer = tokens.Issuer;
        issuerOrigin = new(issuer);
        Uri resource = new(tokens.Resource);
        clientAuthentication = codes.TokenEndpointAuthenticationMethods;
        if (issuerOrigin.AbsolutePath != "/" || resource.AbsolutePath != "/mcp" || resource.Query.Length != 0
            || tokens.Resource != codes.Resource || clientAuthentication.Count == 0)
            throw new ArgumentException("MCP OAuth discovery requires an issuer at the origin, an exact MCP resource and registered clients.", nameof(codes));
        resourceIdentifier = tokens.Resource;
        Challenge = $"Bearer resource_metadata=\"{Url(resource, ProtectedResourceRoute)}\", scope=\"{codes.DefaultScopes}\"";
    }

    internal string Challenge { get; }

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
            ["scopes_supported"] = Scopes,
        };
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
        scopes_supported = Scopes,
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
