using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server.Authentication;

/// <summary>Prevents the generic exchange from copying an integration application ID into a business-tenant claim.</summary>
public sealed class InvoiceTokenExchangeGuard(IOptions<IdentityServiceOptions> platform) : IMiddleware
{
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        string legacyPath = "/" + platform.Value.AccessTokenEndpoint.TrimStart('/');
        if (context.Request.Path.Equals(legacyPath, StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals("/token", StringComparison.OrdinalIgnoreCase))
        {
            InvoiceOAuthHttp.NoStore(context.Response);
            context.Response.StatusCode = StatusCodes.Status410Gone;
            await context.Response.WriteAsJsonAsync(new { error = "invalid_request", token_endpoint = "/oauth/token" }, context.RequestAborted);
            return;
        }
        await next(context);
    }
}
