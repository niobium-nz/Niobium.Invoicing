using System.Text.Json;

namespace Niobium.Invoicing.Deployment.Tests;

// Transitional independent verifier only. The reviewed publisher selects one
// exact wire schema; discovery never determines which schema the test expects.
internal sealed record McpBilleeWire(bool Renamed)
{
    internal static McpBilleeWire Selected => FromPermissions(
        Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_WORKFLOW_PERMISSIONS") ?? String.Empty);

    internal static McpBilleeWire FromPermissions(string configured)
    {
        string[] permissions = configured.Length == 0 ? [] : configured.Split(',');
        bool old = permissions.Contains("customers");
        bool renamed = permissions.Contains("billees");
        if (old && renamed)
            throw new InvalidOperationException("Conflicting MCP directory wire schemas.");

        McpBilleeWire contract = new(renamed);
        string[] expected = new[] { "directory", contract.Permission, "issue" }.Where(permissions.Contains).ToArray();
        if (!permissions.SequenceEqual(expected))
            throw new InvalidOperationException("Noncanonical MCP workflow policy.");
        return contract;
    }

    internal string Permission => Renamed ? "billees" : "customers";
    internal string Id => Renamed ? "billeeId" : "customerId";
    internal string Name => Renamed ? "billeeName" : "customerName";
    internal string List => Renamed ? "list_billees" : "list_customers";
    internal string Get => Renamed ? "get_billee" : "get_customer";
    internal string Create => Renamed ? "create_billee" : "create_customer";
    internal string Update => Renamed ? "update_billee" : "update_customer";
    internal string Disable => Renamed ? "disable_billee" : "disable_customer";
    internal string DisablementTable => Renamed ? "BilleeDisablement" : "CustomerDisablement";
    internal string DisablementVersion => Renamed ? "BilleeVersion" : "CustomerVersion";
    internal bool IsMutation(string name) => name == Create || name == Update || name == Disable;

    internal Dictionary<string, object?> Arguments(Guid id, params (string Key, object? Value)[] fields)
    {
        Dictionary<string, object?> arguments = new(StringComparer.Ordinal) { [Id] = id };
        foreach ((string key, object? value) in fields)
            arguments.Add(key, value);
        return arguments;
    }

    internal JsonElement Field(JsonElement value, string field)
    {
        string other = field switch
        {
            "billeeId" => "customerId",
            "customerId" => "billeeId",
            "billeeName" => "customerName",
            "customerName" => "billeeName",
            "billees" => "customers",
            "customers" => "billees",
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        if (value.TryGetProperty(other, out _))
            throw new InvalidOperationException("MCP returned an unexpected alternate directory field: " + other);
        return value.GetProperty(field);
    }
}
