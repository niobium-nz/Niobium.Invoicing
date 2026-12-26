using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class OAuthTransactionStorageTests
{
    private const string ReconcileIssuer = "https://reconcile.example.invalid";
    private const string ReconcileResource = ReconcileIssuer + "/mcp";
    private const string ReconcileCallback = "https://connector.example.invalid/callback";
    private const string ReconcileRead = InvoiceMcpScopePolicy.Read;
    private const string ReconcileMain = "synthetic-main";
    private const string ReconcileOther = "synthetic-other";

    [TestMethod]
    public async Task Reconciliation_only_invalidates_proven_incompatible_current_families_and_is_idempotent()
    {
        var service = LocalStore();
        string table = "Reconcile" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            TestClock clock = new();
            Guid group = Guid.NewGuid(), group2 = Guid.NewGuid(), oldGroup = Guid.NewGuid(), user = Guid.NewGuid();
            string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string oldSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            byte[] oldDigest = SHA256.HashData(Encoding.UTF8.GetBytes(oldSecret));
            byte[] signing = RandomNumberGenerator.GetBytes(32);
            InvoiceMcpOAuthTokenService target = Authority(ReconcileIssuer, signing, group, group2);
            OAuthTransactionDomain Domain() => new(Repository(service, table), clock);
            InvoiceMcpOAuthTokenService Authority(string issuer, byte[] key, params Guid[] groups)
                => new(issuer, issuer + "/mcp", key, 300, clock, groups);
            OAuthAuthorizationCodeFlow worker = new(Domain(), ReconcileResource,
            [
                Registration(ReconcileMain, digest, ReconcileRead + " " + InvoiceMcpScopePolicy.Directory),
                Registration(ReconcileOther, digest, ReconcileRead),
            ], 10);
            var inventory = new OAuthRefreshFamilyTableInventory(new Factory(service), table);
            TableClient raw = service.GetTableClient(table);

            async Task<(string Token, StorageKey Key)> Create(string client = ReconcileMain, string scope = ReconcileRead,
                Guid? tenant = null, InvoiceMcpOAuthTokenService? authority = null, string callback = ReconcileCallback,
                byte[]? clientDigest = null)
            {
                InvoiceMcpOAuthTokenService selected = authority ?? target;
                byte[] proof = clientDigest ?? digest;
                string token = await Domain().StartRefreshAsync(new OAuthRedeemedCode(client, selected.Resource,
                    new OAuthBusinessGrant(user, user, tenant ?? group, scope)), callback, selected, proof, default);
                StorageKey row = OAuthTransaction.FindRefreshKey(token, client, proof, selected, out _)!.Value;
                return (token, row);
            }
            async Task<TableEntity> Read(StorageKey row)
                => (await raw.GetEntityAsync<TableEntity>(row.PartitionKey, row.RowKey)).Value;
            async Task RemoveBinding(StorageKey row)
            {
                TableEntity value = await Read(row);
                JsonObject data = JsonNode.Parse(value.GetString(nameof(OAuthTransaction.TransactionData))!)!.AsObject();
                Assert.IsTrue(data.Remove("bindingFingerprint"));
                value[nameof(OAuthTransaction.TransactionData)] = data.ToJsonString();
                await raw.UpdateEntityAsync(value, value.ETag, TableUpdateMode.Replace);
            }

            var healthy = await Create();
            var unrelated = await Create(client: ReconcileOther, tenant: group2);
            var unknownLegacy = await Create();
            await RemoveBinding(unknownLegacy.Key);
            (string Token, StorageKey Key)[] incompatible =
            [
                await Create(scope: ReconcileRead + " " + InvoiceMcpScopePolicy.Draft),
                await Create(client: "retired-client"),
                await Create(callback: ReconcileCallback + "/retired"),
                await Create(authority: Authority("https://retired.example.invalid", signing, group)),
                await Create(tenant: oldGroup, authority: Authority(ReconcileIssuer, signing, oldGroup)),
                await Create(clientDigest: oldDigest),
                await Create(authority: Authority(ReconcileIssuer, RandomNumberGenerator.GetBytes(32), group)),
                await Create(scope: ReconcileRead + " invoicing.mcp.customers"),
            ];
            await RemoveBinding(incompatible[^1].Key);

            var expired = await Create();
            TableEntity expiredRow = await Read(expired.Key);
            expiredRow[nameof(OAuthTransaction.ExpiresAt)] = clock.GetUtcNow().AddMinutes(-1);
            await raw.UpdateEntityAsync(expiredRow, expiredRow.ETag, TableUpdateMode.Replace);
            OAuthLoginTicket pending = await Domain().CreateAsync(new OAuthAuthorizationRequest(ReconcileMain, ReconcileCallback,
                ReconcileResource, ReconcileRead, "synthetic-state", ComputeS256Challenge(new string('x', 43))), default);
            StorageKey pendingKey = OAuthTransaction.Key(pending.Transaction);

            StorageKey[] protectedKeys = [healthy.Key, unrelated.Key, unknownLegacy.Key, expired.Key, pendingKey];
            var protectedBefore = new Dictionary<StorageKey, string>();
            foreach (StorageKey row in protectedKeys)
                protectedBefore.Add(row, (await Read(row)).ETag.ToString());
            var before = new Dictionary<StorageKey, string>();
            foreach (var invalid in incompatible)
                before.Add(invalid.Key, (await Read(invalid.Key)).ETag.ToString());

            OAuthRefreshReconciliationReport inspection = await worker.ReconcileRefreshFamiliesAsync(inventory, target, false, default);
            Assert.AreEqual(new OAuthRefreshReconciliationReport(11, 2, 1, 8, 0, 0, 0,
                OAuthReconciliationFailure.None, true), inspection);
            foreach (var initial in protectedBefore.Concat(before))
                Assert.AreEqual(initial.Value, (await Read(initial.Key)).ETag.ToString());

            OAuthRefreshReconciliationReport applied = await worker.ReconcileRefreshFamiliesAsync(inventory, target, true, default);
            Assert.AreEqual(inspection with { Revoked = 8 }, applied);
            foreach (var initial in protectedBefore)
                Assert.AreEqual(initial.Value, (await Read(initial.Key)).ETag.ToString());
            var revokedEtags = new Dictionary<StorageKey, string>();
            foreach (var invalid in incompatible)
            {
                TableEntity row = await Read(invalid.Key);
                Assert.AreNotEqual(before[invalid.Key], row.ETag.ToString());
                Assert.AreEqual(DateTimeOffset.UnixEpoch, row.GetDateTimeOffset(nameof(OAuthTransaction.ExpiresAt)));
                Assert.AreEqual("{}", row.GetString(nameof(OAuthTransaction.TransactionData)));
                revokedEtags.Add(invalid.Key, row.ETag.ToString());
            }

            OAuthRefreshReconciliationReport repeated = await worker.ReconcileRefreshFamiliesAsync(inventory, target, true, default);
            Assert.AreEqual(new OAuthRefreshReconciliationReport(3, 2, 1, 0, 0, 0, 0,
                OAuthReconciliationFailure.None, true), repeated);
            foreach (var initial in revokedEtags)
                Assert.AreEqual(initial.Value, (await Read(initial.Key)).ETag.ToString());

            Mock<IBillerRegistration> registration = new(MockBehavior.Strict);
            registration.Setup(service => service.CheckAsync(new BillerAccount(group, user), It.IsAny<CancellationToken>()))
                .ReturnsAsync(RegistrationStatus.Active);
            registration.Setup(service => service.CheckAsync(new BillerAccount(group2, user), It.IsAny<CancellationToken>()))
                .ReturnsAsync(RegistrationStatus.Active);
            foreach (var entry in new[] { (Token: healthy.Token, Client: ReconcileMain), (Token: unrelated.Token, Client: ReconcileOther), (Token: unknownLegacy.Token, Client: ReconcileMain) })
            {
                OAuthTokenResult renewed = await worker.RefreshAsync(entry.Client, secret, entry.Token, ReconcileResource, null,
                    target, registration.Object, default);
                Assert.IsNotNull(renewed.Token?.RefreshToken);
                Assert.AreEqual(ReconcileRead, renewed.Token.Scope);
            }
            // An exact successful renewal records the missing legacy binding without broadening consent.
            OAuthRefreshReconciliationReport afterRenewal = await worker.ReconcileRefreshFamiliesAsync(inventory, target, false, default);
            Assert.AreEqual(new OAuthRefreshReconciliationReport(3, 3, 0, 0, 0, 0, 0,
                OAuthReconciliationFailure.None, true), afterRenewal);
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }

    [TestMethod]
    public async Task Reconciliation_reloads_and_revokes_the_successor_of_a_concurrently_rotated_incompatible_family()
    {
        var service = LocalStore();
        string table = "ReconcileRace" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            TestClock clock = new();
            Guid group = Guid.NewGuid(), user = Guid.NewGuid();
            string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            InvoiceMcpOAuthTokenService tokens = new(ReconcileIssuer, ReconcileResource,
                RandomNumberGenerator.GetBytes(32), 300, clock, [group]);
            string removedScope = ReconcileRead + " " + InvoiceMcpScopePolicy.Draft;
            IRepository<OAuthTransaction> real = Repository(service, table);
            OAuthTransactionDomain original = new(real, clock);
            OAuthAuthorizationCodeFlow old = new(original, ReconcileResource,
                [Registration(ReconcileMain, digest, removedScope)], 10);
            string first = await original.StartRefreshAsync(new OAuthRedeemedCode(ReconcileMain, ReconcileResource,
                new OAuthBusinessGrant(user, user, group, removedScope)), ReconcileCallback, tokens, digest, default);
            Mock<IBillerRegistration> registration = new(MockBehavior.Strict);
            registration.Setup(r => r.CheckAsync(new BillerAccount(group, user), It.IsAny<CancellationToken>()))
                .ReturnsAsync(RegistrationStatus.Active);
            Mock<IRepository<OAuthTransaction>> racing = new(MockBehavior.Strict);
            racing.Setup(r => r.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
                .Returns((string partition, string row, IList<string>? fields, CancellationToken cancellation) =>
                    real.RetrieveAsync(partition, row, fields, cancellation));
            int writes = 0;
            string? successor = null;
            racing.Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), true, false, It.IsAny<CancellationToken>()))
                .Returns(async (IEnumerable<OAuthTransaction> rows, bool condition, bool merge, CancellationToken cancellation) =>
                {
                    if (++writes == 1)
                    {
                        OAuthTokenResult rotated = await old.RefreshAsync(ReconcileMain, secret, first, ReconcileResource, null,
                            tokens, registration.Object, cancellation);
                        successor = rotated.Token?.RefreshToken;
                        Assert.IsNotNull(successor);
                    }
                    return await real.UpdateAsync(rows, condition, merge, cancellation);
                });
            OAuthAuthorizationCodeFlow current = new(new OAuthTransactionDomain(racing.Object, clock),
                ReconcileResource, [Registration(ReconcileMain, digest, ReconcileRead)], 10);
            OAuthRefreshReconciliationReport report = await current.ReconcileRefreshFamiliesAsync(
                new OAuthRefreshFamilyTableInventory(new Factory(service), table), tokens, true, default);
            Assert.AreEqual(new OAuthRefreshReconciliationReport(1, 0, 0, 1, 1, 0, 0,
                OAuthReconciliationFailure.None, true), report);
            Assert.AreEqual(2, writes);
            Assert.AreEqual("invalid_grant", (await old.RefreshAsync(ReconcileMain, secret, successor!,
                ReconcileResource, null, tokens, registration.Object, default)).Error);
            registration.Verify(r => r.CheckAsync(new BillerAccount(group, user), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }

    [TestMethod]
    public async Task Reconciliation_reports_a_failed_conditional_family_and_a_retry_completes_it()
    {
        var service = LocalStore();
        string table = "ReconcileRetry" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            TestClock clock = new();
            Guid group = Guid.NewGuid(), user = Guid.NewGuid();
            byte[] digest = RandomNumberGenerator.GetBytes(32);
            InvoiceMcpOAuthTokenService tokens = new(ReconcileIssuer, ReconcileResource,
                RandomNumberGenerator.GetBytes(32), 300, clock, [group]);
            IRepository<OAuthTransaction> real = Repository(service, table);
            OAuthTransactionDomain original = new(real, clock);
            string token = await original.StartRefreshAsync(new OAuthRedeemedCode(ReconcileMain, ReconcileResource,
                new OAuthBusinessGrant(user, user, group, ReconcileRead + " " + InvoiceMcpScopePolicy.Draft)),
                ReconcileCallback, tokens, digest, default);
            StorageKey family = OAuthTransaction.FindRefreshKey(token, ReconcileMain, digest, tokens, out _)!.Value;
            OAuthTransaction? before = await real.RetrieveAsync(family.PartitionKey, family.RowKey);
            Assert.IsNotNull(before);

            Mock<IRepository<OAuthTransaction>> busy = new(MockBehavior.Strict);
            busy.Setup(r => r.RetrieveAsync(family.PartitionKey, family.RowKey, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(before);
            busy.Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), true, false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.StaleVersion, RepositoryWriteOutcome.NotCommitted));
            OAuthClientRegistration[] clients = [Registration(ReconcileMain, digest, ReconcileRead)];
            OAuthAuthorizationCodeFlow first = new(new OAuthTransactionDomain(busy.Object, clock), ReconcileResource, clients, 10);
            var inventory = new OneFamily(family);
            OAuthRefreshReconciliationReport failed = await first.ReconcileRefreshFamiliesAsync(inventory, tokens, true, default);
            Assert.AreEqual(new OAuthRefreshReconciliationReport(1, 0, 0, 0, 0, 0, 1,
                OAuthReconciliationFailure.StorageUnavailable, true), failed);
            busy.Verify(r => r.UpdateAsync(It.IsAny<IEnumerable<OAuthTransaction>>(), true, false,
                It.IsAny<CancellationToken>()), Times.Exactly(3));
            Assert.AreEqual(before.ETag, (await real.RetrieveAsync(family.PartitionKey, family.RowKey))?.ETag);

            OAuthAuthorizationCodeFlow retry = new(original, ReconcileResource, clients, 10);
            OAuthRefreshReconciliationReport result = await retry.ReconcileRefreshFamiliesAsync(inventory, tokens, true, default);
            Assert.AreEqual(new OAuthRefreshReconciliationReport(1, 0, 0, 1, 1, 0, 0,
                OAuthReconciliationFailure.None, true), result);
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }

    [TestMethod]
    public async Task Reconciliation_never_reads_unrelated_keys_and_reports_inventory_permission_denial()
    {
        Mock<IRepository<OAuthTransaction>> repository = new(MockBehavior.Strict);
        TestClock clock = new();
        Guid group = Guid.NewGuid();
        byte[] digest = RandomNumberGenerator.GetBytes(32);
        InvoiceMcpOAuthTokenService tokens = new(ReconcileIssuer, ReconcileResource,
            RandomNumberGenerator.GetBytes(32), 300, clock, [group]);
        OAuthAuthorizationCodeFlow worker = new(new OAuthTransactionDomain(repository.Object, clock),
            ReconcileResource, [Registration(ReconcileMain, digest, ReconcileRead)], 10);

        OAuthRefreshReconciliationReport unrelated = await worker.ReconcileRefreshFamiliesAsync(
            new OneFamily(new StorageKey("AA", "admission-synthetic")), tokens, true, default);
        Assert.AreEqual(new OAuthRefreshReconciliationReport(1, 0, 0, 0, 0, 0, 1,
            OAuthReconciliationFailure.InvalidFamily, true), unrelated);
        OAuthRefreshReconciliationReport denied = await worker.ReconcileRefreshFamiliesAsync(
            new DeniedInventory(), tokens, true, default);
        Assert.AreEqual(new OAuthRefreshReconciliationReport(0, 0, 0, 0, 0, 0, 1,
            OAuthReconciliationFailure.StoragePermissionDenied, false), denied);
        repository.VerifyNoOtherCalls();
    }

    private sealed class OneFamily(StorageKey family) : IOAuthRefreshFamilyInventory
    {
        public async IAsyncEnumerable<StorageKey> GetActiveFamilyKeysAsync(DateTimeOffset cutoff,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return family;
        }
    }

    private sealed class DeniedInventory : IOAuthRefreshFamilyInventory
    {
        public async IAsyncEnumerable<StorageKey> GetActiveFamilyKeysAsync(DateTimeOffset cutoff,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return await Task.FromException<StorageKey>(new RepositoryFailureException(RepositoryFailureKind.AccessDenied, RepositoryWriteOutcome.NotApplicable));
        }
    }

    private static OAuthClientRegistration Registration(string id, byte[] digest, string scopes)
        => new()
        {
            ClientId = id,
            Type = OAuthClientType.Confidential,
            RedirectUris = [ReconcileCallback],
            AllowedScopes = scopes,
            ClientSecretSha256 = Convert.ToHexString(digest),
        };

    private static IRepository<OAuthTransaction> Repository(TableServiceClient service, string table)
        => new CloudTableRepository<OAuthTransaction>(new Factory(service),
            NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = table };
}
