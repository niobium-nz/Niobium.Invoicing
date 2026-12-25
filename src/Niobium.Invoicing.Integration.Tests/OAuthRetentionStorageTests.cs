using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task OAuth_retention_removes_only_expired_rows_in_the_current_shard()
    {
        DateTimeOffset cutoff = new(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);
        string shard = OAuthTransaction.RetentionShard(cutoff);
        string other = shard == "00" ? "01" : "00";
        TableClient table = tableService!.GetTableClient(prefix + nameof(OAuthTransaction));
        string expired = Guid.NewGuid().ToString("N");
        string pending = Guid.NewGuid().ToString("N");
        string rotated = Guid.NewGuid().ToString("N");
        await table.AddEntityAsync(Row(shard, expired, cutoff.AddSeconds(-1)));
        await table.AddEntityAsync(Row(shard, pending, cutoff.AddMinutes(1)));
        await table.AddEntityAsync(Row(other, rotated, cutoff.AddSeconds(-1)));
        string expiredAssertion = "assertion-" + shard + new string('A', 62);
        string liveAssertion = "assertion-" + shard + new string('B', 62);
        TableEntity Replay(string key, DateTimeOffset expiry) => new(shard, key)
        {
            [nameof(OAuthTransaction.Version)] = 4,
            [nameof(OAuthTransaction.ExpiresAt)] = expiry,
            [nameof(OAuthTransaction.TransactionData)] = "1",
        };
        await table.AddEntityAsync(Replay(expiredAssertion, cutoff.AddSeconds(-1)));
        await table.AddEntityAsync(Replay(liveAssertion, cutoff.AddMinutes(1)));

        // Rollback leaves only expiry maintenance, without client credentials or sign-in.
        using ConfigurationManager configuration = new();
        configuration["InvoiceMcpOAuthOptions:Enabled"] = "false";
        configuration["InvoiceMcpOAuthOptions:CleanupEnabled"] = "true";
        ServiceCollection services = [];
        services.AddSingleton(host!.Services.GetRequiredService<IAzureTableClientFactory>());
        services.AddSingleton<TimeProvider>(new RetentionClock(cutoff));
        services.AddInvoiceMcpOAuth(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.IsNull(provider.GetService<InvoiceMcpOAuthMetadata>());
        Assert.IsNull(provider.GetService<InvoiceMcpOAuthTokenService>());
        Assert.IsNull(provider.GetService<IInvoiceMcpLogin>());
        OAuthTransactionRetention retention = provider.GetRequiredService<OAuthTransactionRetention>();
        await new InvoiceMcpOAuthCleanup(retention).Run(new(), default);
        Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(shard, expired)).HasValue);
        Assert.IsTrue((await table.GetEntityIfExistsAsync<TableEntity>(shard, pending)).HasValue);
        Assert.IsTrue((await table.GetEntityIfExistsAsync<TableEntity>(other, rotated)).HasValue);
        Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(shard, expiredAssertion)).HasValue);
        Assert.IsTrue((await table.GetEntityIfExistsAsync<TableEntity>(shard, liveAssertion)).HasValue);
        Assert.AreEqual(0, await retention.DeleteExpiredAsync(default));

        static TableEntity Row(string partition, string id, DateTimeOffset expiry) => new(partition, id)
        {
            [nameof(OAuthTransaction.ExpiresAt)] = expiry,
        };
    }

    [TestMethod]
    public async Task Signed_assertion_replay_row_survives_acceptance_and_replica_clock_skew_until_its_retention_deadline()
    {
        DateTimeOffset expiry = new(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);
        StorageKey key = OAuthTransaction.AssertionReplayKey(ChatGptCimd.ClientId, "synthetic-skew-proof");
        DateTimeOffset retainedUntil = expiry.AddSeconds(CimdClientAssertionValidator.ReplayRetentionSeconds);
        TableClient table = tableService!.GetTableClient(prefix + nameof(OAuthTransaction));
        await table.AddEntityAsync(new TableEntity(key.PartitionKey, key.RowKey)
        {
            [nameof(OAuthTransaction.Version)] = 4,
            [nameof(OAuthTransaction.ExpiresAt)] = retainedUntil,
            [nameof(OAuthTransaction.TransactionData)] = "1",
        });
        IOAuthTransactionExpiryStore store = new OAuthTransactionTableStore(host!.Services.GetRequiredService<IAzureTableClientFactory>());
        DateTimeOffset latestAcceptanceWithSkew = expiry.AddSeconds(3 * CimdClientAssertionValidator.ClockSkewSeconds);
        _ = await store.DeleteExpiredAsync(key.PartitionKey, latestAcceptanceWithSkew, default);
        Assert.IsTrue((await table.GetEntityIfExistsAsync<TableEntity>(key.PartitionKey, key.RowKey)).HasValue);
        _ = await store.DeleteExpiredAsync(key.PartitionKey, retainedUntil, default);
        Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(key.PartitionKey, key.RowKey)).HasValue);
    }

    private sealed class RetentionClock(DateTimeOffset cutoff) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => cutoff;
    }
}

