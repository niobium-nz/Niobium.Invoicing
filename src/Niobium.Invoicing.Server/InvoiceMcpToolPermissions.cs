using Niobium.Invoicing.Authentication;
using System.Collections.Frozen;
using System.Security.Claims;

namespace Niobium.Invoicing.Server;

/// <summary>The same immutable per-tool rules govern SDK discovery, invocation and OAuth HTTP admission.</summary>
internal static class InvoiceMcpToolPermissions
{
    private const string Browse = "The signed-in biller needs permission to browse billee and invoice details.";
    private const string Manage = "The signed-in biller needs permission to manage billees.";
    private static readonly FrozenDictionary<string, (string Role, string Message)> Rules =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["get_invoice_status"] = (InvoiceMcpScopePolicy.Read, "The signed-in biller needs permission to read invoices."),
            ["preview_invoice_draft"] = (InvoiceMcpScopePolicy.Read, "The signed-in biller needs permission to read invoices."),
            ["get_invoice_draft"] = (InvoiceMcpScopePolicy.Read, "The signed-in biller needs permission to read invoices."),
            [InvoiceMcpTools.CreateDraftTool] = (InvoiceMcpScopePolicy.Draft, "The signed-in biller needs permission to create drafts."),
            ["list_billees"] = (InvoiceMcpScopePolicy.Directory, Browse),
            ["get_billee"] = (InvoiceMcpScopePolicy.Directory, Browse),
            ["list_invoices"] = (InvoiceMcpScopePolicy.Directory, Browse),
            ["get_invoice"] = (InvoiceMcpScopePolicy.Directory, Browse),
            ["preview_invoice_issue"] = (InvoiceMcpScopePolicy.Directory, Browse),
            ["create_billee"] = (InvoiceMcpScopePolicy.Billees, Manage),
            ["update_billee"] = (InvoiceMcpScopePolicy.Billees, Manage),
            ["disable_billee"] = (InvoiceMcpScopePolicy.Billees, Manage),
            ["issue_invoice"] = (InvoiceMcpScopePolicy.Issue, "The signed-in biller needs permission to issue invoices."),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static (string? Role, string? Message) Requirement(string? tool)
        => tool != null && Rules.TryGetValue(tool, out var rule) ? rule : default;

    internal static bool IsNonCanonicalKnownTool(string tool)
        => !Rules.ContainsKey(tool) && Rules.Keys.Any(name => name.Equals(tool, StringComparison.OrdinalIgnoreCase));

    internal static string? MissingPermission(string? tool, ClaimsPrincipal? principal)
    {
        (string? role, string? message) = Requirement(tool);
        return role != null && principal?.IsInRole(role) != true ? message : null;
    }
}
