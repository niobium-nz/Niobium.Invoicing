using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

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

        OAuthTransactionRetention retention = new(host!.Services.GetRequiredService<IAzureTableClientFactory>(), new RetentionClock(cutoff));
        Assert.AreEqual(1, await retention.DeleteExpiredAsync(default));
        Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(shard, expired)).HasValue);
        Assert.IsTrue((await table.GetEntityIfExistsAsync<TableEntity>(shard, pending)).HasValue);
        Assert.IsTrue((await table.GetEntityIfExistsAsync<TableEntity>(other, rotated)).HasValue);
        Assert.AreEqual(0, await retention.DeleteExpiredAsync(default));

        static TableEntity Row(string partition, string id, DateTimeOffset expiry) => new(partition, id)
        {
            [nameof(OAuthTransaction.ExpiresAt)] = expiry,
        };
    }

    private sealed class RetentionClock(DateTimeOffset cutoff) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => cutoff;
    }
}