[TestClass]
public sealed class OAuthTransactionExpiryStoreTests
{
    [TestMethod]
    public async Task Cleanup_limits_pages_and_preserves_live_unversioned_or_concurrently_changed_rows()
    {
        using CancellationTokenSource source = new();
        CancellationToken token = source.Token;
        DateTimeOffset cutoff = new(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);
        string shard = OAuthTransaction.RetentionShard(cutoff);
        const string name = nameof(OAuthTransaction);
        Mock<IAzureTableClientFactory> factory = new(MockBehavior.Strict);
        Mock<TableServiceClient> service = new(MockBehavior.Strict);
        Mock<TableClient> table = new(MockBehavior.Strict);
        factory.Setup(f => f.CreateClientAsync(It.Is<IEnumerable<DatabasePermissions>>(permissions =>
            permissions.SequenceEqual(new[] { DatabasePermissions.Query, DatabasePermissions.Delete })), name, shard, token))
            .ReturnsAsync(service.Object);
        service.Setup(s => s.GetTableClient(name)).Returns(table.Object);
        ETag observed = new("observed-version");
        TableEntity Row(string id, ETag version) => new(shard, id)
        {
            ETag = version,
            [nameof(OAuthTransaction.ExpiresAt)] = cutoff,
        };
        TableEntity pending = Row("pending", observed);
        pending[nameof(OAuthTransaction.ExpiresAt)] = cutoff.AddSeconds(1);
        TableEntity other = Row("other", observed);
        other.PartitionKey = "another-shard";
        List<Page<TableEntity>> pages = [];
        pages.Add(Page<TableEntity>.FromValues([
            pending, other, Row("missing-version", default), Row("blank-version", new ETag(" ")), Row("wildcard", ETag.All),
            Row("removed", observed), Row("advanced", observed), Row("expired", observed),
        ], "more", Mock.Of<Response>()));
        for (int i = 1; i < OAuthTransactionRetention.MaximumPages; i++)
            pages.Add(Page<TableEntity>.FromValues([], "more", Mock.Of<Response>()));
        pages.Add(Page<TableEntity>.FromValues([Row("outside-budget", observed)], null, Mock.Of<Response>()));
        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {shard} and ExpiresAt le {cutoff}");
        table.Setup(t => t.QueryAsync<TableEntity>(filter, OAuthTransactionRetention.PageSize,
            It.Is<IEnumerable<string>>(fields => fields.SequenceEqual(new[] { "PartitionKey", "RowKey", "ExpiresAt" })), token))
            .Returns(AsyncPageable<TableEntity>.FromPages(pages));
        table.Setup(t => t.DeleteEntityAsync(shard, "removed", observed, token)).ThrowsAsync(new RequestFailedException(404, "Removed"));
        table.Setup(t => t.DeleteEntityAsync(shard, "advanced", observed, token)).ThrowsAsync(new RequestFailedException(412, "Advanced"));
        table.Setup(t => t.DeleteEntityAsync(shard, "expired", observed, token)).ReturnsAsync(Mock.Of<Response>());

        using ConfigurationManager settings = new();
        settings["InvoiceMcpOAuthOptions:CleanupEnabled"] = "true";
        ServiceCollection services = [];
        services.AddSingleton(factory.Object);
        services.AddInvoiceMcpOAuth(settings);
        using ServiceProvider provider = services.BuildServiceProvider();
        IOAuthTransactionExpiryStore store = provider.GetRequiredService<IOAuthTransactionExpiryStore>();
        int removed = await store.DeleteExpiredAsync(shard, cutoff, token);

        Assert.AreEqual(1, removed);
        table.VerifyAll();
    }
}
