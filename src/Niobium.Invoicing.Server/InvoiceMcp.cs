using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using System.Net.Http.Headers;
using System.Security.Claims;

namespace Niobium.Invoicing.Server;

/// <summary>Applies Invoicing identity before passing a request to the stateless MCP SDK endpoint.</summary>
public sealed class InvoiceMcp(InvoiceMcpEndpoint endpoint, IOptions<InvoiceMcpEntraOptions> entraOptions,
    InvoiceMcpOAuthTokenService? scopedTokens = null, InvoiceMcpOAuthMetadata? scopedMetadata = null)
{
    [Function(nameof(InvoiceMcp))]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", "delete", Route = "mcp")] HttpRequest request)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (request.Headers.ContainsKey("Origin"))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        ClaimsPrincipal principal = request.HttpContext.User;
        if (principal.Identity?.IsAuthenticated == true && principal.HasClaim(claim => claim.Type == InvoiceAccessTokenMiddleware.ExchangeResourceClaim))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        if (scopedTokens != null && request.Headers.Authorization.Count == 1
            && AuthenticationHeaderValue.TryParse(request.Headers.Authorization[0], out AuthenticationHeaderValue? bearer)
            && String.Equals(bearer.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            ClaimsPrincipal? delegated = await scopedTokens.AuthenticateAsync(bearer.Parameter);
            principal = delegated ?? principal;
            request.HttpContext.User = principal;
        }
        if (!InvoiceMcpTools.TryReadIdentity(principal, out _, out _))
        {
            InvoiceMcpEntraOptions settings = entraOptions.Value;
            if (!settings.Enabled)
                return Challenge(request, settings);
            AuthenticateResult verified = await request.HttpContext.AuthenticateAsync(InvoiceMcpEntraOptions.AuthenticationScheme);
            if (!verified.Succeeded || verified.Principal == null)
                return Challenge(request, settings);
            ClaimsPrincipal? mapped = settings.MapBiller(verified.Principal);
            if (mapped == null)
                return new StatusCodeResult(StatusCodes.Status403Forbidden);
            principal = mapped;
            request.HttpContext.User = principal;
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
        if (scopedMetadata != null)
        {
            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return new JsonResult(scopedMetadata.ProtectedResource());
        }
        InvoiceMcpEntraOptions settings = entraOptions.Value;
        if (!settings.Enabled)
            return new NotFoundResult();
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        IResult metadata = Results.Json(new
        {
            resource = settings.ResourceUrl,
            authorization_servers = new[] { settings.AuthorizationServer },
            scopes_supported = new[] { settings.ReadScope, settings.DraftScope },
            bearer_methods_supported = new[] { "header" }
        });
        return new HttpResult(metadata.ExecuteAsync);
    }

    private UnauthorizedResult Challenge(HttpRequest request, InvoiceMcpEntraOptions settings)
    {
        request.HttpContext.Response.Headers.WWWAuthenticate = scopedMetadata?.Challenge ?? (settings.Enabled
            ? $"Bearer resource_metadata=\"{settings.MetadataUrl}\", scope=\"{settings.ReadScope} {settings.DraftScope}\""
            : "Bearer");
        return new UnauthorizedResult();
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
