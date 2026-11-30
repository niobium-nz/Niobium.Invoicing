using System.ComponentModel;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Flows;
using Niobium.Platform;

namespace Niobium.Invoicing.Server;

[McpServerToolType]
internal sealed class InvoiceMcpTools
{
    internal const string ReadRole = "invoicing.mcp.read";

    internal static bool TryReadIdentity(ClaimsPrincipal? principal, out Guid biller, out Guid tenant)
    {
        biller = Guid.Empty;
        tenant = Guid.Empty;
        return principal?.Identity?.IsAuthenticated == true
            && principal.TryGetClaim(ClaimTypes.Sid, out biller) && biller != Guid.Empty
            && principal.TryGetClaim(ClaimTypes.GroupSid, out tenant) && tenant != Guid.Empty;
    }

    [McpServerTool(Name = "get_invoice_status", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read the signed-in biller's invoice preparation, delivery and cancellation status.")]
    public static async Task<InvoiceLifecycleStatus> GetStatusAsync(
        [Description("The invoice identifier issued by Invoicing.")] long invoiceId,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        (Guid biller, Guid tenant) = RequireReadAccess(context.User);
        InvoiceLifecycleFlow flow = context.Services!.GetRequiredService<InvoiceLifecycleFlow>();
        try
        {
            return await flow.GetAsync(biller, invoiceId, tenant, cancellationToken);
        }
        catch (ApplicationException failure) when (failure.ErrorCode is 403 or 404)
        {
            throw new McpException("Invoice is unavailable to the signed-in biller.");
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 400)
        {
            throw new McpException("A valid invoice identifier is required.");
        }
    }

    [McpServerTool(Name = "preview_invoice_draft", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Calculate a new invoice draft for one of the signed-in biller's customers using current tax and currency settings.")]
    public static async Task<InvoiceDraftPreview> PreviewAsync(
        [Description("The existing customer identifier.")] Guid customerId,
        [Description("One to 100 lines with unit price in cents and whole-unit quantity.")] IReadOnlyList<InvoiceDraftLine> lines,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken,
        [Description("Optional ISO 8601 due time. The default is seven days from today.")] DateTimeOffset? dueBy = null)
    {
        (Guid biller, Guid tenant) = RequireReadAccess(context.User);
        InvoiceDraftPreviewFlow flow = context.Services!.GetRequiredService<InvoiceDraftPreviewFlow>();
        try
        {
            return await flow.RunAsync(biller, tenant, customerId, lines, dueBy, cancellationToken);
        }
        catch (ApplicationException failure) when (failure.ErrorCode is 403 or 404)
        {
            throw new McpException("Draft profiles are unavailable to the signed-in biller.");
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 400)
        {
            throw new McpException("The draft does not satisfy invoice billing rules. Check the customer, due date and amounts.");
        }
    }

    private static (Guid Biller, Guid Tenant) RequireReadAccess(ClaimsPrincipal? principal)
    {
        if (!TryReadIdentity(principal, out Guid biller, out Guid tenant) || !principal!.IsInRole(ReadRole))
            throw new McpException("The signed-in biller needs permission to use Invoicing MCP.");
        return (biller, tenant);
    }
}
