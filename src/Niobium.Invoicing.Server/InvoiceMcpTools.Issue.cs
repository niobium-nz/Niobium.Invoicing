using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Server;

internal sealed partial class InvoiceMcpTools
{
    internal const string IssueRole = InvoiceMcpScopePolicy.Issue;
    internal const string IssueTool = "issue_invoice";

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Directory, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "preview_invoice_issue", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Review editable billing details and exact totals for a selected billee before issuing. Set includeHtmlLink for a temporary, clickable document preview. No invoice or draft is saved, and nothing is sent.")]
    public static async Task<InvoiceIssueQuote> PreviewIssueAsync(InvoiceIssueInput input,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken,
        [Description("Return a 30-minute HTML preview link instead of only the numeric quote.")] bool includeHtmlLink = false)
    {
        (Guid biller, Guid tenant) = RequireDirectoryAccess(context.User);
        InvoiceMcpIssueFlow flow = context.Services!.GetRequiredService<InvoiceMcpIssueFlow>();
        return await InvoiceMcpFailurePolicy.InvokeAsync(InvoiceMcpUseCase.IssuePreview, async () =>
        {
            if (!includeHtmlLink)
                return await flow.PreviewAsync(biller, tenant, input, cancellationToken);
            InvoiceRenderedPreview rendered = await flow.RenderPreviewAsync(biller, tenant, input, cancellationToken);
            InvoiceVisualLinkService links = context.Services!.GetRequiredService<InvoiceVisualLinkService>();
            InvoiceHtmlLink link = await links.CreatePreviewAsync(biller, tenant, rendered.Html, cancellationToken);
            return rendered.Quote with { HtmlPreview = link };
        });
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Issue, InvoiceMcpActorBoundary.ReviewedIssueWrite)]
    [McpServerTool(Name = IssueTool, ReadOnly = false, Destructive = true,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Issue a real invoice without sending it. Ask the biller to confirm the reviewed details and amount first. Retrying the same operation ID with the same reviewed input returns its receipt.")]
    public static async Task<InvoiceIssueReceipt> IssueAsync(
        [Description("Stable client-generated UUID. Reuse it after a timeout with the identical input and quote.")] Guid operationId,
        InvoiceIssueInput input,
        [Description("Due timestamp from preview_invoice_issue.")] DateTimeOffset reviewedDueBy,
        [Description("Revision from preview_invoice_issue.")] string reviewRevision,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        (Guid biller, Guid tenant, Guid actor) = RequireWriteAccess(context.User, IssueRole);
        InvoiceMcpIssueFlow flow = context.Services!.GetRequiredService<InvoiceMcpIssueFlow>();
        return await InvoiceMcpFailurePolicy.InvokeAsync(InvoiceMcpUseCase.Issue,
            () => flow.IssueAsync(biller, tenant, actor, operationId, input, reviewedDueBy, reviewRevision, cancellationToken));
    }
}
