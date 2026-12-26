using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Normal_application_billee_commands_share_exact_directory_lifecycle_and_owner_binding()
    {
        IssueInvoiceRequest one = await NewRequest(), two = await NewRequest();
        await ReserveHome(one.BillerID, one.Tenant);
        await ReserveHome(two.BillerID, two.Tenant);
        var provider = host!.Services;
        BilleeDirectoryFlow directory = provider.GetRequiredService<BilleeDirectoryFlow>();
        Guid otherGroup = Guid.NewGuid();
        var handler = OwnedBilleeHandler(provider, one.Tenant, two.Tenant, otherGroup);
        Guid id = Guid.NewGuid();
        var details = new BilleeDetails("Fictional first", "NZD", "en-NZ", "Pacific/Auckland",
            Email: "first@example.invalid", AddressLine1: "Fictional address");
        string Create(BilleeDetails value) => JsonSerializer.Serialize(new BilleeCreateRequest(id, value), JsonSerializerOptions.Web);
        string Update(string version, BilleeDetails value) => JsonSerializer.Serialize(new BilleeUpdateRequest(id, version, value), JsonSerializerOptions.Web);
        string Disable(string version) => JsonSerializer.Serialize(new BilleeDisableRequest(id, version), JsonSerializerOptions.Web);
        HttpRequest first = await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Create(details));
        BilleeMutationReceipt firstReceipt = (BilleeMutationReceipt)((JsonResult)await handler.CreateOwnedBillee(first, default)).Value!;
        Assert.AreEqual(id, firstReceipt.BilleeId);
        Assert.AreEqual("no-store", first.HttpContext.Response.Headers.CacheControl.ToString());
        Assert.AreEqual(firstReceipt, (BilleeMutationReceipt)((JsonResult)await handler.CreateOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Create(details)), default)).Value!);
        Assert.IsInstanceOfType<ConflictResult>(await handler.CreateOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Create(details with { Name = "Different fictional" })), default));

        var secondDetails = details with { Name = "Fictional second", Email = "second@example.invalid" };
        BilleeMutationReceipt secondReceipt = (BilleeMutationReceipt)((JsonResult)await handler.CreateOwnedBillee(
            await OwnedQueryRequestAsync(two.BillerID, two.Tenant, Create(secondDetails)), default)).Value!;
        Assert.AreEqual(id, secondReceipt.BilleeId);

        Assert.IsInstanceOfType<NotFoundResult>(await handler.UpdateOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, otherGroup, Update(firstReceipt.Version, details)), default));
        Assert.IsInstanceOfType<NotFoundResult>(await handler.DisableOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, otherGroup, Disable(firstReceipt.Version)), default));
        Assert.AreEqual(firstReceipt.Version, (await directory.GetAsync(one.BillerID, one.Tenant, id, default)).Version);

        BilleeDetails changed = details with { Name = "Fictional updated", Email = null };
        BilleeMutationReceipt updated = (BilleeMutationReceipt)((JsonResult)await handler.UpdateOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Update(firstReceipt.Version, changed)), default)).Value!;
        Assert.AreNotEqual(firstReceipt.Version, updated.Version);
        Assert.AreEqual(changed, (await directory.GetAsync(one.BillerID, one.Tenant, id, default)).Details);
        Assert.IsInstanceOfType<ConflictResult>(await handler.UpdateOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Update(firstReceipt.Version, details)), default));
        Assert.IsInstanceOfType<ConflictResult>(await handler.DisableOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Disable(firstReceipt.Version)), default));

        BilleeMutationReceipt disabled = (BilleeMutationReceipt)((JsonResult)await handler.DisableOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Disable(updated.Version)), default)).Value!;
        Assert.IsNotNull(disabled.DisabledAt);
        Assert.AreEqual(disabled, (BilleeMutationReceipt)((JsonResult)await handler.DisableOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Disable(updated.Version)), default)).Value!);
        Assert.IsInstanceOfType<ConflictResult>(await handler.UpdateOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, Update(disabled.Version, changed)), default));
        BilleeRecord other = await directory.GetAsync(two.BillerID, two.Tenant, id, default);
        Assert.AreEqual(secondDetails, other.Details);
        Assert.AreEqual(secondReceipt.Version, other.Version);
        Assert.IsNull(other.DisabledAt);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Normal_application_billee_commands_reject_unverified_principal_and_noncanonical_body_before_mutation()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await ReserveHome(fixture.BillerID, fixture.Tenant);
        var provider = host!.Services;
        var handler = OwnedBilleeHandler(provider, fixture.Tenant);
        Guid id = Guid.NewGuid();
        var details = new BilleeDetails("Fictional", "NZD", "en-NZ", "Pacific/Auckland");
        string body = JsonSerializer.Serialize(new BilleeCreateRequest(id, details), JsonSerializerOptions.Web);
        async Task<HttpRequest> Request(string json = "") => await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant,
            json.Length == 0 ? body : json);
        HttpRequest anonymous = await Request();
        anonymous.Headers.Remove("Authorization");
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.CreateOwnedBillee(anonymous, default));
        HttpRequest mcp = await Request();
        mcp.Headers.Remove("Authorization");
        mcp.HttpContext.User = new(new ClaimsIdentity([new(ClaimTypes.Sid, fixture.BillerID.ToString("D")),
            new(ClaimTypes.GroupSid, fixture.Tenant.ToString("D"))], InvoiceMcpOAuthTokenService.AuthenticationScheme));
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.CreateOwnedBillee(mcp, default));
        HttpRequest wrongResource = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, body, "https://unrelated.synthetic.invalid");
        Assert.AreEqual(StatusCodes.Status403Forbidden, ((StatusCodeResult)await handler.CreateOwnedBillee(wrongResource, default)).StatusCode);
        foreach (string invalid in new[] { "null", "{}", body.Insert(1, "\"actor\":\"fictional\","), body.Insert(1, "\"billerId\":\"fictional\","), body.Insert(1, "\"tenant\":\"fictional\","),
            body.Insert(1, "\"billeeId\":\""+id.ToString("D")+"\","), body.Replace("\"name\":\"Fictional\"", "\"name\":\"Fictional\",\"name\":\"Duplicate\""),
            "{\"billeeId\":\""+id.ToString("D")+"\",\"details\":null}", "{\"billeeId\":\""+id.ToString("D")+"\",\"details\":{\"name\":\""+new string('x', 8200)+"\"}}" })
        {
            HttpRequest request = await Request(invalid);
            Assert.IsInstanceOfType<BadRequestResult>(await handler.CreateOwnedBillee(request, default), "Invalid body must be refused.");
            Assert.AreEqual("no-store", request.HttpContext.Response.Headers.CacheControl.ToString());
        }
        HttpRequest query = await Request();
        query.QueryString = new QueryString("?actor=fictional");
        Assert.IsInstanceOfType<BadRequestResult>(await handler.CreateOwnedBillee(query, default));
        Assert.IsNull(await provider.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(fixture.BillerID), Billee.BuildRowKey(id)));
        Assert.IsEmpty(messages);
    }

    private static OwnedBilleeCommands OwnedBilleeHandler(IServiceProvider provider, params Guid[] groups)
        => new(provider.GetRequiredService<BilleeDirectoryFlow>(), HttpBoundaryTests.Parser(),
            Microsoft.Extensions.Options.Options.Create(new InvoiceIdentityOptions
            {
                Applications = groups.Distinct().ToArray(),
                ExchangeResource = OwnedQueryExchangeResource,
            }));
}
