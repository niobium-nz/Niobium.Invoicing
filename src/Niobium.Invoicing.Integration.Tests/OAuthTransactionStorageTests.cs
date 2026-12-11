using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class OAuthTransactionStorageTests
{
    [TestMethod]
    public async Task Actual_Table_ETags_allow_exactly_one_concurrent_code_redemption()
    {
        string? endpoint = Environment.GetEnvironmentVariable("NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT");
        if (String.IsNullOrWhiteSpace(endpoint))
        {
            Assert.Inconclusive("Set NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT to isolated loopback Azurite.");
            return;
        }
        Uri uri = new(endpoint);
        Assert.IsTrue(uri.IsLoopback && uri.Scheme == "http" && String.IsNullOrEmpty(uri.Query));
        // Published Azurite development key, never a cloud credential.
        const string EmulatorKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";
        TableClientOptions transport = new();
        transport.Retry.MaxRetries = 0;
        TableServiceClient service = new(uri, new TableSharedKeyCredential("devstoreaccount1", EmulatorKey), transport);
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            CloudTableRepository<OAuthTransaction> repository = new(new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
            { TableName = tableName };
            OAuthTransactionDomain domain = new(repository, TimeProvider.System);
            string verifier = new('x', 43);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", OAuthTransaction.ProofChallenge(verifier));
            OAuthLoginTicket ticket = await domain.CreateAsync(request, default);
            Assert.IsNotNull(await domain.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));
            OAuthBusinessGrant expected = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), request.Scope);
            string? code = await domain.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, expected, default);
            Assert.IsNotNull(code);
            OAuthBusinessGrant?[] results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
                domain.RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource, verifier, default)));
            Assert.AreEqual(1, results.Count(result => result != null));
            Assert.AreEqual(expected, results.Single(result => result != null));
            Assert.IsNull(await domain.RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource, verifier, default));
            StorageKey key = OAuthTransaction.Key(ticket.Transaction);
            TableEntity row = (await service.GetTableClient(tableName).GetEntityAsync<TableEntity>(key.PartitionKey, key.RowKey)).Value;
            string payload = row.GetString(nameof(OAuthTransaction.TransactionData))!;
            Assert.IsFalse(payload.Contains(code, StringComparison.Ordinal));
            Assert.IsFalse(payload.Contains(ticket.BrowserSecret, StringComparison.Ordinal));
            StringAssert.Contains(payload, "\"state\":2");
        }
        finally
        {
            await service.DeleteTableAsync(tableName);
        }
    }

    private sealed class Factory(TableServiceClient service) : IAzureTableClientFactory
    {
        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table,
            string? partition = null, CancellationToken cancellationToken = default) => Task.FromResult(service);
    }
}
