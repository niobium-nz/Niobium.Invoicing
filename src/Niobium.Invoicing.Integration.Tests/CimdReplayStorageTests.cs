using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class OAuthTransactionStorageTests
{
    [TestMethod]
    public async Task Signed_client_replay_ledger_allows_one_concurrent_consumer_and_stores_only_digest()
    {
        TableServiceClient service=LocalStore();
        string tableName="CimdReplay"+Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            TestClock clock=new();
            TableClient table=service.GetTableClient(tableName);
            OAuthTransactionDomain Worker()=>new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance){TableName=tableName},clock);
            const string jti="synthetic-not-a-stored-raw-jti";
            DateTimeOffset expiry=clock.GetUtcNow().AddMinutes(2);
            CimdReplayResult[] contenders=await Task.WhenAll(Enumerable.Range(0,16).Select(_=>
                Worker().ConsumeCimdAssertionAsync(ChatGptCimd.ClientId,jti,expiry,default)));
            Assert.AreEqual(1,contenders.Count(r=>r==CimdReplayResult.Consumed));
            Assert.AreEqual(CimdReplayResult.Repeated,await Worker().ConsumeCimdAssertionAsync(ChatGptCimd.ClientId,jti,expiry,default));
            StorageKey key=OAuthTransaction.AssertionReplayKey(ChatGptCimd.ClientId,jti);
            TableEntity row=(await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            Assert.AreEqual(4,row.GetInt32(nameof(OAuthTransaction.Version)).GetValueOrDefault());
            Assert.AreEqual("1",row.GetString(nameof(OAuthTransaction.TransactionData)));
            Assert.IsFalse(row.RowKey.Contains(jti,StringComparison.Ordinal));
            Assert.IsFalse(row.RowKey.Contains(ChatGptCimd.ClientId,StringComparison.Ordinal));
            Assert.AreEqual(expiry.ToUnixTimeSeconds(),row.GetDateTimeOffset(nameof(OAuthTransaction.ExpiresAt))!.Value.ToUnixTimeSeconds());
            // An uncertain duplicate is never accepted; the client must mint a
            // new assertion. Retained expired jti rows also cannot be reused.
            clock.Advance(TimeSpan.FromMinutes(3));
            Assert.AreEqual(CimdReplayResult.Repeated,await Worker().ConsumeCimdAssertionAsync(ChatGptCimd.ClientId,jti,
                clock.GetUtcNow().AddMinutes(2),default));
            Assert.AreEqual(CimdReplayResult.Consumed,await Worker().ConsumeCimdAssertionAsync(ChatGptCimd.ClientId,
                "new-synthetic-jti",clock.GetUtcNow().AddMinutes(2),default));
        }
        finally { await service.DeleteTableAsync(tableName); }
    }

    [TestMethod]
    public async Task Signed_client_admission_cap_does_not_create_an_unbounded_replay_row()
    {
        TableServiceClient service=LocalStore();
        string tableName="CimdBudget"+Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            TestClock clock=new();
            TableClient table=service.GetTableClient(tableName);
            OAuthTransactionDomain worker=new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance){TableName=tableName},clock);
            StorageKey admission=OAuthTransaction.AdmissionKey("cimd-assertion:"+ChatGptCimd.ClientId);
            await table.AddEntityAsync(new TableEntity(admission.PartitionKey,admission.RowKey)
            {
                [nameof(OAuthTransaction.Version)]=2,
                [nameof(OAuthTransaction.TransactionData)]=CimdAssertionReplayStore.MaximumAssertionsPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [nameof(OAuthTransaction.ExpiresAt)]=clock.GetUtcNow().AddSeconds(45),
            });
            StorageKey key=OAuthTransaction.AssertionReplayKey(ChatGptCimd.ClientId,"blocked-synthetic-jti");
            Assert.AreEqual(CimdReplayResult.Unavailable,await worker.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId,
                "blocked-synthetic-jti",clock.GetUtcNow().AddMinutes(2),default));
            Assert.IsFalse((await table.GetEntityIfExistsAsync<TableEntity>(key.PartitionKey,key.RowKey)).HasValue);
            Assert.AreEqual(CimdReplayResult.Repeated,await worker.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId,
                "blocked-synthetic-jti",clock.GetUtcNow().AddHours(1),default));
        }
        finally { await service.DeleteTableAsync(tableName); }
    }

    [TestMethod]
    public async Task Exact_duplicate_create_race_and_uncertain_committed_assertion_never_authorize_twice()
    {
        TableServiceClient service = LocalStore();
        string tableName = "CimdRace" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            TestClock clock = new();
            IRepository<OAuthTransaction> storage = new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = tableName };
            const string collided = "synthetic-collision";
            const string uncertain = "synthetic-uncertain";
            StorageKey collisionKey = OAuthTransaction.AssertionReplayKey(ChatGptCimd.ClientId, collided);
            StorageKey uncertainKey = OAuthTransaction.AssertionReplayKey(ChatGptCimd.ClientId, uncertain);
            int observedEmpty = 0;
            TaskCompletionSource bothEmpty = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<IRepository<OAuthTransaction>> intercepted = new(MockBehavior.Strict);
            intercepted.Setup(x => x.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>?>(),
                It.IsAny<CancellationToken>()))
                .Returns(async (string partition, string row, IList<string>? fields, CancellationToken token) =>
                {
                    OAuthTransaction? result = await storage.RetrieveAsync(partition, row, fields, token);
                    if (partition == collisionKey.PartitionKey && row == collisionKey.RowKey && result == null)
                    {
                        if (Interlocked.Increment(ref observedEmpty) == 2)
                            bothEmpty.TrySetResult();
                        await bothEmpty.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                    }
                    return result;
                });
            intercepted.Setup(x => x.CreateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), false,
                It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .Returns(async (IEnumerable<OAuthTransaction> rows, bool replace, DateTimeOffset? expiry, CancellationToken token) =>
                {
                    OAuthTransaction[] materialized = rows.ToArray();
                    IEnumerable<OAuthTransaction> result = await storage.CreateAsync(materialized, replace, expiry, token);
                    if (materialized.Any(row => row.Shard == uncertainKey.PartitionKey && row.HandleDigest == uncertainKey.RowKey))
                        throw new IOException("Synthetic transport failure after conditional commit.");
                    return result;
                });
            intercepted.Setup(x => x.UpdateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), true, false, It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<OAuthTransaction> rows, bool check, bool merge, CancellationToken token) =>
                    storage.UpdateAsync(rows, check, merge, token));
            OAuthTransactionDomain first = new(intercepted.Object, clock), second = new(intercepted.Object, clock);
            DateTimeOffset expiry = clock.GetUtcNow().AddMinutes(2);
            CimdReplayResult[] result = await Task.WhenAll(
                first.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId, collided, expiry, default),
                second.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId, collided, expiry, default));
            Assert.AreEqual(2, observedEmpty);
            CollectionAssert.AreEquivalent(new[] { CimdReplayResult.Consumed, CimdReplayResult.Repeated }, result);
            Assert.AreEqual(CimdReplayResult.Unavailable,
                await first.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId, uncertain, expiry, default));
            OAuthTransaction? committed = await storage.RetrieveAsync(uncertainKey.PartitionKey, uncertainKey.RowKey);
            Assert.IsNotNull(committed);
            Assert.IsTrue(committed.IsAssertionReplay(uncertainKey));
            Assert.AreEqual(CimdReplayResult.Repeated,
                await second.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId, uncertain, expiry, default));
            Assert.AreEqual(CimdReplayResult.Consumed,
                await second.ConsumeCimdAssertionAsync(ChatGptCimd.ClientId, "fresh-after-uncertain", expiry, default));
        }
        finally
        {
            await service.DeleteTableAsync(tableName);
        }
    }
}
