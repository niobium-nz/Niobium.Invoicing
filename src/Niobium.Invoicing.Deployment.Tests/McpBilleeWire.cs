using System.Text.Json;

namespace Niobium.Invoicing.Deployment.Tests;

// Transitional independent verifier only. The reviewed publisher selects one
// exact wire schema; discovery never determines which schema the test expects.
internal sealed record McpBilleeWire(bool Renamed)
{
    internal int Version => Renamed ? 2 : 1;

    internal static McpBilleeWire Selected => FromPolicy(
        Environment.GetEnvironmentVariable("TEST_MCP_WIRE_VERSION") ?? "1",
        Environment.GetEnvironmentVariable("TEST_MCP_OAUTH_WORKFLOW_PERMISSIONS") ?? String.Empty);

    internal static McpBilleeWire FromPolicy(string version, string configured)
    {
        McpBilleeWire contract = version switch
        {
            "1" => new(false),
            "2" => new(true),
            _ => throw new InvalidOperationException("Invalid reviewed MCP wire version."),
        };
        string[] permissions = configured.Length == 0 ? [] : configured.Split(',');
        string[] expected = new[] { "directory", contract.Permission, "issue" }.Where(permissions.Contains).ToArray();
        if (!permissions.SequenceEqual(expected))
            throw new InvalidOperationException("Noncanonical MCP workflow policy or inconsistent wire version.");
        return contract;
    }

    internal void AssertDeployed(JsonElement health)
    {
        if (health.TryGetProperty("billeeWireVersion", out JsonElement actual))
        {
            if (actual.ValueKind != JsonValueKind.Number || !actual.TryGetInt32(out int value) || value != Version)
                throw new InvalidOperationException("Deployed MCP wire version differs from reviewed candidate.");
        }
        else if (Renamed)
            throw new InvalidOperationException("Renamed MCP runtime did not report its wire version.");
        if (Renamed && (!health.TryGetProperty("privatePersistenceVersion", out JsonElement persisted)
            || persisted.ValueKind != JsonValueKind.Number || !persisted.TryGetInt32(out int privateVersion)
            || privateVersion != 1))
            throw new InvalidOperationException("Renamed MCP runtime did not declare the stable private persistence ABI.");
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
