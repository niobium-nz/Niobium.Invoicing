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
    private const string OwnedQueryExchangeResource = "https://invoicing.synthetic.invalid";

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
        Guid registeredOtherGroup = Guid.NewGuid();
        var handler = OwnedQueryHandler(provider, one.Tenant, two.Tenant, registeredOtherGroup);
        var issue = provider.GetRequiredService<IssueFlow>();

        Guid same = Guid.NewGuid();
        var details = new BilleeDetails("Owner one profile", "NZD", "en-NZ", "Pacific/Auckland",
            Email: "synthetic@example.invalid", AddressLine1: "Synthetic address");
        await directory.CreateAsync(one.BillerID, one.Tenant, one.BillerID, same, details, default);
        await directory.CreateAsync(two.BillerID, two.Tenant, two.BillerID, same,
            details with { Name = "Owner two profile" }, default);
        one.BilleeID = same;
        two.BilleeID = same;
        two.InvoiceID = one.InvoiceID;
        two.InvoiceItems[0].Invoice = Invoice.ParseID(one.InvoiceID);
        one.InvoiceItems[0].Subject = "Owner one logical line";
        two.InvoiceItems[0].Subject = "Owner two logical line";
        two.Particulars = "Synthetic display particulars";

        // Two billers can share numeric IDs. The ordinary query uses committed
        // owner snapshots, not a shared invoice-only storage lookup.
        await RunWithOrdinaryPlacement(InvoiceItemLayout.Legacy, () => issue.RunAsync(one, null, default));
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => issue.RunAsync(two, null, default));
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
        BilleeApplicationCard card = ((BilleeApplicationPage)firstPage.Value!).Billees.Single();
        Assert.AreEqual(same, card.BilleeId);
        Assert.AreEqual("synthetic@example.invalid", card.Email);
        Assert.AreEqual("Synthetic address", card.AddressLine1);
        Assert.AreEqual("no-store", firstList.HttpContext.Response.Headers.CacheControl.ToString());

        // The browser and MCP share provider enumeration, but cursor purposes
        // remain separate. A filtered empty page still has continuation.
        var mcpPage = await directory.ListAsync(one.BillerID, one.Tenant, 1, null, "no match", false, default);
        Assert.IsEmpty(mcpPage.Billees);
        Assert.IsNotNull(mcpPage.NextCursor);
        HttpRequest wrongCursor = await OwnedQueryRequestAsync(one.BillerID, one.Tenant,
            JsonSerializer.Serialize(new { limit = 1, name = "no match", cursor = mcpPage.NextCursor }));
        Assert.IsInstanceOfType<BadRequestResult>(await handler.QueryOwnedBillees(wrongCursor, default));
        var browserPage = (BilleeApplicationPage)((JsonResult)await handler.QueryOwnedBillees(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant,
                JsonSerializer.Serialize(new { limit = 1, name = "no match" })), default)).Value!;
        Assert.IsEmpty(browserPage.Billees);
        Assert.IsNotNull(browserPage.NextCursor);
        var resume = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            directory.ListAsync(one.BillerID, one.Tenant, 1, browserPage.NextCursor, "no match", false, default));
        Assert.AreEqual(InternalError.BadRequest, resume.ErrorCode);

        JsonResult first = (JsonResult)await handler.LookupOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, JsonSerializer.Serialize(new { billeeId = same })), default);
        JsonResult second = (JsonResult)await handler.LookupOwnedBillee(
            await OwnedQueryRequestAsync(two.BillerID, two.Tenant, JsonSerializer.Serialize(new { billeeId = same })), default);
        Assert.AreEqual("Owner one profile", ((BilleeRecord)first.Value!).Details.Name);
        Assert.AreEqual("Owner two profile", ((BilleeRecord)second.Value!).Details.Name);

        JsonResult listed = (JsonResult)await handler.QueryOwnedInvoices(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, JsonSerializer.Serialize(new { billeeId = same })), default);
        InvoiceApplicationCard invoiceCard = ((InvoiceApplicationPage)listed.Value!).Invoices.Single();
        Assert.AreEqual(one.InvoiceID, invoiceCard.Summary.InvoiceId);
        Assert.AreEqual("en-NZ", invoiceCard.Culture);
        Assert.AreEqual("Pacific/Auckland", invoiceCard.TimeZone);
        Assert.AreEqual("NZD", invoiceCard.TaxCurrency);
        // The normal owned query must read the verified historical/legacy
        // snapshot even with another biller's scoped invoice at the same ID.
        var historical = (InvoiceApplicationDetails)((JsonResult)await handler.LookupOwnedInvoice(
            await OwnedQueryRequestAsync(one.BillerID, one.Tenant, JsonSerializer.Serialize(new { invoiceId = one.InvoiceID })), default)).Value!;
        Assert.AreEqual(InvoiceBrowseLineStatus.Verified, historical.Details.LineStatus);
        Assert.AreEqual("Owner one logical line", historical.Details.Lines!.Single().Subject);
        Assert.AreEqual("Owner one profile", historical.Details.Summary.BilleeName);

        JsonResult lookup = (JsonResult)await handler.LookupOwnedInvoice(
            await OwnedQueryRequestAsync(two.BillerID, two.Tenant, JsonSerializer.Serialize(new { invoiceId = one.InvoiceID })), default);
        InvoiceApplicationDetails application = (InvoiceApplicationDetails)lookup.Value!;
        InvoiceBrowseDetails owned = application.Details;
        Assert.AreEqual("NZD", application.SubtotalCurrency);
        Assert.AreEqual("en-NZ", application.Culture);
        Assert.AreEqual(0L, application.SettledCents);
        Assert.AreEqual("Synthetic display particulars", application.Particulars);
        Assert.AreEqual("Owner two profile", owned.Summary.BilleeName);
        Assert.AreEqual(InvoiceBrowseLineStatus.Verified, owned.LineStatus);
        Assert.AreEqual("Owner two logical line", owned.Lines!.Single().Subject);
        Assert.IsNull(owned.HtmlView);
        string wire = JsonSerializer.Serialize(lookup.Value, (JsonSerializerOptions)lookup.SerializerSettings!);
        using JsonDocument json = JsonDocument.Parse(wire);
        Assert.IsFalse(json.RootElement.TryGetProperty("token", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("partitionKey", out _));
        Assert.IsFalse(json.RootElement.GetProperty("details").TryGetProperty("htmlView", out _));

        Assert.IsInstanceOfType<NotFoundResult>(await handler.LookupOwnedBillee(
            await OwnedQueryRequestAsync(one.BillerID, registeredOtherGroup, JsonSerializer.Serialize(new { billeeId = same })), default));
        Assert.IsInstanceOfType<NotFoundResult>(await handler.LookupOwnedInvoice(
            await OwnedQueryRequestAsync(two.BillerID, registeredOtherGroup, JsonSerializer.Serialize(new { invoiceId = one.InvoiceID })), default));
        JsonResult deniedList = (JsonResult)await handler.QueryOwnedInvoices(
            await OwnedQueryRequestAsync(two.BillerID, registeredOtherGroup, "{}"), default);
        Assert.IsEmpty(((InvoiceApplicationPage)deniedList.Value!).Invoices);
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
        var handler = OwnedQueryHandler(provider, fixture.Tenant);

        HttpRequest anonymous = new DefaultHttpContext().Request;
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedInvoices(anonymous, default));
        Assert.AreEqual("no-store", anonymous.HttpContext.Response.Headers.CacheControl.ToString());

        // A host principal alone is not verified application bearer provenance.
        HttpRequest hostOnly = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        hostOnly.Headers.Remove("Authorization");
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedBillees(hostOnly, default));
        HttpRequest invalidCredential = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}", invalid: "signature");
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedBillees(invalidCredential, default));

        HttpRequest mcp = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        mcp.Headers.Remove("Authorization");
        mcp.HttpContext.User = new(new ClaimsIdentity(
            [new(ClaimTypes.Sid, fixture.BillerID.ToString("D")),
             new(ClaimTypes.GroupSid, fixture.Tenant.ToString("D"))],
            InvoiceMcpOAuthTokenService.AuthenticationScheme));
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.QueryOwnedBillees(mcp, default));

        HttpRequest ambiguous = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}",
            additionalClaim: new(ClaimTypes.Sid, Guid.NewGuid().ToString("D")));
        Assert.AreEqual(StatusCodes.Status403Forbidden,
            ((StatusCodeResult)await handler.QueryOwnedBillees(ambiguous, default)).StatusCode);
        HttpRequest wrongResource = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}",
            resource: "https://unrelated.synthetic.invalid");
        Assert.AreEqual(StatusCodes.Status403Forbidden,
            ((StatusCodeResult)await handler.QueryOwnedBillees(wrongResource, default)).StatusCode);
        HttpRequest unregistered = await OwnedQueryRequestAsync(fixture.BillerID, Guid.NewGuid(), "{}");
        Assert.AreEqual(StatusCodes.Status403Forbidden,
            ((StatusCodeResult)await handler.QueryOwnedBillees(unregistered, default)).StatusCode);
        HttpRequest admitted = await OwnedQueryRequestAsync(fixture.BillerID, fixture.Tenant, "{}");
        admitted.HttpContext.User = new ClaimsPrincipal();
        Assert.IsInstanceOfType<JsonResult>(await handler.QueryOwnedBillees(admitted, default));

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

    private static OwnedInvoicingQueries OwnedQueryHandler(IServiceProvider provider, params Guid[] groups)
        => new(provider.GetRequiredService<BilleeDirectoryFlow>(), provider.GetRequiredService<InvoiceBrowseFlow>(),
            HttpBoundaryTests.Parser(), Microsoft.Extensions.Options.Options.Create(new InvoiceIdentityOptions
            {
                Applications = groups.Distinct().ToArray(),
                ExchangeResource = OwnedQueryExchangeResource,
            }));

    private static async Task<HttpRequest> OwnedQueryRequestAsync(Guid owner, Guid group, string json,
        string resource = OwnedQueryExchangeResource, string? invalid = null, Claim? additionalClaim = null)
    {
        HttpRequest request = await ItemRequestAsync(owner, group);
        List<Claim> claims =
        [
            new(ClaimTypes.Sid, owner.ToString("D")),
            new(ClaimTypes.GroupSid, group.ToString("D")),
            new(Niobium.Identity.Constants.ApplicationExchangeResourceClaim, resource),
        ];
        if (additionalClaim != null)
            claims.Add(additionalClaim);
        request.Headers.Authorization = "Bearer " + HttpBoundaryTests.Token(claims, invalid);
        request.ContentType = "application/json";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return request;
    }
}
