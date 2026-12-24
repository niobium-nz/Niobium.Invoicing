using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

public sealed partial class InvoiceLifecycleFunctions
{
    private static readonly JsonSerializerOptions ItemJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Returns the owner's logical invoice lines through the application API, irrespective of storage layout.</summary>
    [Function(nameof(GetInvoiceItems))]
    public async Task<IActionResult> GetInvoiceItems(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "{issuer}/invoices/{invoice}/items")] HttpRequest request,
        string issuer, string invoice, CancellationToken cancellationToken)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (String.Equals(request.HttpContext.User.Identity?.AuthenticationType, InvoiceMcpOAuthTokenService.AuthenticationScheme,
                StringComparison.Ordinal))
            return new UnauthorizedResult();
        if (!Guid.TryParseExact(issuer, "D", out Guid biller) || biller == Guid.Empty
            || !Int64.TryParse(invoice, NumberStyles.None, CultureInfo.InvariantCulture, out long invoiceID))
            return new BadRequestResult();
        IActionResult? rejection = Authorize(request, biller, invoiceID, out Guid tenant);
        if (rejection != null)
            return rejection;
        try { _ = Invoice.ParseID(invoiceID); }
        catch (ArgumentOutOfRangeException) { return new BadRequestResult(); }

        InvoiceItem[] lines = await flow.GetItemsAsync(biller, invoiceID, tenant, cancellationToken);
        return new JsonResult(lines, ItemJson);
    }
}
