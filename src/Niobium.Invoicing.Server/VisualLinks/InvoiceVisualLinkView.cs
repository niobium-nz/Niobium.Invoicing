using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Niobium.Invoicing.Server;

/// <summary>Browser view for the short-lived biller capability, separate from recipient links.</summary>
public sealed class InvoiceVisualLinkView
{
    [Function(nameof(InvoiceVisualLinkView))]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "invoice-views/{handle}")] HttpRequest request,
        string handle, FunctionContext context, CancellationToken cancellationToken)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        request.HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        request.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        request.HttpContext.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        request.HttpContext.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        InvoiceVisualLinkService service = context.InstanceServices.GetRequiredService<InvoiceVisualLinkService>();
        string? document = await service.RenderAsync(handle, cancellationToken);
        return document == null ? new NotFoundResult() : new ContentResult
        {
            Content = document,
            ContentType = "text/html; charset=utf-8",
            StatusCode = StatusCodes.Status200OK
        };
    }
}
