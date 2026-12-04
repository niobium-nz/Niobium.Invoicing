using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using FromBodyAttribute = Microsoft.Azure.Functions.Worker.Http.FromBodyAttribute;

namespace Niobium.Invoicing.Server;

public sealed partial class InvoiceLifecycleFunctions
{
    [Function(nameof(GetInvoiceRecipientLink))]
    public async Task<IActionResult> GetInvoiceRecipientLink(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "{issuer}/invoices/{invoice}/recipient-link")] HttpRequest request,
        Guid issuer, long invoice, CancellationToken cancellationToken)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        IActionResult? rejection = Authorize(request, issuer, invoice, out Guid tenant);
        if (rejection != null)
            return rejection;
        return new OkObjectResult(await flow.GetRecipientLinkAsync(issuer, invoice, tenant, cancellationToken));
    }

    [Function(nameof(RevokeInvoiceRecipientLink))]
    public Task<IActionResult> RevokeInvoiceRecipientLink(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "{issuer}/invoices/{invoice}/recipient-link/revoke")] HttpRequest request,
        Guid issuer, long invoice, [FromBody] ChangeInvoiceRecipientLinkRequest? body, CancellationToken cancellationToken)
        => ChangeRecipientLink(request, issuer, invoice, body, InvoiceRecipientLinkAction.Revoke, cancellationToken);

    [Function(nameof(ReplaceInvoiceRecipientLink))]
    public Task<IActionResult> ReplaceInvoiceRecipientLink(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "{issuer}/invoices/{invoice}/recipient-link/replace")] HttpRequest request,
        Guid issuer, long invoice, [FromBody] ChangeInvoiceRecipientLinkRequest? body, CancellationToken cancellationToken)
        => ChangeRecipientLink(request, issuer, invoice, body, InvoiceRecipientLinkAction.Replace, cancellationToken);

    private async Task<IActionResult> ChangeRecipientLink(HttpRequest request, Guid issuer, long invoice,
        ChangeInvoiceRecipientLinkRequest? body, InvoiceRecipientLinkAction action, CancellationToken cancellationToken)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        IActionResult? rejection = Authorize(request, issuer, invoice, out Guid tenant);
        if (rejection != null)
            return rejection;
        if (body == null)
            return new BadRequestResult();
        return new OkObjectResult(await flow.ChangeRecipientLinkAsync(issuer, invoice, tenant, body, action, cancellationToken));
    }
}
