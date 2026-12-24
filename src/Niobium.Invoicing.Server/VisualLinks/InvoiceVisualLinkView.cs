using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Niobium.Invoicing.Server;

/// <summary>Browser view for the short-lived biller capability, separate from recipient links.</summary>
public sealed class InvoiceVisualLinkView
{
    // The opaque fragment stays in the browser. The HTTP URL never contains the
    // capability (including in request URL telemetry). Post exactly its value as
    // a native same-origin form, then the browser displays the server HTML.
    internal const string Bootstrap = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="referrer" content="no-referrer"><title>Open invoice</title></head>
        <body><p id="status">Opening your invoice…</p>
        <noscript>This private invoice link requires a browser with JavaScript enabled. Reopen the original link.</noscript>
        <script>
        (() => {
          const handle = location.hash.slice(1);
          if (!/^[A-Za-z0-9_-]{43}$/.test(handle)) {
            document.getElementById('status').textContent = 'This invoice link is invalid or incomplete.';
            return;
          }
          const form = document.createElement('form');
          form.method = 'post';
          form.action = location.pathname;
          const field = document.createElement('input');
          field.type = 'hidden';
          field.name = 'handle';
          field.value = handle;
          form.appendChild(field);
          document.body.appendChild(form);
          form.submit();
        })();
        </script></body></html>
        """;

    [Function(nameof(InvoiceVisualLinkView))]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = "invoice-views")] HttpRequest request,
        FunctionContext context, CancellationToken cancellationToken)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        request.HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        request.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        request.HttpContext.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        bool opening = HttpMethods.IsGet(request.Method);
        request.HttpContext.Response.Headers["Content-Security-Policy"] = opening
            ? "frame-ancestors 'none'; base-uri 'none'; form-action 'self'"
            : "frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        if (request.QueryString.HasValue)
            return new NotFoundResult();
        if (opening)
            return Html(Bootstrap);
        if (!HttpMethods.IsPost(request.Method))
            return new NotFoundResult();

        string? handle = await ReadHandleAsync(request, cancellationToken);
        if (handle == null)
            return new NotFoundResult();
        InvoiceVisualLinkService service = context.InstanceServices.GetRequiredService<InvoiceVisualLinkService>();
        string? document = await service.RenderAsync(handle, cancellationToken);
        return document == null ? new NotFoundResult() : Html(document);
    }

    private static ContentResult Html(string document) => new()
    {
        Content = document,
        ContentType = "text/html; charset=utf-8",
        StatusCode = StatusCodes.Status200OK
    };

    private static async Task<string?> ReadHandleAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        const string prefix = "handle=";
        const int expected = 7 + 43;
        string? contentType = request.ContentType?.Split(';', 2)[0].Trim();
        if (!String.Equals(contentType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || (request.ContentLength.HasValue && request.ContentLength != expected))
            return null;
        // All allowed handle characters are ASCII form-safe. Never parse arbitrary
        // form fields, query parameters or an unbounded request body.
        byte[] encoded = new byte[expected + 1];
        int count = 0;
        while (count < encoded.Length)
        {
            int read = await request.Body.ReadAsync(encoded.AsMemory(count), cancellationToken);
            if (read == 0)
                break;
            count += read;
        }
        if (count != expected)
            return null;
        string body = Encoding.ASCII.GetString(encoded, 0, count);
        if (!body.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        string handle = body[prefix.Length..];
        return InvoiceVisualLinkKey.FromHandle(handle) != null ? handle : null;
    }
}
