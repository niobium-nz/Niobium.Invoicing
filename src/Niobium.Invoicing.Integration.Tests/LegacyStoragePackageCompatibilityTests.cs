using Azure;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Niobium.Database.StorageTable;
using Niobium.Identity;
using System.Net;
using System.Text;

namespace Niobium.Invoicing.Integration.Tests;

// Compatibility of the actual referenced storage package under the existing
// legacy/default-off policy. All transport responses are fictional and private;
// this neither creates a real table client session nor qualifies semantic mode.
[TestClass]
public sealed class LegacyStoragePackageCompatibilityTests
{
    private const string Tag = "W/\"legacy-before\"";
    private const string RowJson = """{"odata.etag":"W/\"legacy-before\"","PartitionKey":"legacy-partition","RowKey":"legacy-row","Value":"synthetic"}""";

    [TestMethod]
    public void Legacy_storage_defaults_are_unchanged()
    {
        StorageTableOptions options = new();
        Assert.IsFalse(options.ReportSemanticFailures);
        Assert.AreEqual(5, options.MaxRetries);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.MaxDelay);
        Assert.IsFalse(options.EnableInteractiveIdentity);
    }

    [TestMethod]
    public void Actual_default_factory_registration_does_not_select_semantic_or_single_attempt_mode()
    {
        int authenticatorRequests = 0;
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(new Lazy<IAuthenticator>(() =>
        {
            authenticatorRequests++;
            throw new InvalidOperationException("No authenticator belongs in this fixture.");
        }));
        services.AddDatabase();
        using ServiceProvider provider = services.BuildServiceProvider();
        StorageTableOptions options = provider.GetRequiredService<IOptions<StorageTableOptions>>().Value;
        IAzureTableClientFactory factory = provider.GetRequiredService<IAzureTableClientFactory>();
        Assert.IsFalse(options.ReportSemanticFailures);
        Assert.IsFalse(factory.ReportSemanticFailures);
        Assert.IsFalse(factory.GuaranteesSingleAttemptWrites);
        Assert.AreEqual(0, authenticatorRequests);
        // Only inspect actual package registration/options. Never create a service client.
    }

    [TestMethod]
    public async Task Legacy_point_read_retains_exact_identity_value_and_version()
    {
        using Fiction fixture = new(HttpStatusCode.OK, RowJson);
        Row? row = await fixture.Repository.RetrieveAsync("legacy-partition", "legacy-row");
        Assert.IsNotNull(row);
        Assert.AreEqual("legacy-partition", row.Partition);
        Assert.AreEqual("legacy-row", row.Key);
        Assert.AreEqual("synthetic", row.Value);
        Assert.AreEqual(Tag, row.Version);
        Assert.IsTrue(await fixture.Repository.ExistsAsync("legacy-partition", "legacy-row"));
        fixture.AssertReads(2);
    }

    [TestMethod]
    [DataRow("EntityNotFound")]
    [DataRow("ResourceNotFound")]
    [DataRow("TableNotFound")]
    public async Task Legacy_404_behavior_remains_nullable_not_a_new_semantic_contract(string code)
    {
        using Fiction fixture = new(HttpStatusCode.NotFound, code: code);
        Assert.IsNull(await fixture.Repository.RetrieveAsync("legacy-partition", "legacy-row"));
        Assert.IsFalse(await fixture.Repository.ExistsAsync("legacy-partition", "legacy-row"));
        fixture.AssertReads(2);
    }

    [TestMethod]
    [DataRow(403, "AuthorizationFailure")]
    [DataRow(503, "ServerBusy")]
    public async Task Legacy_failed_reads_keep_HTTP_status_and_native_inner_failure(int status, string code)
    {
        using Fiction fixture = new((HttpStatusCode)status, code: code);
        HttpRequestException read = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            fixture.Repository.RetrieveAsync("legacy-partition", "legacy-row"));
        HttpRequestException exists = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            fixture.Repository.ExistsAsync("legacy-partition", "legacy-row"));
        foreach (HttpRequestException error in new[] { read, exists })
        {
            Assert.AreEqual((HttpStatusCode)status, error.StatusCode);
            Assert.IsInstanceOfType<RequestFailedException>(error.InnerException);
        }
        fixture.AssertReads(2);
    }

    [TestMethod]
    public async Task Legacy_conditional_update_accepts_only_a_successful_fictional_response()
    {
        using Fiction fixture = new(HttpStatusCode.NoContent);
        Row result = (await fixture.Repository.UpdateAsync([OwnedRow()], preconditionCheck: true)).Single();
        Assert.AreEqual("legacy-partition", result.Partition);
        Assert.AreEqual("legacy-row", result.Key);
        Assert.AreEqual("synthetic", result.Value);
        fixture.AssertConditionalUpdate();
    }

    [TestMethod]
    [DataRow(412, "UpdateConditionNotSatisfied")]
    [DataRow(503, "ServerBusy")]
    public async Task Legacy_failed_conditional_update_is_neither_success_nor_a_new_typed_outcome(int status, string code)
    {
        using Fiction fixture = new((HttpStatusCode)status, code: code);
        RequestFailedException failure = await Assert.ThrowsExactlyAsync<RequestFailedException>(() =>
            fixture.Repository.UpdateAsync([OwnedRow()], preconditionCheck: true));
        Assert.AreEqual(status, failure.Status);
        // One submitted call to the private handler. This does not identify
        // whether a real remote write committed or authorize a domain retry.
        fixture.AssertConditionalUpdate();
    }

    private static Row OwnedRow() => new() { Partition = "legacy-partition", Key = "legacy-row", Version = Tag, Value = "synthetic" };

    private sealed class Fiction : IDisposable
    {
        private readonly FakeHandler handler;
        private readonly HttpClient http;
        private readonly Factory factory;
        public CloudTableRepository<Row> Repository { get; }

        public Fiction(HttpStatusCode status, string? body = null, string? code = null)
        {
            handler = new(status, body, code);
            http = new(handler);
            TableClientOptions options = new() { Transport = new HttpClientTransport(http) };
            // Disable SDK retries only in this private deterministic fixture.
            options.Retry.MaxRetries = 0;
            TableServiceClient client = new(new Uri("https://legacy-storage.invalid"),
                new AzureSasCredential("sv=2022-11-02&sig=synthetic-only"), options);
            factory = new(client);
            Assert.IsFalse(((IAzureTableClientFactory)factory).ReportSemanticFailures);
            Assert.IsFalse(((IAzureTableClientFactory)factory).GuaranteesSingleAttemptWrites);
            Repository = new(factory, NullLogger<CloudTableRepository<Row>>.Instance) { TableName = "LegacyFixture" };
        }

        public void AssertReads(int count)
        {
            Assert.AreEqual(count, factory.Calls.Count);
            Assert.AreEqual(count, handler.Calls.Count);
            foreach (var call in factory.Calls)
            {
                Assert.AreEqual(DatabasePermissions.Query, call.Permission);
                Assert.AreEqual("legacy-partition", call.Partition);
            }
            foreach (var call in handler.Calls)
            {
                Assert.AreEqual(HttpMethod.Get, call.Method);
                Assert.IsNull(call.IfMatch);
            }
        }

        public void AssertConditionalUpdate()
        {
            Assert.AreEqual(1, factory.Calls.Count);
            Assert.AreEqual(DatabasePermissions.Update, factory.Calls[0].Permission);
            Assert.IsNull(factory.Calls[0].Partition);
            Assert.AreEqual(1, handler.Calls.Count);
            Assert.AreEqual(HttpMethod.Put, handler.Calls[0].Method);
            Assert.AreEqual(Tag, handler.Calls[0].IfMatch);
        }

        public void Dispose() => http.Dispose();
    }

    private sealed class Factory(TableServiceClient client) : IAzureTableClientFactory
    {
        public List<(DatabasePermissions Permission, string? Partition)> Calls { get; } = [];
        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table,
            string? partition = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual("LegacyFixture", table);
            Calls.Add((permissions.Single(), partition));
            return Task.FromResult(client);
        }
    }

    private sealed class FakeHandler(HttpStatusCode status, string? body, string? code) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string? IfMatch)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual("https", request.RequestUri!.Scheme);
            Assert.AreEqual("legacy-storage.invalid", request.RequestUri.Host);
            StringAssert.Contains(WebUtility.UrlDecode(request.RequestUri.AbsolutePath), "LegacyFixture(PartitionKey='legacy-partition',RowKey='legacy-row')");
            string? ifMatch = request.Headers.TryGetValues("If-Match", out IEnumerable<string>? values) ? values.Single() : null;
            Calls.Add((request.Method, ifMatch));
            HttpResponseMessage response = new(status);
            if (body != null)
                response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (code != null)
            {
                response.Content = new StringContent($$$$"""{"odata.error":{"code":"{{{{code}}}}","message":{"lang":"en-US","value":"fictional failure"}}}""", Encoding.UTF8, "application/json");
                response.Headers.Add("x-ms-error-code", code);
            }
            if (status == HttpStatusCode.NoContent)
                response.Headers.TryAddWithoutValidation("ETag", "W/\"legacy-after\"");
            return Task.FromResult(response);
        }
    }

    public sealed class Row
    {
        [EntityKey(EntityKeyKind.PartitionKey)] public string Partition { get; set; } = "";
        [EntityKey(EntityKeyKind.RowKey)] public string Key { get; set; } = "";
        [EntityKey(EntityKeyKind.ETag)] public string? Version { get; set; }
        public string? Value { get; set; }
    }
}
