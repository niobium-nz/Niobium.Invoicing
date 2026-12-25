using Microsoft.AspNetCore.Http;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Database.StorageTable;
using Niobium.Identity;
using Niobium.Invoicing.Operations;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Actual_shared_role_exchange_issues_only_exact_group_operator_entitlement()
    {
        using InvoiceIdentityExchangeTests.Fixture fixture = new(host!.Services.GetRequiredService<IAzureTableClientFactory>(),
            includeIncidentDescriptor: true);
        DefaultHttpContext absent = await fixture.Invoke(fixture.Form());
        Assert.AreEqual(200, absent.Response.StatusCode);
        string grant = InvoiceOperationsEntitlementDescriptor.ClaimType(fixture.Group);
        Assert.IsFalse(fixture.IssuedClaims!.Any(pair => pair.Key == grant));
        Assert.IsFalse(fixture.IssuedRoles!.Contains(InvoiceOperationsEntitlementDescriptor.Role));

        TableClient roles = tableService!.GetTableClient(prefix + "Role");
        TableEntity owned = new(fixture.Group.ToString("D"), fixture.Biller.ToString("D"))
        {
            ["Roles"] = InvoiceOperationsEntitlementDescriptor.Role,
        };
        await roles.AddEntityAsync(owned);
        DefaultHttpContext granted = await fixture.Invoke(fixture.Form());
        Assert.AreEqual(200, granted.Response.StatusCode);
        Assert.IsTrue(fixture.IssuedRoles!.Contains(InvoiceOperationsEntitlementDescriptor.Role));
        Assert.AreEqual("READ", fixture.IssuedClaims!.Single(pair => pair.Key == grant).Value);
        Assert.IsFalse(fixture.IssuedClaims!.Any(pair => pair.Key == InvoiceOperationsEntitlementDescriptor.ClaimType(fixture.OtherApp)));
        Assert.IsFalse(fixture.IssuedRoles!.Contains("UNTRUSTED-ADMIN"));
    }

    [TestMethod]
    public async Task Readonly_server_reader_uses_actual_configured_table_adapter_and_ignores_legacy_lines()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await host!.Services.GetRequiredService<Niobium.Invoicing.Flows.IssueFlow>().RunAsync(fixture, null, default);
        Invoice parent = (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!;
        InvoiceIncidentReader reader = new(host.Services.GetRequiredService<IAzureTableClientFactory>());
        InvoiceIncidentReport report = await reader.InspectAsync(new(fixture.BillerID, fixture.Tenant, fixture.InvoiceID, null), default);
        Assert.AreEqual(IncidentObservation.Stable, report.Observation);
        Assert.AreEqual(IncidentLineEvidence.SharedLegacyPartition, report.Lines);
        Assert.AreEqual(parent.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.ETag);
        Assert.IsEmpty(messages);
    }
}

