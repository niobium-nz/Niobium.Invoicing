using Niobium.Invoicing.Authentication;
using ModelContextProtocol.Server;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Frozen;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace Niobium.Invoicing.Server;

internal enum InvoiceMcpCapability
{
    Read,
    Draft,
    Directory,
    Billees,
    Issue,
}

// Each registered method records its own required actor/ownership policy;
// domain flows still validate the actual biller, group, attribution and review.
internal enum InvoiceMcpActorBoundary
{
    BillerRead,
    AttributedBillerWrite,
    ReviewedIssueWrite,
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
internal sealed class InvoiceMcpCapabilityAttribute(InvoiceMcpCapability capability,
    InvoiceMcpActorBoundary actorBoundary) : Attribute
{
    internal InvoiceMcpCapability Capability { get; } = capability;
    internal InvoiceMcpActorBoundary ActorBoundary { get; } = actorBoundary;
}

internal sealed record InvoiceMcpToolRule(string Role, string Message,
    InvoiceMcpActorBoundary ActorBoundary, MethodInfo Method);

/// <summary>One explicitly classified method registration governs discovery, invocation and OAuth HTTP admission.</summary>
internal static class InvoiceMcpToolPermissions
{
    private const string Browse = "The signed-in biller needs permission to browse billee and invoice details.";
    private const string Manage = "The signed-in biller needs permission to manage billees.";
    private const string Unknown = "Unknown Invoicing tool.";
    private static readonly FrozenDictionary<string, InvoiceMcpToolRule> Rules = BuildRules(typeof(InvoiceMcpTools));

    internal static FrozenDictionary<string, InvoiceMcpToolRule> BuildRules(Type toolType)
    {
        Dictionary<string, InvoiceMcpToolRule> rules = new(StringComparer.Ordinal);
        HashSet<string> canonicalNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (MethodInfo method in toolType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            McpServerToolAttribute? tool = method.GetCustomAttribute<McpServerToolAttribute>();
            InvoiceMcpCapabilityAttribute? capability = method.GetCustomAttribute<InvoiceMcpCapabilityAttribute>();
            if (tool == null && capability == null)
                continue;
            if (tool == null || capability == null || !method.IsPublic || String.IsNullOrWhiteSpace(tool.Name)
                || !Regex.IsMatch(tool.Name, @"\A[a-z][a-z0-9]*(?:_[a-z0-9]+)*\z", RegexOptions.CultureInvariant)
                || !canonicalNames.Add(tool.Name))
                throw new InvalidOperationException("Every registered Invoicing tool needs one unique canonical name and explicit capability.");
            var (role, message, boundary) = capability.Capability switch
            {
                InvoiceMcpCapability.Read => (InvoiceMcpScopePolicy.Read, "The signed-in biller needs permission to read invoices.", InvoiceMcpActorBoundary.BillerRead),
                InvoiceMcpCapability.Draft => (InvoiceMcpScopePolicy.Draft, "The signed-in biller needs permission to create drafts.", InvoiceMcpActorBoundary.AttributedBillerWrite),
                InvoiceMcpCapability.Directory => (InvoiceMcpScopePolicy.Directory, Browse, InvoiceMcpActorBoundary.BillerRead),
                InvoiceMcpCapability.Billees => (InvoiceMcpScopePolicy.Billees, Manage, InvoiceMcpActorBoundary.AttributedBillerWrite),
                InvoiceMcpCapability.Issue => (InvoiceMcpScopePolicy.Issue, "The signed-in biller needs permission to issue invoices.", InvoiceMcpActorBoundary.ReviewedIssueWrite),
                _ => throw new InvalidOperationException("Unknown Invoicing tool capability."),
            };
            if (capability.ActorBoundary != boundary)
                throw new InvalidOperationException("Invoicing tool capability and actor boundary disagree.");
            rules.Add(tool.Name, new(role, message, boundary, method));
        }
        if (rules.Count == 0)
            throw new InvalidOperationException("No classified Invoicing tools were registered.");
        return rules.ToFrozenDictionary(StringComparer.Ordinal);
    }

    internal static IReadOnlyCollection<string> ClassifiedNames => Rules.Keys;

    // Force registration validation before the SDK server is configured.
    internal static void ValidateRegistration() => _ = Rules.Count;

    // Compare the actual SDK list before applying a principal's scope filter.
    // Never make an unclassified or duplicate registration discoverable.
    internal static bool MatchesInventory(IEnumerable<string> names)
    {
        string[] actual = names.ToArray();
        return actual.Length == Rules.Count
            && actual.Distinct(StringComparer.Ordinal).Count() == actual.Length
            && actual.All(Rules.ContainsKey);
    }

    internal static bool MatchesPrimitive(string? name, McpServerTool tool)
    {
        if (name == null || tool.ProtocolTool.Name != name || !Rules.TryGetValue(name, out var rule))
            return false;
        // SDK 2.4.0 attaches the exact MethodInfo to method-based tool metadata.
        // A replaced implementation under a classified name is not equivalent.
        MethodInfo[] methods = tool.Metadata.OfType<MethodInfo>().ToArray();
        return methods.Length == 1 && methods[0].Equals(rule.Method);
    }

    private static bool MatchesTools(IEnumerable<McpServerTool>? tools)
    {
        if (tools == null)
            return false;
        McpServerTool[] actual = tools.ToArray();
        return MatchesInventory(actual.Select(tool => tool.ProtocolTool.Name))
            && actual.All(tool => MatchesPrimitive(tool.ProtocolTool.Name, tool));
    }

    internal static bool MatchesRegistry(McpServer server)
        // The raw DI registrations reveal duplicates even if the effective SDK
        // primitive collection retained just one. Check both, then also check
        // the actual primitive selected for a call.
        => MatchesTools(server.Services?.GetServices<McpServerTool>())
            && MatchesTools(server.ServerOptions.ToolCollection);

    internal static (string? Role, string? Message) Requirement(string? tool)
        => tool != null && Rules.TryGetValue(tool, out var rule) ? (rule.Role, rule.Message) : default;

    internal static bool IsNonCanonicalKnownTool(string tool)
        => !Rules.ContainsKey(tool) && Rules.Keys.Any(name => name.Equals(tool, StringComparison.OrdinalIgnoreCase));

    internal static string? MissingPermission(string? tool, ClaimsPrincipal? principal)
    {
        (string? role, string? message) = Requirement(tool);
        // Unknown/unclassified invocation is a normal tool error, not a scope
        // challenge. Do not dispatch an unexpected registered SDK method.
        return role == null ? Unknown : principal?.IsInRole(role) != true ? message : null;
    }
}
