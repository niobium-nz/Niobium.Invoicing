using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Server.Authentication;
using System.Net.Http.Headers;
using System.Security.Claims;

namespace Niobium.Invoicing.Server;

/// <summary>Applies Invoicing identity before passing a request to the stateless MCP SDK endpoint.</summary>
public sealed class InvoiceMcp(InvoiceMcpEndpoint endpoint, IOptions<InvoiceMcpEntraOptions> entraOptions,
    IOptions<InvoiceOAuthOptions>? oauthOptions = null, InvoiceOAuthTokens? oauthTokens = null)
{
    [Function(nameof(InvoiceMcp))]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", "delete", Route = "mcp")] HttpRequest request)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (request.Headers.ContainsKey("Origin"))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        ClaimsPrincipal principal;
        if (oauthOptions?.Value.Enabled == true)
        {
            // The cutover is exclusive. Neither a pre-populated general API principal nor Entra may bypass this validator.
            InvoiceOAuthOptions settings = oauthOptions.Value;
            ClaimsPrincipal? verified = null;
            if (oauthTokens != null && request.Headers.Authorization.Count == 1
                && AuthenticationHeaderValue.TryParse(request.Headers.Authorization[0], out AuthenticationHeaderValue? authorization)
                && String.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                && !String.IsNullOrWhiteSpace(authorization.Parameter))
            {
                verified = await oauthTokens.ValidateAsync(authorization.Parameter, request.HttpContext.RequestAborted);
            }
            if (verified == null)
            {
                request.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
                request.HttpContext.Response.Headers.WWWAuthenticate =
                    $"Bearer resource_metadata=\"{settings.Issuer}/.well-known/oauth-protected-resource/mcp\", scope=\"{InvoiceOAuthOptions.ReadScope}\"";
                return new UnauthorizedResult();
            }
            principal = verified;
            request.HttpContext.User = principal;
        }
        else
        {
            // Preserve only the pre-cutover operational path while the new registration remains disabled.
            principal = request.HttpContext.User;
            if (!InvoiceMcpTools.TryReadIdentity(principal, out _, out _))
            {
                InvoiceMcpEntraOptions settings = entraOptions.Value;
                if (!settings.Enabled)
                {
                    request.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
                    return new UnauthorizedResult();
                }
                AuthenticateResult verified = await request.HttpContext.AuthenticateAsync(InvoiceMcpEntraOptions.AuthenticationScheme);
                if (!verified.Succeeded || verified.Principal == null)
                {
                    request.HttpContext.Response.Headers.WWWAuthenticate =
                        $"Bearer resource_metadata=\"{settings.MetadataUrl}\", scope=\"{settings.ReadScope} {settings.DraftScope}\"";
                    return new UnauthorizedResult();
                }
                ClaimsPrincipal? mapped = settings.MapBiller(verified.Principal);
                if (mapped == null)
                    return new StatusCodeResult(StatusCodes.Status403Forbidden);
                principal = mapped;
                request.HttpContext.User = principal;
            }
        }
        if (!principal.IsInRole(InvoiceMcpTools.ReadRole))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        if (!HttpMethods.IsPost(request.Method))
        {
            request.HttpContext.Response.Headers.Allow = HttpMethods.Post;
            return new StatusCodeResult(StatusCodes.Status405MethodNotAllowed);
        }

        return new HttpResult(endpoint.InvokeAsync);
    }

    [Function(nameof(InvoiceMcpProtectedResource))]
    public IActionResult InvoiceMcpProtectedResource(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = InvoiceMcpEntraOptions.MetadataRoute)] HttpRequest request)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (oauthOptions?.Value.Enabled == true)
        {
            InvoiceOAuthOptions configured = oauthOptions.Value;
            return new JsonResult(new
            {
                resource = configured.Resource,
                authorization_servers = new[] { configured.Issuer },
                scopes_supported = InvoiceOAuthOptions.SupportedScopes,
                bearer_methods_supported = new[] { "header" },
            });
        }
        InvoiceMcpEntraOptions settings = entraOptions.Value;
        if (!settings.Enabled)
            return new NotFoundResult();
        IResult metadata = Results.Json(new
        {
            resource = settings.ResourceUrl,
            authorization_servers = new[] { settings.AuthorizationServer },
            scopes_supported = new[] { settings.ReadScope, settings.DraftScope },
            bearer_methods_supported = new[] { "header" }
        });
        return new HttpResult(metadata.ExecuteAsync);
    }

    private sealed class HttpResult(RequestDelegate execute) : IActionResult
    {
        public Task ExecuteResultAsync(ActionContext context) => execute(context.HttpContext);
    }
}

/// <summary>Uses the SDK's POST delegate inside the Functions ASP.NET request without hosting a second listener.</summary>
public sealed class InvoiceMcpEndpoint
{
    private readonly RequestDelegate invoke;

    public InvoiceMcpEndpoint(IServiceProvider services)
    {
        RouteBuilder routes = new(services);
        routes.MapMcp("/mcp");
        Endpoint endpoint = routes.DataSources.SelectMany(source => source.Endpoints).Single();
        invoke = endpoint.RequestDelegate ?? throw new InvalidOperationException("The MCP POST handler is required.");
    }

    internal Task InvokeAsync(HttpContext context) => invoke(context);

    private sealed class RouteBuilder(IServiceProvider services) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider => services;
        public ICollection<EndpointDataSource> DataSources { get; } = [];
        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(services);
    }
}
