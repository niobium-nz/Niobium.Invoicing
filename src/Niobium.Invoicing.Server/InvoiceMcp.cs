using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Azure.Functions.Worker;
using System.Security.Claims;

namespace Niobium.Invoicing.Server;

/// <summary>Applies Invoicing identity before passing a request to the stateless MCP SDK endpoint.</summary>
public sealed class InvoiceMcp(InvoiceMcpEndpoint endpoint)
{
    [Function(nameof(InvoiceMcp))]
    public IActionResult Run([HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", "delete", Route = "mcp")] HttpRequest request)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (request.Headers.ContainsKey("Origin"))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        ClaimsPrincipal principal = request.HttpContext.User;
        if (!InvoiceMcpTools.TryReadIdentity(principal, out _, out _))
        {
            request.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
            return new UnauthorizedResult();
        }
        if (!principal.IsInRole(InvoiceMcpTools.ReadRole))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        if (!HttpMethods.IsPost(request.Method))
        {
            request.HttpContext.Response.Headers.Allow = HttpMethods.Post;
            return new StatusCodeResult(StatusCodes.Status405MethodNotAllowed);
        }

        return new McpResult(endpoint);
    }

    private sealed class McpResult(InvoiceMcpEndpoint endpoint) : IActionResult
    {
        public Task ExecuteResultAsync(ActionContext context) => endpoint.InvokeAsync(context.HttpContext);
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
