using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Profile;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class ProfileConsumerCompatibilityTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Received_missing_Profile_stops_ordinary_invoice_without_any_writes(bool legacyMarker)
    {
        IssuanceScenario scenario = new();
        scenario.Request.NotifyBillee = true;
        using ResponseFixture handler = new(scenario, () =>
        {
            HttpResponseMessage response = new(HttpStatusCode.NotFound) { Content = new UnreadableContent() };
            if (legacyMarker)
                response.Headers.Add("Niobium-Profile", "missing");
            return response;
        });
        using HttpClient client = Client(handler);
        ApplicationException failure = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            scenario.CreateFlow(new PackageProfile(client)).RunAsync(scenario.Request, null, CancellationToken.None));
        Assert.AreEqual(404, failure.ErrorCode);
        AssertNoEffects(scenario, handler);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.Conflict)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task Other_received_Profile_failure_is_not_missing_or_a_saved_invoice(HttpStatusCode status)
    {
        IssuanceScenario scenario = new();
        scenario.Request.NotifyBillee = true;
        using ResponseFixture handler = new(scenario, () => new(status) { Content = new UnreadableContent() });
        using HttpClient client = Client(handler);
        ApplicationException failure = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            scenario.CreateFlow(new PackageProfile(client)).RunAsync(scenario.Request, null, CancellationToken.None));
        Assert.AreEqual(500, failure.ErrorCode);
        AssertNoEffects(scenario, handler);
    }

    [TestMethod]
    public async Task Lost_Profile_response_is_not_missing_or_a_saved_invoice()
    {
        IssuanceScenario scenario = new();
        scenario.Request.NotifyBillee = true;
        using ResponseFixture handler = new(scenario, () => throw new HttpRequestException("Synthetic transport failure"));
        using HttpClient client = Client(handler);
        ApplicationException failure = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            scenario.CreateFlow(new PackageProfile(client)).RunAsync(scenario.Request, null, CancellationToken.None));
        Assert.AreEqual(500, failure.ErrorCode);
        AssertNoEffects(scenario, handler);
    }

    [TestMethod]
    public async Task Caller_cancellation_is_not_reported_as_missing_or_a_saved_invoice()
    {
        IssuanceScenario scenario = new();
        scenario.Request.NotifyBillee = true;
        using CancellationTokenSource source = new();
        using ResponseFixture handler = new(scenario, () =>
        {
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        });
        using HttpClient client = Client(handler);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            scenario.CreateFlow(new PackageProfile(client)).RunAsync(scenario.Request, null, source.Token));
        AssertNoEffects(scenario, handler);
    }

    [TestMethod]
    public async Task Invalid_successful_Profile_representation_is_not_missing_or_a_saved_invoice()
    {
        IssuanceScenario scenario = new();
        scenario.Request.NotifyBillee = true;
        using ResponseFixture handler = new(scenario, () => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        });
        using HttpClient client = Client(handler);
        ApplicationException failure = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            scenario.CreateFlow(new PackageProfile(client)).RunAsync(scenario.Request, null, CancellationToken.None));
        Assert.AreEqual(500, failure.ErrorCode);
        AssertNoEffects(scenario, handler);
    }

    [TestMethod]
    public async Task Found_Profile_keeps_business_snapshot_and_integer_cent_totals()
    {
        IssuanceScenario scenario = new();
        string body = JsonSerializer.Serialize(scenario.Biller, JsonSerializerOptions.Web);
        using ResponseFixture handler = new(scenario, () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using HttpClient client = Client(handler);
        await scenario.CreateFlow(new PackageProfile(client)).RunAsync(scenario.Request, null, CancellationToken.None);
        Assert.AreEqual(1, handler.Requests);
        Assert.IsNotNull(scenario.Stored);
        Assert.AreEqual(scenario.Request.BillerID, scenario.Stored.Biller);
        Assert.AreEqual(11500L, scenario.Stored.GrandTotalCents);
        Assert.AreEqual(10000L, scenario.Items.Single().LineTotalCents);
        Assert.AreEqual("Bank transfer", scenario.Stored.PaymentInstructions);
        Assert.IsEmpty(scenario.Messages);
    }

    private static HttpClient Client(HttpMessageHandler handler) => new(handler, disposeHandler: false)
    {
        BaseAddress = new Uri("https://profile.fixture.invalid")
    };

    private static void AssertNoEffects(IssuanceScenario scenario, ResponseFixture handler)
    {
        Assert.AreEqual(1, handler.Requests);
        Assert.IsNull(scenario.Stored);
        Assert.AreEqual(0, scenario.InvoiceWrites);
        Assert.AreEqual(0, scenario.ItemWrites);
        Assert.IsEmpty(scenario.Items);
        Assert.IsEmpty(scenario.History.Revisions);
        Assert.IsEmpty(scenario.History.Parts);
        Assert.IsEmpty(scenario.Messages);
    }

    // Use the actual published GenericProfileService implementation. The only
    // replacement is its local in-memory HttpClient transport, never credentials.
    private sealed class PackageProfile(HttpClient client) : GenericProfileService<Biller>(
        Mock.Of<IHttpClientFactory>(), Microsoft.Extensions.Options.Options.Create(new ProfileOptions
        {
            ProfileServiceHost = "https://profile.fixture.invalid",
            ProfileServiceEndpoint = "/profile",
            ProfileAppID = "fixture-resource"
        }), NullLogger<GenericProfileService<Biller>>.Instance)
    {
        protected override Task<HttpClient?> GetHttpClientAsync(CancellationToken cancellationToken)
            => Task.FromResult<HttpClient?>(client);

        protected override Task<HttpClient?> ConfigureHttpClientAsync(HttpClient httpClient, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Unexpected credential transport in the isolated fixture.");
    }

    private sealed class ResponseFixture(IssuanceScenario scenario, Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual($"https://profile.fixture.invalid/profile/{scenario.Request.Tenant}/{scenario.Request.BillerID}", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(response());
        }
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new InvalidOperationException("An error response body must not be read.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
