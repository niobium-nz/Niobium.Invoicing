using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Server;

internal sealed partial class InvoiceMcpTools
{
    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Directory, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "list_invoices", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find saved invoices for the signed-in biller. If a continuation is returned, keep paging with the same filters even if this page is empty.")]
    public static async Task<InvoiceBrowsePage> ListInvoicesAsync(RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken, [Description("Optional billee ID from list_billees.")] Guid? billeeId = null,
        [Description("Storage page size: 1 to 50, default 25. Filtering may return fewer results.")] int? pageSize = null,
        [Description("Continuation from this listing. Keep the same billee filter and page size.")] string? continuation = null)
    {
        (Guid biller, Guid tenant) = RequireDirectoryAccess(context.User);
        InvoiceBrowseFlow flow = context.Services!.GetRequiredService<InvoiceBrowseFlow>();
        try
        {
            return await flow.ListAsync(biller, tenant, billeeId, pageSize, continuation, cancellationToken);
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 400)
        {
            throw new McpException("Check the billee ID, page size or continuation. Restart without the continuation if it expired.");
        }
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Directory, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "get_invoice", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read a saved invoice's amounts, parties, billing details and verified lines. Set includeHtmlLink for a temporary, clickable actual invoice view without notifying the billee. Unverified historical lines are not returned.")]
    public static async Task<InvoiceBrowseDetails> GetInvoiceAsync(
        [Description("Invoice ID from list_invoices or another Invoicing result.")] long invoiceId,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken,
        [Description("Return a 30-minute owned invoice HTML link as well as the saved details.")] bool includeHtmlLink = false)
    {
        (Guid biller, Guid tenant) = RequireDirectoryAccess(context.User);
        InvoiceBrowseFlow flow = context.Services!.GetRequiredService<InvoiceBrowseFlow>();
        try
        {
            InvoiceBrowseDetails details = await flow.GetAsync(biller, tenant, invoiceId, cancellationToken);
            if (!includeHtmlLink)
                return details;
            InvoiceVisualLinkService links = context.Services!.GetRequiredService<InvoiceVisualLinkService>();
            InvoiceHtmlLink link = await links.CreateInvoiceAsync(biller, tenant, invoiceId, cancellationToken);
            return details with { HtmlView = link };
        }
        catch (ApplicationException failure) when (failure.ErrorCode is 403 or 404)
        {
            throw new McpException("Invoice is unavailable to the signed-in biller.");
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 400)
        {
            throw new McpException("A valid invoice identifier is required.");
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 409)
        {
            throw new McpException("The saved invoice or verified line evidence is currently unavailable.");
        }
    }
}
