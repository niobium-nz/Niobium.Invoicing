using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.WebUtilities;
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
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            OAuthTransactionDomain NewWorker() => new(new CloudTableRepository<OAuthTransaction>(
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = tableName }, TimeProvider.System);
            OAuthTransactionDomain domain = NewWorker();
            string verifier = new('x', 43);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", ComputeS256Challenge(verifier));
            OAuthLoginTicket ticket = await domain.CreateAsync(request, default);
            Assert.IsNotNull(await domain.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));
            OAuthBusinessGrant expected = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), request.Scope);
            string? code = await domain.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, expected, default);
            Assert.IsNotNull(code);
            OAuthBusinessGrant?[] results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
                NewWorker().RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource, verifier, default)));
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

    [TestMethod]
    public async Task Expiry_browser_binding_and_PKCE_checks_hold_across_independent_domain_instances()
    {
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            var clock = new TestClock();
            OAuthTransactionDomain NewWorker() => new(new CloudTableRepository<OAuthTransaction>(
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = tableName }, clock);
            OAuthTransactionDomain first = NewWorker(), second = NewWorker();
            string verifier = new('z', 43);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", ComputeS256Challenge(verifier));
            OAuthBusinessGrant grant = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), request.Scope);
            OAuthLoginTicket ticket = await first.CreateAsync(request, default);
            Assert.AreEqual(request, await second.ReadPendingAsync(ticket.Transaction, ticket.BrowserSecret, default));
            Assert.IsNull(await second.BeginLoginAttemptAsync(ticket.Transaction, new string('r', 43), ticket.Csrf, default));
            Assert.IsNull(await second.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, grant, default));
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.IsNull(await second.ReadPendingAsync(ticket.Transaction, ticket.BrowserSecret, default));
            Assert.IsNull(await second.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));

            ticket = await first.CreateAsync(request, default);
            Assert.IsNotNull(await second.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));
            string? code = await first.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, grant, default);
            Assert.IsNotNull(code);
            Assert.IsTrue(code.Length == 87 && code.StartsWith(ticket.Transaction + ".", StringComparison.Ordinal),
                "The issued code must use the original authorization-code representation.");
            string changedCode = code[..^1] + (code[^1] == 'a' ? 'b' : 'a');
            Assert.IsNull(await second.RedeemAsync(changedCode, request.ClientId, request.RedirectUri, request.Resource, verifier, default));
            Assert.IsNull(await second.RedeemAsync(code + ".", request.ClientId, request.RedirectUri, request.Resource, verifier, default));
            Assert.IsNull(await second.RedeemAsync(code, "other-client", request.RedirectUri, request.Resource, verifier, default));
            Assert.IsNull(await second.RedeemAsync(code, request.ClientId, request.RedirectUri + "/", request.Resource, verifier, default));
            Assert.IsNull(await second.RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource + "/", verifier, default));
            Assert.IsNull(await second.RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource, new string('w', 43), default));
            clock.Advance(TimeSpan.FromMinutes(2));
            Assert.IsNull(await second.RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource, verifier, default));
        }
        finally
        {
            await service.DeleteTableAsync(tableName);
        }
    }

    private static string ComputeS256Challenge(string verifier)
        => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private static TableServiceClient LocalStore()
    {
        string? endpoint = Environment.GetEnvironmentVariable("NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT");
        if (String.IsNullOrWhiteSpace(endpoint))
        {
            Assert.Inconclusive("Set NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT to isolated loopback Azurite.");
            throw new InvalidOperationException("A task-local Table endpoint is required.");
        }
        Uri uri = new(endpoint);
        Assert.IsTrue(uri.IsLoopback && uri.Scheme == "http" && String.IsNullOrEmpty(uri.Query));
        // Published Azurite development key, never a cloud credential.
        const string EmulatorKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";
        TableClientOptions transport = new();
        transport.Retry.MaxRetries = 0;
        return new TableServiceClient(uri, new TableSharedKeyCredential("devstoreaccount1", EmulatorKey), transport);
    }

    private sealed class Factory(TableServiceClient service) : IAzureTableClientFactory
    {
        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table,
            string? partition = null, CancellationToken cancellationToken = default) => Task.FromResult(service);
    }
}
