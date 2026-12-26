using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Application_queries_share_owned_directory_and_invoice_browse_without_storage_writes()
    {
        IssueInvoiceRequest one = await NewRequest();
        IssueInvoiceRequest two = await NewRequest();
        await ReserveHome(one.BillerID, one.Tenant);
        await ReserveHome(two.BillerID, two.Tenant);
        var provider = host!.Services;
        var directory = provider.GetRequiredService<BilleeDirectoryFlow>();
        var browse = provider.GetRequiredService<InvoiceBrowseFlow>();
        var handler = new OwnedInvoicingQueries(directory, browse);
        var issue = provider.GetRequiredService<IssueFlow>();

        Guid same = Guid.NewGuid();
        var details = new BilleeDetails("Owner one profile", "NZD", "en-NZ", "Pacific/Auckland");
        await directory.CreateAsync(one.BillerID, one.Tenant, one.BillerID, same, details, default);
        await directory.CreateAsync(two.BillerID, two.Tenant, two.BillerID, same,
            details with { Name = "Owner two profile" }, default);
        one.BilleeID = same;
        two.BilleeID = same;
        two.InvoiceID = one.InvoiceID;
        two.InvoiceItems[0].Invoice = Invoice.ParseID(one.InvoiceID);
        one.InvoiceItems[0].Subject = "Owner one logical line";
        two.InvoiceItems[0].Subject = "Owner two logical line";

        // Two billers can share numeric IDs. The ordinary query uses committed
        // owner snapshots, not a shared invoice-only storage lookup.
        await RunWithScopedPilot("prod", () => issue.RunAsync(one, null, default));
        await RunWithScopedPilot("test", () => issue.RunAsync(two, null, default));
        IRepository<Invoice> invoiceRepository = provider.GetRequiredService<IRepository<Invoice>>();
        IRepository<Billee> billeeRepository = provider.GetRequiredService<IRepository<Billee>>();
        string invoiceKey = Invoice.BuildRowKey(one.InvoiceID);
        string billeeKey = Billee.BuildRowKey(same);
        string ownerOne = Invoice.BuildPartitionKey(one.BillerID);
        string ownerTwo = Invoice.BuildPartitionKey(two.BillerID);
        string versionOne = (await invoiceRepository.RetrieveAsync(ownerOne, invoiceKey))!.ETag!;
        string versionTwo = (await invoiceRepository.RetrieveAsync(ownerTwo, invoiceKey))!.ETag!;
        string recipientVersion = (await billeeRepository.RetrieveAsync(
            Billee.BuildPartitionKey(one.BillerID), billeeKey))!.ETag!;

        HttpRequest firstList = await OwnedQueryRequestAsync(one.BillerID, one.Tenant,
            JsonSerializer.Serialize(new { limit = 100, name = "Owner one" }));
        JsonResult firstPage = (JsonResult)await handler.QueryOwnedBillees(firstList, default);
        Assert.AreEqual(same, ((BilleePage)firstPage.Value!).Billees.Single().BilleeId);
        Assert.AreEqual("no-store", firstList.HttpContext.Response.Headers.CacheControl.ToString());

        JsonResult first = (JsonResult)await handler.LookupOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, JsonSerializer.Serialize(new { billeeId = same })), default);
        JsonResult second = (JsonResult)await handler.LookupOwnedBillee(
            await OwnedQueryRequestAsync(two.BillerID, two.Tenant, JsonSerializer.Serialize(new { billeeId = same })), default);
        Assert.AreEqual("Owner one profile", ((BilleeRecord)first.Value!).Details.Name);
        Assert.AreEqual("Owner two profile", ((BilleeRecord)second.Value!).Details.Name);

        JsonResult listed = (JsonResult)await handler.QueryOwnedInvoices(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, JsonSerializer.Serialize(new { billeeId = same })), default);
        Assert.AreEqual(one.InvoiceID, ((InvoiceBrowsePage)listed.Value!).Invoices.Single().InvoiceId);
        JsonResult lookup = (JsonResult)await handler.LookupOwnedInvoice(
            await OwnedQueryRequestAsync(two.BillerID, two.Tenant, JsonSerializer.Serialize(new { invoiceId = one.InvoiceID })), default);
        InvoiceBrowseDetails owned = (InvoiceBrowseDetails)lookup.Value!;
        Assert.AreEqual("Owner two profile", owned.Summary.BilleeName);
        Assert.AreEqual(InvoiceBrowseLineStatus.Verified, owned.LineStatus);
        Assert.AreEqual("Owner two logical line", owned.Lines!.Single().Subject);
        Assert.IsNull(owned.HtmlView);
        string wire = JsonSerializer.Serialize(lookup.Value, (JsonSerializerOptions)lookup.SerializerSettings!);
        using JsonDocument json = JsonDocument.Parse(wire);
        Assert.IsFalse(json.RootElement.TryGetProperty("token", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("partitionKey", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("htmlView", out _));

        Assert.IsInstanceOfType<NotFoundResult>(await handler.LookupOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, Guid.NewGuid(), JsonSerializer.Serialize(new { billeeId = same })), default));
        Assert.IsInstanceOfType<NotFoundResult>(await handler.LookupOwnedInvoice(
            await OwnedQueryRequestAsync(two.BillerID, Guid.NewGuid(), JsonSerializer.Serialize(new { invoiceId = one.InvoiceID })), default));
        JsonResult deniedList = (JsonResult)await handler.QueryOwnedInvoices(
            await OwnedQueryRequestAsync(two.BillerID, Guid.NewGuid(), "{}"), default);
        Assert.IsEmpty(((InvoiceBrowsePage)deniedList.Value!).Invoices);
        Assert.AreEqual(versionOne, (await invoiceRepository.RetrieveAsync(ownerOne, invoiceKey))!.ETag);
        Assert.AreEqual(versionTwo, (await invoiceRepository.RetrieveAsync(ownerTwo, invoiceKey))!.ETag);
        Assert.AreEqual(recipientVersion, (await billeeRepository.RetrieveAsync(
            Billee.BuildPartitionKey(one.BillerID), billeeKey))!.ETag);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Application_owner_query_rejects_ambiguous_authentication_body_and_extra_owner_arguments()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await ReserveHome(fixture.BillerID, fixture.Tenant);
        var provider = host!.Services;
        var handler = new OwnedInvoicingQueries(provider.GetRequiredService<BilleeDirectoryFlow>(),
            provider.GetRequiredService<InvoiceBrowseFlow>());

        HttpRequest anonymous = new DefaultHttpContext().Request;
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedInvoices(anonymous, default));
        Assert.AreEqual("no-store", anonymous.HttpContext.Response.Headers.CacheControl.ToString());

        HttpRequest mcp = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        mcp.HttpContext.User = new(new ClaimsIdentity(
            [new(ClaimTypes.Sid, fixture.BillerID.ToString("D")),
             new(ClaimTypes.GroupSid, fixture.Tenant.ToString("D"))],
            InvoiceMcpOAuthTokenService.AuthenticationScheme));
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedBillees(mcp, default));

        HttpRequest ambiguous = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        ((ClaimsIdentity)ambiguous.HttpContext.User.Identity!).AddClaim(new(ClaimTypes.Sid, Guid.NewGuid().ToString("D")));
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedBillees(ambiguous, default));

        foreach (string invalid in new[]
        {
            "null", "[]", "{\"limit\":1,\"limit\":2}", "{\"Limit\":1}",
            "{\"billerId\":\"" + Guid.NewGuid().ToString("D") + "\"}",
            "{\"tenant\":\"" + Guid.NewGuid().ToString("D") + "\"}",
            "{\"limit\":0}", "{\"name\":\"" + new string('x', 4200) + "\"}",
        })
        {
            HttpRequest bad = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, invalid);
            Assert.IsInstanceOfType<BadRequestResult>(await handler.QueryOwnedBillees(bad, default));
            Assert.AreEqual("no-store", bad.HttpContext.Response.Headers.CacheControl.ToString());
        }
        HttpRequest url = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        url.QueryString = new QueryString("?limit=1");
        Assert.IsInstanceOfType<BadRequestResult>(await handler.QueryOwnedBillees(url, default));
        HttpRequest contentType = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        contentType.ContentType = "text/plain";
        Assert.IsInstanceOfType<BadRequestResult>(await handler.QueryOwnedBillees(contentType, default));
        Assert.IsEmpty(messages);
    }

    private static async Task<HttpRequest> OwnedQueryRequestAsync(Guid owner, Guid group, string json)
    {
        HttpRequest request = await ItemRequestAsync(owner, group);
        request.ContentType = "application/json";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return request;
    }
}
