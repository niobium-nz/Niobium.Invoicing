using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Azure.Data.Tables;
using Niobium.Invoicing.Authentication;
using Ops = Niobium.Invoicing.Operations.Program;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class ReleaseOAuthOperationsTests
{
    private static byte[] SyntheticPolicy(string stage)
    {
        string origin = stage == "prod" ? "https://api.invoicing.niobium.co.nz" : "https://test.api.invoicing.niobium.co.nz";
        return JsonSerializer.SerializeToUtf8Bytes(new {
            stage, expectedCommit = new string('a', 40), tenantId = Guid.NewGuid(), issuer = origin,
            resource = origin + "/mcp", signingKey = Convert.ToBase64String(new byte[32]),
            accessTokenLifetimeSeconds = 300, maximumStartsPerMinute = 16, applications = new[] { Guid.NewGuid() },
            clients = new[] { new { clientId = "fictional", type = "Confidential",
                redirectUris = new[] { "https://example.invalid/callback" },
                allowedScopes = "invoicing.mcp.read", clientSecretSha256 = new string('b', 64) } },
        });
    }

    [TestMethod]
    [DataRow("test")]
    [DataRow("prod")]
    public void Operator_policy_requires_exact_tier_resource_release_and_unique_groups(string stage)
    {
        byte[] input = SyntheticPolicy(stage);
        Ops.Policy valid = Ops.ParsePolicy(input);
        valid.Validate();
        foreach (Action<JsonObject> bad in new Action<JsonObject>[] {
            x => x["stage"] = "other",
            x => x["issuer"] = "https://wrong.example.invalid",
            x => x["resource"] = "https://wrong.example.invalid/mcp",
            x => x["expectedCommit"] = "not-a-commit",
            x => x["tenantId"] = Guid.Empty.ToString(),
            x => x["applications"] = new JsonArray(Guid.Empty.ToString()),
            x => x["accessTokenLifetimeSeconds"] = 0,
        })
        {
            JsonObject changed = JsonNode.Parse(input)!.AsObject();
            bad(changed);
            Assert.ThrowsExactly<InvalidDataException>(() => Ops.ParsePolicy(JsonSerializer.SerializeToUtf8Bytes(changed)).Validate());
        }
        Assert.ThrowsExactly<JsonException>(() => Ops.ParsePolicy(JsonSerializer.SerializeToUtf8Bytes(new { unexpected = "fictional" })));
        Assert.ThrowsExactly<InvalidDataException>(() => Ops.ParsePolicy("{\"stage\":\"test\",\"stage\":\"prod\"}"u8.ToArray()));
    }

    [TestMethod]
    public async Task Operator_factory_refuses_unrelated_table_or_write_while_inspecting()
    {
        TableServiceClient service = new("UseDevelopmentStorage=true");
        Ops.ScopedFactory inspect = new(service,false);
        Ops.ScopedFactory revoke = new(service,true);
        Assert.AreSame(service, await inspect.CreateClientAsync([DatabasePermissions.Query],nameof(OAuthTransaction),"AB"));
        Assert.AreSame(service, await revoke.CreateClientAsync([DatabasePermissions.Update],nameof(OAuthTransaction)));
        Assert.ThrowsExactly<InvalidOperationException>(() => inspect.CreateClientAsync([DatabasePermissions.Update],nameof(OAuthTransaction)));
        Assert.ThrowsExactly<InvalidOperationException>(() => revoke.CreateClientAsync([DatabasePermissions.Delete],nameof(OAuthTransaction)));
        Assert.ThrowsExactly<InvalidOperationException>(() => revoke.CreateClientAsync([DatabasePermissions.Add],nameof(OAuthTransaction),"AB"));
        Assert.ThrowsExactly<InvalidOperationException>(() => revoke.CreateClientAsync([DatabasePermissions.Query],"Login","AB"));
        Assert.ThrowsExactly<InvalidOperationException>(() => revoke.CreateClientAsync([DatabasePermissions.Query],nameof(OAuthTransaction)));
        Assert.ThrowsExactly<InvalidOperationException>(() => revoke.CreateClientAsync([DatabasePermissions.Query],nameof(OAuthTransaction),"admission"));
    }
}
