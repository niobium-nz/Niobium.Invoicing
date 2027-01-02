using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_operations_page_public_contract_and_anonymous_refusal()
    {
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        const string origin = "https://test.api.invoicing.niobium.co.nz";
        using HttpClient browser = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(origin),
            Timeout = TimeSpan.FromSeconds(40),
        };
        using HttpResponseMessage health = await browser.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using JsonDocument healthBody = JsonDocument.Parse(await health.Content.ReadAsStreamAsync());
        Assert.IsTrue(healthBody.RootElement.GetProperty("commit").GetString() == verifiedTestCommit
            && verifiedTestCommit == Required("TEST_EXPECTED_COMMIT"));

        using HttpResponseMessage page = await browser.GetAsync("/operations");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains(await page.Content.ReadAsStringAsync(), "/operations/page.js");
        Assert.IsTrue(page.Headers.CacheControl?.NoStore == true);
        Assert.IsTrue(page.Headers.TryGetValues("Content-Security-Policy", out var policy) && policy.Single().Contains("form-action 'none'"));
        using HttpResponseMessage script = await browser.GetAsync("/operations/page.js");
        Assert.AreEqual(HttpStatusCode.OK, script.StatusCode);
        Assert.AreEqual("text/javascript", script.Content.Headers.ContentType?.MediaType);
        using HttpResponseMessage config = await browser.GetAsync("/operations/config");
        Assert.AreEqual(HttpStatusCode.OK, config.StatusCode);
        using JsonDocument settings = JsonDocument.Parse(await config.Content.ReadAsStreamAsync());
        Assert.IsTrue(settings.RootElement.GetProperty("isTest").GetBoolean());
        Assert.HasCount(2, settings.RootElement.EnumerateObject().ToArray());
        if (OtherApplication.HasValue)
            Assert.AreEqual(JsonValueKind.Null, settings.RootElement.GetProperty("application").ValueKind);
        else
            Assert.AreEqual(FirstApplication, settings.RootElement.GetProperty("application").GetGuid());
        using HttpResponseMessage anonymous = await browser.GetAsync("/operations/access");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        TestContext.WriteLine("Operations public page/config and anonymous access refusal passed; no login or role mutation.");
    }
}
