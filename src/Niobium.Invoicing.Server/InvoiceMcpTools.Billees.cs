using System.ComponentModel;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;

namespace Niobium.Invoicing.Server;

internal sealed partial class InvoiceMcpTools
{
    private static (Guid Biller, Guid Tenant) RequireDirectoryAccess(ClaimsPrincipal? principal)
    {
        var owner = RequireReadAccess(principal);
        if (!principal!.IsInRole(InvoiceMcpScopePolicy.Directory))
            throw new McpException("The signed-in biller needs directory access.");
        return owner;
    }

    private static (Guid Biller, Guid Tenant, Guid Actor) RequireWriteAccess(ClaimsPrincipal? principal, string role)
    {
        var (biller, tenant) = RequireReadAccess(principal);
        if (!principal!.IsInRole(role))
            throw new McpException("The signed-in biller does not have permission for this operation.");
        Guid actor = biller;
        if (principal.Identity?.AuthenticationType == InvoiceMcpOAuthTokenService.AuthenticationScheme
            && (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out actor) || actor == Guid.Empty))
            throw new McpException("The signed-in account could not be attributed to this action.");
        return (biller, tenant, actor);
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Directory, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "list_billees", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find billees of the signed-in biller by name. Returns a bounded directory page; follow nextCursor even if the filtered page is empty. Disabled billees are hidden by default.")]
    public static Task<BilleePage> ListBilleesAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken,
        string? name = null, int limit = 25, string? cursor = null, bool includeDisabled = false)
    {
        var (biller, tenant) = RequireDirectoryAccess(context.User);
        return WithDirectoryAsync(context, flow => flow.ListAsync(biller, tenant, limit, cursor, name, includeDisabled, cancellationToken));
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Directory, InvoiceMcpActorBoundary.BillerRead)]
    [McpServerTool(Name = "get_billee", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read one billee's current profile, disabled state and edit version.")]
    public static Task<BilleeRecord> GetBilleeAsync(Guid billeeId, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant) = RequireDirectoryAccess(context.User);
        return WithDirectoryAsync(context, flow => flow.GetAsync(biller, tenant, billeeId, cancellationToken));
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Billees, InvoiceMcpActorBoundary.AttributedBillerWrite)]
    [McpServerTool(Name = "create_billee", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Create a billee for the signed-in biller, not an Identity account. Choose a UUID once and retain it with the same details for retries.")]
    public static Task<BilleeMutationReceipt> CreateBilleeAsync(Guid billeeId, BilleeDetails details,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant, actor) = RequireWriteAccess(context.User, InvoiceMcpScopePolicy.Billees);
        return WithDirectoryAsync(context, flow => flow.CreateAsync(biller, tenant, actor, billeeId, details, cancellationToken));
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Billees, InvoiceMcpActorBoundary.AttributedBillerWrite)]
    [McpServerTool(Name = "update_billee", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replace one active billee's profile using its current version. Include all details to keep; omitted optional fields are cleared. Existing invoice snapshots are not edited.")]
    public static Task<BilleeMutationReceipt> UpdateBilleeAsync(Guid billeeId, string version, BilleeDetails details,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant, actor) = RequireWriteAccess(context.User, InvoiceMcpScopePolicy.Billees);
        return WithDirectoryAsync(context, flow => flow.UpdateAsync(biller, tenant, actor, billeeId, version, details, cancellationToken));
    }

    [InvoiceMcpCapabilityAttribute(InvoiceMcpCapability.Billees, InvoiceMcpActorBoundary.AttributedBillerWrite)]
    [McpServerTool(Name = "disable_billee", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Soft-disable the selected billee using its current version. Retains the billee's record and prior invoices; no email is sent.")]
    public static Task<BilleeMutationReceipt> DisableBilleeAsync(Guid billeeId, string version,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant, actor) = RequireWriteAccess(context.User, InvoiceMcpScopePolicy.Billees);
        return WithDirectoryAsync(context, flow => flow.DisableAsync(biller, tenant, actor, billeeId, version, cancellationToken));
    }

    private static async Task<T> WithDirectoryAsync<T>(RequestContext<CallToolRequestParams> context, Func<BilleeDirectoryFlow, Task<T>> action)
    {
        try
        {
            return await action(context.Services!.GetRequiredService<BilleeDirectoryFlow>());
        }
        catch (ApplicationException error) when (error.ErrorCode is 400 or 403 or 404 or 409 or 412)
        {
            throw new McpException(error.ErrorCode switch
            {
                400 => "Check the billee profile, ID, edit version and paging input.",
                409 or 412 => "Billee conflict: read the current record before retrying.",
                _ => "Billee unavailable for this signed-in biller and management group.",
            });
        }
    }
}
