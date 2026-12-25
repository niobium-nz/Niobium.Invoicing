using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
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
}
