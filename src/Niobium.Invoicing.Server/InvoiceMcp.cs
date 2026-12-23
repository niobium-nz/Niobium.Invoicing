using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;
using System.Net.Http.Headers;
using System.Security.Claims;

namespace Niobium.Invoicing.Server;

/// <summary>Applies Invoicing identity before passing a request to the stateless MCP SDK endpoint.</summary>
public sealed class InvoiceMcp(InvoiceMcpEndpoint endpoint,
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
        // Previously issued application tokens have an eight-hour lifetime. Refuse both
        // the historical marker and the new shared marker, even if a stored role is MCP-enabled.
        if (principal.Identity?.IsAuthenticated == true && principal.HasClaim(claim =>
            claim.Type is Niobium.Identity.Constants.ApplicationExchangeResourceClaim or "NB-InvoicingExchangeResource"))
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
            request.HttpContext.Response.Headers.WWWAuthenticate = scopedMetadata?.Challenge ?? "Bearer";
            return new UnauthorizedResult();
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
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = InvoiceMcpOAuthMetadata.ProtectedResourceRoute)] HttpRequest request)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        return scopedMetadata == null ? new NotFoundResult() : new JsonResult(scopedMetadata.ProtectedResource());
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
