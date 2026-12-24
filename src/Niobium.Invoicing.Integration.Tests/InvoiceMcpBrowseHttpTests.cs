using System.Security.Claims;
using System.Security.Cryptography;
using Niobium.Invoicing.Authentication;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Options;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceMcpBrowseHttpTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task List_then_get_checks_directory_role_and_never_returns_saved_link_credentials(bool allowDirectory, bool oauth)
    {
        Guid tenant = Guid.NewGuid();
        Guid seller = Guid.NewGuid();
        Guid billeeId = Guid.NewGuid();
        long id = Invoice.ParseID(DateTimeOffset.UtcNow);
        Biller biller = new()
        {
            PartitionKey = tenant,
            RowKey = seller,
            BusinessName = "Synthetic seller",
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland",
        };
        Billee billee = new()
        {
            Biller = seller,
            ID = billeeId,
            Name = "Synthetic buyer",
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland",
        };
        Invoice invoice = Invoice.BuildNew(id, biller, billee);
        invoice.GrandTotalCents = 5400;
        invoice.Terms = "Synthetic terms";
        invoice.Token = "never-surface-this-token";
        var options = Microsoft.Extensions.Options.Options.Create(new BillingOptions
        {
            GetInvoiceEndpoint = "https://example.invalid",
            InvoiceTokenSecretSalt = "synthetic integration options",
        });

        string partition = Invoice.BuildPartitionKey(seller);
        string row = Invoice.BuildRowKey(id);
        Mock<IRepository<Invoice>> invoices = new(MockBehavior.Strict);
        invoices.Setup(r => r.GetAsync(partition, 25, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityBag<Invoice>([invoice], null));
        invoices.Setup(r => r.RetrieveAsync(partition, row, It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);
        InvoiceDomain BuildDomain() => new(options, new(() => invoices.Object), [],
            null!, null!, TimeProvider.System, null!, null!, null!);
        GenericDomainRepository<InvoiceDomain, Invoice> domains = new(BuildDomain, new(() => invoices.Object));

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddInvoiceMcp();
        builder.Services.AddSingleton(new InvoiceBrowseFlow(invoices.Object, domains, options, TimeProvider.System));
        using IHost host = builder.Build();
        List<Claim> claims =
        [
            new(ClaimTypes.Sid, seller.ToString()),
            new(ClaimTypes.GroupSid, tenant.ToString()),
            new(ClaimTypes.Role, "invoicing.mcp.read"),
        ];
        if (allowDirectory)
            claims.Add(new Claim(ClaimTypes.Role, "invoicing.mcp.directory"));
        ClaimsPrincipal principal = await HttpBoundaryTests.Parser().ParseAsync(HttpBoundaryTests.Token([.. claims]));
        Guid unrelatedTenant = Guid.NewGuid();
        const string resource = "https://invoices.example.invalid/mcp";
        InvoiceMcpOAuthTokenService tokens = new("https://invoices.example.invalid", resource, RandomNumberGenerator.GetBytes(32),
            300, TimeProvider.System, [tenant, unrelatedTenant]);
        string Token(Guid group) => tokens.Issue(new OAuthRedeemedCode("synthetic", resource,
            new OAuthBusinessGrant(seller, seller, group, InvoiceMcpScopePolicy.Read + " " + InvoiceMcpScopePolicy.Directory))).AccessToken;


        using JsonDocument listed = await CallAsync("list_invoices", new { billeeId });
        JsonElement list = listed.RootElement.GetProperty("result");
        if (!allowDirectory)
        {
            Assert.IsTrue(list.GetProperty("isError").GetBoolean());
            using JsonDocument denied = await CallAsync("get_invoice", new { invoiceId = id });
            Assert.IsTrue(denied.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            invoices.VerifyNoOtherCalls();
            return;
        }

        foreach (object retiredArguments in new object[]
        {
            new { customerId = Guid.NewGuid() },
            new { CustomerId = Guid.NewGuid() },
            new { billeeId, customerId = Guid.NewGuid() },
        })
        {
            using JsonDocument retired = await CallAsync("list_invoices", retiredArguments);
            JsonElement error = retired.RootElement.GetProperty("result");
            Assert.IsTrue(error.GetProperty("isError").GetBoolean(), "Retired optional filter must never become an unfiltered listing.");
            Assert.IsFalse(error.TryGetProperty("structuredContent", out _));
        }
        invoices.Verify(r => r.GetAsync(partition, 25, null, null, It.IsAny<CancellationToken>()), Times.Once);
        long resultId = list.GetProperty("structuredContent").GetProperty("invoices")[0].GetProperty("invoiceId").GetInt64();
        Assert.AreEqual(id, resultId);
        using JsonDocument details = await CallAsync("get_invoice", new { invoiceId = resultId });
        JsonElement structured = details.RootElement.GetProperty("result").GetProperty("structuredContent");
        Assert.AreEqual(5400L, structured.GetProperty("summary").GetProperty("grandTotalCents").GetInt64());
        Assert.AreEqual("Synthetic terms", structured.GetProperty("terms").GetString());
        Assert.AreEqual("Unverified", structured.GetProperty("lineStatus").GetString());
        Assert.DoesNotContain("never-surface-this-token", details.RootElement.GetRawText());
        if (oauth)
        {
            // A valid scoped token cannot turn a tenant ownership failure into an OAuth step-up.
            (int status, string body, var headers) = await InvoiceMcpHttpTests.SendAsync(host, new ClaimsPrincipal(),
                "POST", false, JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id = 4, method = "tools/call",
                    @params = new { name = "get_invoice", arguments = new { invoiceId = id } },
                }), Token(unrelatedTenant), tokens);
            Assert.AreEqual(200, status);
            Assert.IsFalse(headers.ContainsKey("WWW-Authenticate"));
            using JsonDocument denial = InvoiceMcpHttpTests.ParseMessage(body);
            Assert.IsTrue(denial.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.IsFalse(denial.RootElement.GetProperty("result").TryGetProperty("structuredContent", out _));
        }


        async Task<JsonDocument> CallAsync(string name, object arguments)
        {
            (int status, string response, _) = await InvoiceMcpHttpTests.SendAsync(host, oauth ? new ClaimsPrincipal() : principal, "POST", false,
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name, arguments } }),
                oauth ? Token(tenant) : null, oauth ? tokens : null);
            Assert.AreEqual(200, status);
            return InvoiceMcpHttpTests.ParseMessage(response);
        }
    }
}
