using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Operations;
using Ops = Niobium.Invoicing.Operations.Program;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceIncidentCommandTests
{
    [TestMethod]
    [DataRow("test")]
    [DataRow("prod")]
    public void Exact_policy_rejects_wrong_environment_missing_target_and_unexpected_endpoint(string stage)
    {
        Guid biller = Guid.NewGuid();
        Guid tenant = Guid.NewGuid();
        byte[] input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            stage,
            expectedCommit = new string('a', 40),
            tenantId = tenant,
            biller,
            managementGroup = Guid.NewGuid(),
            invoiceId = 123L
        });
        InvoiceIncidentCommand.IncidentPolicy policy = Ops.ParseInput<InvoiceIncidentCommand.IncidentPolicy>(input);
        policy.Validate();
        Assert.AreEqual("niobiuminvoicingstd" + stage + ".table.core.windows.net", policy.TableEndpoint.Host);
        foreach (Action<JsonObject> mutate in new Action<JsonObject>[] {
            x => x["stage"] = "other",
            x => x["expectedCommit"] = "main",
            x => x["biller"] = Guid.Empty.ToString(),
            x => x["tenantId"] = Guid.Empty.ToString(),
            x => x["managementGroup"] = Guid.Empty.ToString(),
            x => x["invoiceId"] = 0,
            x => { x.Remove("invoiceId"); },
            x => x["operationId"] = Guid.Empty.ToString()
        })
        {
            JsonObject changed = JsonNode.Parse(input)!.AsObject();
            mutate(changed);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                Ops.ParseInput<InvoiceIncidentCommand.IncidentPolicy>(JsonSerializer.SerializeToUtf8Bytes(changed)).Validate());
        }
        JsonObject unwanted = JsonNode.Parse(input)!.AsObject();
        unwanted["tableEndpoint"] = "https://unrelated.example.invalid";
        Assert.ThrowsExactly<JsonException>(() => Ops.ParseInput<InvoiceIncidentCommand.IncidentPolicy>(JsonSerializer.SerializeToUtf8Bytes(unwanted)));
        Assert.ThrowsExactly<InvalidDataException>(() => Ops.ParseInput<InvoiceIncidentCommand.IncidentPolicy>("{\"stage\":\"test\",\"stage\":\"prod\"}"u8.ToArray()));
    }

    [TestMethod]
    public async Task Private_reader_factory_only_permits_selected_owner_partitions_and_no_writes()
    {
        TableServiceClient service = new("UseDevelopmentStorage=true");
        Guid biller = Guid.NewGuid(), other = Guid.NewGuid(), group = Guid.NewGuid();
        long invoice = Invoice.ParseID(DateTimeOffset.UtcNow);
        string partition = Invoice.BuildPartitionKey(biller);
        string lines = BillerInvoiceItem.BuildPartitionKey(biller, invoice);
        InvoiceIncidentCommand.ReadOnlyFactory factory = new(service, new(biller, group, invoice, null));
        using ServiceProvider repositories = InvoiceIncidentCommand.BuildReadOnlyRepositories(factory);
        Assert.IsNotNull(repositories.GetRequiredService<IRepository<Invoice>>());
        Assert.IsNotNull(repositories.GetRequiredService<IRepository<InvoiceItem>>());
        Assert.IsNotNull(repositories.GetRequiredService<IRepository<BillerInvoiceItem>>());
        Assert.IsNotNull(repositories.GetRequiredService<IRepository<InvoiceIssueOperation>>());
        Assert.IsNotNull(repositories.GetRequiredService<IRepository<InvoiceNotificationDelivery>>());
        foreach (string table in new[] { nameof(Invoice), nameof(InvoiceIssueOperation), nameof(InvoiceNotificationDelivery) })
        {
            Assert.AreSame(service, await factory.CreateClientAsync([DatabasePermissions.Query], table, partition));
            Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([DatabasePermissions.Query], table, Invoice.BuildPartitionKey(other)));
            Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([DatabasePermissions.Query], table));
            foreach (DatabasePermissions write in new[] { DatabasePermissions.Add, DatabasePermissions.Update, DatabasePermissions.Delete })
                Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([write], table, partition));
        }
        Assert.AreSame(service, await factory.CreateClientAsync([DatabasePermissions.Query], nameof(BillerInvoiceItem), lines));
        Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([DatabasePermissions.Query], nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(biller, invoice - 1)));
        Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([DatabasePermissions.Query], nameof(InvoiceItem), Invoice.BuildPartitionKey(biller)));
        Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([DatabasePermissions.Query], "OAuthTransaction", partition));
        Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClientAsync([DatabasePermissions.Query, DatabasePermissions.Update], nameof(BillerInvoiceItem), lines));
        InvoiceIncidentCommand.ReadOnlyFactory byOperation = new(service, new(biller, group, null, Guid.NewGuid()));
        Assert.AreSame(service, await byOperation.CreateClientAsync([DatabasePermissions.Query], nameof(BillerInvoiceItem), lines));
        Assert.ThrowsExactly<InvalidOperationException>(() => byOperation.CreateClientAsync([DatabasePermissions.Query], nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(other, invoice)));
        Assert.ThrowsExactly<InvalidOperationException>(() => byOperation.CreateClientAsync([DatabasePermissions.Query], nameof(BillerInvoiceItem), partition + "_arbitrary"));
    }
}

