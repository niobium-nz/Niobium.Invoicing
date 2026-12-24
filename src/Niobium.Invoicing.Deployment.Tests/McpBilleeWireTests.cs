using System.Text.Json;

namespace Niobium.Invoicing.Deployment.Tests;

[TestClass]
public sealed class McpBilleeWireTests
{
    [TestMethod]
    [DataRow("1", "directory,customers,issue", "customers", "customerId", "customerName", "list_customers", "CustomerDisablement", "CustomerVersion")]
    [DataRow("2", "directory,billees,issue", "billees", "billeeId", "billeeName", "list_billees", "BilleeDisablement", "BilleeVersion")]
    public void Exact_reviewed_workflow_selects_one_schema(string versionId, string policy, string permission, string id, string name, string list, string marker, string version)
    {
        McpBilleeWire schema = McpBilleeWire.FromPolicy(versionId, policy);
        Assert.AreEqual(permission, schema.Permission);
        Assert.AreEqual(id, schema.Id);
        Assert.AreEqual(name, schema.Name);
        Assert.AreEqual(list, schema.List);
        Assert.AreEqual(marker, schema.DisablementTable);
        Assert.AreEqual(version, schema.DisablementVersion);

        Guid owner = Guid.NewGuid();
        JsonElement serialized = JsonSerializer.SerializeToElement(schema.Arguments(owner, ("details", new { name = "Synthetic" })));
        Assert.HasCount(2, serialized.EnumerateObject().ToArray());
        Assert.AreEqual(owner, schema.Field(serialized, schema.Id).GetGuid());
        Assert.AreEqual("Synthetic", serialized.GetProperty("details").GetProperty("name").GetString());

        string alternate = schema.Renamed ? "customerId" : "billeeId";
        JsonElement both = JsonSerializer.SerializeToElement(new Dictionary<string, Guid> { [id] = owner, [alternate] = owner });
        Assert.ThrowsExactly<InvalidOperationException>(() => schema.Field(both, schema.Id));
    }

    [TestMethod]
    [DataRow("customers,billees")]
    [DataRow("billees,customers")]
    [DataRow("directory,customers,customers")]
    [DataRow("issue,billees,directory")]
    [DataRow("billee")]
    public void Ambiguous_or_invalid_workflow_does_not_select_a_schema(string policy)
        => Assert.ThrowsExactly<InvalidOperationException>(() => McpBilleeWire.FromPolicy("1", policy));

    [TestMethod]
    [DataRow("1", "", false)]
    [DataRow("2", "", true)]
    [DataRow("1", "directory", false)]
    [DataRow("2", "directory", true)]
    public void Wire_version_is_independent_of_grants(string version, string grants, bool renamed)
    {
        McpBilleeWire wire = McpBilleeWire.FromPolicy(version, grants);
        Assert.AreEqual(renamed, wire.Renamed);
        wire.AssertDeployed(JsonSerializer.SerializeToElement(new { billeeWireVersion = wire.Version, privatePersistenceVersion = 1 }));
        Assert.ThrowsExactly<InvalidOperationException>(() => wire.AssertDeployed(
            JsonSerializer.SerializeToElement(new { billeeWireVersion = renamed ? 1 : 2 })));
        if (renamed)
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => wire.AssertDeployed(JsonSerializer.SerializeToElement(new {})));
            foreach (JsonElement invalid in new[] {
                JsonSerializer.SerializeToElement(new { billeeWireVersion = 2 }),
                JsonSerializer.SerializeToElement(new { billeeWireVersion = 2, privatePersistenceVersion = 2 }),
                JsonSerializer.SerializeToElement(new { billeeWireVersion = 2, privatePersistenceVersion = "1" }),
                JsonSerializer.SerializeToElement(new { billeeWireVersion = 2, privatePersistenceVersion = true }),
            })
                Assert.ThrowsExactly<InvalidOperationException>(() => wire.AssertDeployed(invalid));
        }
        else
            wire.AssertDeployed(JsonSerializer.SerializeToElement(new {}));
    }

    [TestMethod]
    [DataRow("1", "billees")]
    [DataRow("2", "customers")]
    [DataRow("3", "directory")]
    public void Version_and_policy_must_agree(string version, string grants)
        => Assert.ThrowsExactly<InvalidOperationException>(() => McpBilleeWire.FromPolicy(version, grants));
}
