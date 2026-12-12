namespace Niobium.Invoicing.Authentication;

[Flags]
internal enum InvoiceMcpScopes
{
    None = 0,
    Read = 1,
    Draft = 2,
}

internal static class InvoiceMcpScopePolicy
{
    internal const string Read = "invoicing.mcp.read";
    internal const string Draft = "invoicing.mcp.draft";

    internal static InvoiceMcpScopes Parse(string? scope)
    {
        if (scope is not { Length: > 0 and <= 1024 })
            return InvoiceMcpScopes.None;

        InvoiceMcpScopes result = InvoiceMcpScopes.None;
        foreach (string value in scope.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            InvoiceMcpScopes permission = value switch
            {
                Read => InvoiceMcpScopes.Read,
                Draft => InvoiceMcpScopes.Draft,
                _ => InvoiceMcpScopes.None,
            };
            if (permission == InvoiceMcpScopes.None)
                return InvoiceMcpScopes.None;
            result |= permission;
        }
        return result;
    }

    internal static bool Allows(InvoiceMcpScopes allowed, InvoiceMcpScopes requested)
        => (requested & InvoiceMcpScopes.Read) != 0 && (requested & allowed) == requested;
}
