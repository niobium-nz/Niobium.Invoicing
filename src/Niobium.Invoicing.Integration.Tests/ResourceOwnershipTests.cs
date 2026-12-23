using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Customers;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Platform;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    [DataRow(nameof(InvoiceRevision))]
    [DataRow(nameof(InvoiceRevisionPart))]
    [DataRow(nameof(CustomerDisablement))]
    public async Task Private_evidence_models_do_not_gain_a_direct_client_table_grant(string table)
    {
        Guid biller = Guid.NewGuid();
        ClaimsPrincipal principal = ResourcePrincipal(biller);
        foreach (IResourceControl control in host!.Services.GetServices<IResourceControl>())
        {
            bool applicable = control.Grantable(ResourceType.AzureStorageTable, table);
            if (!applicable)
                continue;
            StorageControl? grant = await control.GrantAsync(principal, ResourceType.AzureStorageTable,
                table, biller.ToString(), null);
            Assert.IsNull(grant, "Private evidence registration must not grant a client direct access.");
        }
    }

    [TestMethod]
    public async Task Registered_item_control_grants_only_query_for_the_owned_invoice_partition()
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<UpsertFlow>().RunAsync(request, null, CancellationToken.None);
        string partition = InvoiceItem.BuildPartitionKey(request.InvoiceID);
        ClaimsPrincipal principal = ResourcePrincipal(request.BillerID);
        IResourceControl[] controls = ItemControls();
        Assert.IsNotEmpty(controls, "The real Server registration must include an item resource control.");

        List<StorageControl> grants = [];
        foreach (IResourceControl control in controls)
        {
            StorageControl? grant = await control.GrantAsync(principal, ResourceType.AzureStorageTable,
                nameof(InvoiceItem), partition, null);
            if (grant != null)
                grants.Add(grant);
        }

        Assert.HasCount(1, grants);
        Assert.AreEqual(nameof(InvoiceItem), grants[0].Resource);
        Assert.AreEqual((int)DatabasePermissions.Query, grants[0].Permission);
        Assert.AreEqual(partition, grants[0].StartPartitionKey);
        Assert.AreEqual(partition, grants[0].EndPartitionKey);
    }

    [TestMethod]
    [DataRow("other-biller")]
    [DataRow("no-partition")]
    [DataRow("missing-invoice")]
    public async Task Registered_item_controls_reject_unowned_or_unbounded_requests(string mode)
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<UpsertFlow>().RunAsync(request, null, CancellationToken.None);
        ClaimsPrincipal principal = ResourcePrincipal(mode == "other-biller" ? Guid.NewGuid() : request.BillerID);
        string? partition = mode == "no-partition" ? null : mode == "missing-invoice"
            ? "missing-" + Guid.NewGuid().ToString("N") : InvoiceItem.BuildPartitionKey(request.InvoiceID);
        IResourceControl[] controls = ItemControls();
        Assert.IsNotEmpty(controls);
        foreach (IResourceControl control in controls)
        {
            StorageControl? grant = await control.GrantAsync(principal, ResourceType.AzureStorageTable,
                nameof(InvoiceItem), partition, null);
            Assert.IsNull(grant, "No registered control may grant item access to this synthetic principal.");
        }
    }

    [TestMethod]
    public async Task First_resource_control_fences_scoped_grants_and_derives_the_exact_owner_partition()
    {
        IssueInvoiceRequest scoped = await NewRequest();
        await CreateScopedInvoice(scoped);
        IssueInvoiceRequest legacy = await NewRequest();
        await host!.Services.GetRequiredService<UpsertFlow>().RunAsync(legacy, null, default);
        IResourceControl control = host.Services.GetServices<IResourceControl>().First();
        const ResourceType table = ResourceType.AzureStorageTable;
        Assert.IsTrue(control.Grantable(table, nameof(BillerInvoiceItem)));
        Assert.IsTrue(control.Grantable(table, nameof(InvoiceItem)));
        string id = Invoice.BuildRowKey(scoped.InvoiceID);
        string partition = BillerInvoiceItem.BuildPartitionKey(scoped.BillerID, scoped.InvoiceID);
        ClaimsPrincipal owner = ScopedPrincipal(scoped.BillerID, scoped.Tenant);
        StorageControl? grant = await control.GrantAsync(owner, table, nameof(BillerInvoiceItem), id, null);
        Assert.IsNotNull(grant);
        Assert.AreEqual(nameof(BillerInvoiceItem), grant.Resource);
        Assert.AreEqual((int)DatabasePermissions.Query, grant.Permission);
        Assert.AreEqual(partition, grant.StartPartitionKey);
        Assert.AreEqual(partition, grant.EndPartitionKey);

        await RequireDenied(owner, nameof(InvoiceItem), id);
        await RequireDenied(owner, nameof(BillerInvoiceItem), partition);
        await RequireDenied(ResourcePrincipal(scoped.BillerID), nameof(BillerInvoiceItem), id);
        await RequireDenied(ScopedPrincipal(scoped.BillerID, Guid.NewGuid()), nameof(BillerInvoiceItem), id);
        await RequireDenied(ScopedPrincipal(Guid.NewGuid(), scoped.Tenant), nameof(BillerInvoiceItem), id);
        await RequireDenied(ScopedPrincipal(legacy.BillerID, legacy.Tenant), nameof(BillerInvoiceItem),
            Invoice.BuildRowKey(legacy.InvoiceID));

        async Task RequireDenied(ClaimsPrincipal principal, string resource, string invoiceKey)
        {
            ApplicationException denied = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
                control.GrantAsync(principal, table, resource, invoiceKey, null));
            Assert.AreEqual(InternalError.Forbidden, denied.ErrorCode);
        }
    }

    private static ClaimsPrincipal ScopedPrincipal(Guid user, Guid group) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Sid, user.ToString()), new Claim(ClaimTypes.GroupSid, group.ToString())],
        "SyntheticIntegration"));

    private static ClaimsPrincipal ResourcePrincipal(Guid user) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Sid, user.ToString())], "SyntheticIntegration"));

    private static IResourceControl[] ItemControls() => host!.Services.GetServices<IResourceControl>()
        .Where(control => control.Grantable(ResourceType.AzureStorageTable, nameof(InvoiceItem))).ToArray();
}
