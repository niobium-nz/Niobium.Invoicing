using System.ComponentModel;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Customers;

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

    [McpServerTool(Name = "list_customers", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find customers of the signed-in biller by name. Returns a bounded directory page; follow nextCursor even if the filtered page is empty. Disabled customers are hidden by default.")]
    public static Task<CustomerPage> ListCustomersAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken,
        string? name = null, int limit = 25, string? cursor = null, bool includeDisabled = false)
    {
        var (biller, tenant) = RequireDirectoryAccess(context.User);
        return WithDirectoryAsync(context, flow => flow.ListAsync(biller, tenant, limit, cursor, name, includeDisabled, cancellationToken));
    }

    [McpServerTool(Name = "get_customer", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read one customer's current profile, disabled state and edit version.")]
    public static Task<CustomerRecord> GetCustomerAsync(Guid customerId, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant) = RequireDirectoryAccess(context.User);
        return WithDirectoryAsync(context, flow => flow.GetAsync(biller, tenant, customerId, cancellationToken));
    }

    [McpServerTool(Name = "create_customer", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Create a customer for the signed-in biller, not an Identity account. Choose a UUID once and retain it with the same details for retries.")]
    public static Task<CustomerMutationReceipt> CreateCustomerAsync(Guid customerId, CustomerDetails details,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant, actor) = RequireWriteAccess(context.User, InvoiceMcpScopePolicy.Customers);
        return WithDirectoryAsync(context, flow => flow.CreateAsync(biller, tenant, actor, customerId, details, cancellationToken));
    }

    [McpServerTool(Name = "update_customer", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replace one active customer's profile using its current version. Include all details to keep; omitted optional fields are cleared. Existing invoice snapshots are not edited.")]
    public static Task<CustomerMutationReceipt> UpdateCustomerAsync(Guid customerId, string version, CustomerDetails details,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant, actor) = RequireWriteAccess(context.User, InvoiceMcpScopePolicy.Customers);
        return WithDirectoryAsync(context, flow => flow.UpdateAsync(biller, tenant, actor, customerId, version, details, cancellationToken));
    }

    [McpServerTool(Name = "disable_customer", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Soft-disable the selected customer using its current version. Retains the customer's record and prior invoices; no email is sent.")]
    public static Task<CustomerMutationReceipt> DisableCustomerAsync(Guid customerId, string version,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var (biller, tenant, actor) = RequireWriteAccess(context.User, InvoiceMcpScopePolicy.Customers);
        return WithDirectoryAsync(context, flow => flow.DisableAsync(biller, tenant, actor, customerId, version, cancellationToken));
    }

    private static async Task<T> WithDirectoryAsync<T>(RequestContext<CallToolRequestParams> context, Func<CustomerDirectoryFlow, Task<T>> action)
    {
        try
        {
            return await action(context.Services!.GetRequiredService<CustomerDirectoryFlow>());
        }
        catch (ApplicationException error) when (error.ErrorCode is 400 or 403 or 404 or 409 or 412)
        {
            throw new McpException(error.ErrorCode switch
            {
                400 => "Check the customer profile, ID, edit version and paging input.",
                409 or 412 => "Customer conflict: read the current record before retrying.",
                _ => "Customer unavailable for this signed-in biller and management group.",
            });
        }
    }
}
