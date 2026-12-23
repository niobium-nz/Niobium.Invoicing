namespace Niobium.Invoicing.Authentication;

[Flags]
internal enum InvoiceMcpScopes
{
    None = 0,
    Read = 1,
    Draft = 2,
    Customers = 4,
    Issue = 8,
    Directory = 16,
}

/// <summary>Defines the eligible grants projected into Invoicing MCP roles.</summary>
public static class InvoiceMcpScopePolicy
{
    /// <summary>Basic MCP access, required for every grant.</summary>
    public const string Read = "invoicing.mcp.read";

    /// <summary>Save new drafts, without issuing an invoice.</summary>
    public const string Draft = "invoicing.mcp.draft";

    /// <summary>Browse customer and invoice details and preview issuance.</summary>
    public const string Directory = "invoicing.mcp.directory";

    /// <summary>Create, update and soft-disable customers.</summary>
    public const string Customers = "invoicing.mcp.customers";

    /// <summary>Issue an invoice, without notifying the customer.</summary>
    public const string Issue = "invoicing.mcp.issue";

    private static readonly (InvoiceMcpScopes Flag, string Name)[] Known =
    [
        (InvoiceMcpScopes.Read, Read),
        (InvoiceMcpScopes.Draft, Draft),
        (InvoiceMcpScopes.Directory, Directory),
        (InvoiceMcpScopes.Customers, Customers),
        (InvoiceMcpScopes.Issue, Issue),
    ];

    internal static IEnumerable<string> Names(InvoiceMcpScopes scopes)
        => Known.Where(scope => (scopes & scope.Flag) != 0).Select(scope => scope.Name);

    internal static InvoiceMcpScopes Parse(string? scope)
    {
        if (scope is not { Length: > 0 and <= 1024 })
            return InvoiceMcpScopes.None;

        InvoiceMcpScopes result = InvoiceMcpScopes.None;
        foreach (string value in scope.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            InvoiceMcpScopes permission = Array.Find(Known, known => known.Name == value).Flag;
            if (permission == InvoiceMcpScopes.None)
                return InvoiceMcpScopes.None;
            result |= permission;
        }
        return result;
    }

    internal static bool Allows(InvoiceMcpScopes allowed, InvoiceMcpScopes requested)
        => (requested & InvoiceMcpScopes.Read) != 0 && (requested & allowed) == requested;
}
