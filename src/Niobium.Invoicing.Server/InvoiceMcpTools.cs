using System.ComponentModel;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;
using Niobium.Platform;

namespace Niobium.Invoicing.Server;

[McpServerToolType]
internal sealed partial class InvoiceMcpTools
{
    internal const string ReadRole = "invoicing.mcp.read";
    internal const string DraftRole = "invoicing.mcp.draft";
    internal const string CreateDraftTool = "create_invoice_draft";

    internal static bool TryReadIdentity(ClaimsPrincipal? principal, out Guid biller, out Guid tenant)
    {
        biller = Guid.Empty;
        tenant = Guid.Empty;
        return principal?.Identity?.IsAuthenticated == true
            && principal.TryGetClaim(ClaimTypes.Sid, out biller) && biller != Guid.Empty
            && principal.TryGetClaim(ClaimTypes.GroupSid, out tenant) && tenant != Guid.Empty;
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Read, InvoiceMcpActorBoundary.BillerRead)]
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

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Read, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "preview_invoice_draft", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Calculate a new invoice draft for one of the signed-in biller's billees using current tax and currency settings.")]
    public static async Task<InvoiceDraftPreview> PreviewAsync(
        [Description("The existing billee identifier.")] Guid billeeId,
        [Description("One to 100 lines with unit price in cents and whole-unit quantity.")] IReadOnlyList<InvoiceDraftLine> lines,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken,
        [Description("Optional ISO 8601 due time. The default is seven days from today.")] DateTimeOffset? dueBy = null)
    {
        (Guid biller, Guid tenant) = RequireReadAccess(context.User);
        InvoiceDraftPreviewFlow flow = context.Services!.GetRequiredService<InvoiceDraftPreviewFlow>();
        try
        {
            return await flow.RunAsync(biller, tenant, billeeId, lines, dueBy, cancellationToken);
        }
        catch (ApplicationException failure) when (failure.ErrorCode is 403 or 404 or 409)
        {
            throw new McpException("Draft profiles are unavailable to the signed-in biller.");
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 400)
        {
            throw new McpException("The draft does not satisfy invoice billing rules. Check the billee, due date and amounts.");
        }
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Read, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "get_invoice_draft", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read a saved draft owned by the signed-in biller.")]
    public static async Task<SavedInvoiceDraft> GetDraftAsync(Guid draftId, RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken)
    {
        (Guid biller, Guid tenant) = RequireReadAccess(context.User);
        InvoiceDraftFlow flow = context.Services!.GetRequiredService<InvoiceDraftFlow>();
        try
        {
            return await flow.GetAsync(biller, tenant, draftId, cancellationToken);
        }
        catch (ApplicationException failure) when (failure.ErrorCode is 400 or 403 or 404)
        {
            throw new McpException("The draft is unavailable to the signed-in biller.");
        }
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Draft, InvoiceMcpActorBoundary.AttributedBillerWrite)]
    [McpServerTool(Name = CreateDraftTool, ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Save a new invoice draft for one of the signed-in biller's billees. Retrying the same draft ID and input returns the saved draft.")]
    public static async Task<SavedInvoiceDraft> CreateDraftAsync(
        [Description("A client-generated UUID retained for exact retries.")] Guid draftId,
        InvoiceDraftContent draft, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        (Guid biller, Guid tenant) = RequireReadAccess(context.User);
        ClaimsPrincipal principal = context.User!;
        if (!principal.IsInRole(DraftRole))
            throw new McpException("The signed-in biller needs permission to create drafts.");
        Guid actor = biller;
        if (principal.Identity?.AuthenticationType == InvoiceMcpOAuthTokenService.AuthenticationScheme
            && (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out actor) || actor == Guid.Empty))
            throw new McpException("The signed-in account could not be attributed to the draft.");
        InvoiceDraftFlow flow = context.Services!.GetRequiredService<InvoiceDraftFlow>();
        try
        {
            return await flow.CreateAsync(biller, tenant, draftId, actor, draft, cancellationToken);
        }
        catch (ApplicationException failure) when (failure.ErrorCode is 400 or 403 or 404)
        {
            throw new McpException("Check the draft ID, billee and line input.");
        }
        catch (ApplicationException failure) when (failure.ErrorCode == 409)
        {
            throw new McpException("This draft ID is already in use.");
        }
    }

    private static (Guid Biller, Guid Tenant) RequireReadAccess(ClaimsPrincipal? principal)
    {
        if (!TryReadIdentity(principal, out Guid biller, out Guid tenant) || !principal!.IsInRole(ReadRole))
            throw new McpException("The signed-in biller needs permission to use Invoicing MCP.");
        return (biller, tenant);
    }
}
