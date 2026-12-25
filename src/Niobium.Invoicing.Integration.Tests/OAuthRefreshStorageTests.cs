using System.Security.Cryptography;
using System.Text;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class OAuthTransactionStorageTests
{
    [TestMethod]
    public async Task Refresh_rechecks_the_original_client_grant_and_profile_and_detects_replay_across_workers()
    {
        const string issuer = "https://invoicing.example.invalid";
        const string resource = issuer + "/mcp";
        const string callback = "https://client.example.invalid/callback";
        const string clientId = "synthetic-client";
        const string read = "invoicing.mcp.read";
        const string both = read + " invoicing.mcp.draft";
        const string workflow = both + " invoicing.mcp.directory invoicing.mcp.billees invoicing.mcp.issue";
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var clock = new TestClock();
        Guid app = Guid.NewGuid(), user = Guid.NewGuid();
        var account = new BillerAccount(app, user);
        var registration = new Mock<IBillerRegistration>(MockBehavior.Strict);
        RegistrationStatus profile = RegistrationStatus.Active;
        registration.Setup(p => p.CheckAsync(account, It.IsAny<CancellationToken>())).ReturnsAsync(() => profile);
        var service = LocalStore();
        string table = "Refresh" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            OAuthTransactionDomain Domain() => new(new CloudTableRepository<OAuthTransaction>(
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = table }, clock);
            OAuthAuthorizationCodeFlow Worker(string id = clientId, string uri = callback, string scopes = both, string? password = null)
                => new(Domain(), resource, [new OAuthClientRegistration
                {
                    ClientId = id, Type = OAuthClientType.Confidential, RedirectUris = [uri], AllowedScopes = scopes,
                    ClientSecretSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password ?? secret))),
                }], 100);
            InvoiceMcpOAuthTokenService Authority(Guid? group = null, byte[]? signing = null)
                => new(issuer, resource, signing ?? key, 300, clock, [group ?? app]);
            async Task<InvoiceMcpAccessToken> Start(string scopes = read, OAuthAuthorizationCodeFlow? worker = null)
            {
                string verifier = new('x', 43);
                OAuthAuthorizationRequest request = new(clientId, callback, resource, scopes, "state", ComputeS256Challenge(verifier));
                OAuthLoginTicket ticket = await Domain().CreateAsync(request, default);
                var attempt = await Domain().BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default, app);
                string? code = await Domain().AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret,
                    new(user, user, app, scopes), attempt!.Number, default);
                var result = await (worker ?? Worker()).ExchangeAsync(new OAuthCodeRedemption
                {
                    ClientId = clientId, Resource = resource, ClientSecret = secret,
                    Code = code!, RedirectUri = callback, CodeVerifier = verifier,
                }, Authority(), default);
                Assert.IsNotNull(result.Token?.RefreshToken);
                return result.Token;
            }

            Task<OAuthTokenResult> Renew(string token, string? scope = null, OAuthAuthorizationCodeFlow? worker = null,
                InvoiceMcpOAuthTokenService? authority = null, string id = clientId, string? password = null)
                => (worker ?? Worker()).RefreshAsync(id, password ?? secret, token, resource, scope,
                    authority ?? Authority(), registration.Object, default);

            var issued = await Start();
            string first = issued.RefreshToken!;
            await foreach (TableEntity row in service.GetTableClient(table).QueryAsync<TableEntity>())
            {
                string data = row.GetString(nameof(OAuthTransaction.TransactionData))!;
                Assert.IsFalse(data.Contains(first, StringComparison.Ordinal) || data.Contains(secret, StringComparison.Ordinal));
                Assert.IsFalse(data.Contains(first.Split('.')[1], StringComparison.Ordinal));
            }
            clock.Advance(TimeSpan.FromMinutes(6));
            Assert.IsNull(await Authority().AuthenticateAsync(issued.AccessToken));
            Assert.AreEqual("invalid_grant", (await Renew(first, id: "other", worker: Worker(id: "other"))).Error);
            Assert.AreEqual("invalid_grant", (await Renew(first, worker: Worker(password: "new"), password: "new")).Error);
            Assert.AreEqual("invalid_grant", (await Renew(first, authority: Authority(signing: RandomNumberGenerator.GetBytes(32)))).Error);
            Assert.AreEqual("invalid_grant", (await Renew(first[..^1] + (first[^1] == 'A' ? "B" : "A"))).Error);
            Assert.AreEqual("invalid_grant", (await Renew("not-a-token")).Error);
            Assert.AreEqual("invalid_scope", (await Renew(first, both)).Error);
            OAuthAuthorizationCodeFlow expandedClient = Worker(scopes: workflow);
            foreach (string added in new[] { InvoiceMcpScopePolicy.Directory, InvoiceMcpScopePolicy.Billees, InvoiceMcpScopePolicy.Issue })
                Assert.AreEqual("invalid_scope", (await Renew(first, read + " " + added, worker: expandedClient)).Error);
            Assert.AreEqual("invalid_scope", (await Renew(first, "offline_access")).Error);
            Assert.AreEqual("invalid_client", await Worker().RevokeAsync(clientId, "wrong", first, Authority(), default));

            // Recreate a previously authorized wire-1 refresh family using the
            // unchanged private version-3 storage codec and signing algorithm.
            // The replacement server must invalidate the old grant, not silently
            // rename it into the new public permission or need an operator purge.
            byte[] clientDigest = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            string legacy = await Domain().StartRefreshAsync(new OAuthRedeemedCode(clientId, resource,
                new OAuthBusinessGrant(user, user, app, both + " invoicing.mcp.directory invoicing.mcp.customers invoicing.mcp.issue")),
                callback, Authority(), clientDigest, default);
            var legacyKey = OAuthTransaction.FindRefreshKey(legacy, clientId, clientDigest, Authority(), out _)!.Value;
            TableClient raw = service.GetTableClient(table);
            TableEntity before = (await raw.GetEntityAsync<TableEntity>(legacyKey.PartitionKey, legacyKey.RowKey)).Value;
            Assert.IsTrue(before.GetString(nameof(OAuthTransaction.TransactionData))!.Contains("invoicing.mcp.customers", StringComparison.Ordinal));
            Assert.AreEqual("invalid_grant", (await Renew(legacy, worker: expandedClient)).Error);
            Assert.AreEqual("invalid_grant", (await Renew(legacy, worker: expandedClient)).Error);
            TableEntity revoked = (await raw.GetEntityAsync<TableEntity>(legacyKey.PartitionKey, legacyKey.RowKey)).Value;
            Assert.AreNotEqual(before.ETag, revoked.ETag);
            Assert.AreEqual(DateTimeOffset.UnixEpoch, revoked.GetDateTimeOffset(nameof(OAuthTransaction.ExpiresAt)));
            Assert.AreEqual("{}", revoked.GetString(nameof(OAuthTransaction.TransactionData)));
            registration.VerifyNoOtherCalls();

            profile = RegistrationStatus.Unavailable;
            Assert.AreEqual("temporarily_unavailable", (await Renew(first)).Error);
            profile = RegistrationStatus.Active;
            // A new release permits additional scopes but retains exactly the old consent.
            var renewal = (await Renew(first, worker: expandedClient)).Token;
            Assert.IsNotNull(renewal?.RefreshToken);
            Assert.IsNotNull(await Authority().AuthenticateAsync(renewal.AccessToken));
            Assert.AreEqual(read, renewal.Scope);
            var third = (await Renew(renewal.RefreshToken)).Token;
            Assert.IsNotNull(third?.RefreshToken);
            Assert.AreEqual("invalid_grant", (await Renew(first)).Error);
            Assert.AreEqual("invalid_grant", (await Renew(third.RefreshToken)).Error);

            string shared = (await Start()).RefreshToken!;
            var competing = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Renew(shared)));
            Assert.AreEqual(1, competing.Count(r => r.Token != null));
            string winner = competing.Single(r => r.Token != null).Token!.RefreshToken!;
            Assert.AreEqual("invalid_grant", (await Renew(winner)).Error);

            string removed = (await Start()).RefreshToken!;
            profile = RegistrationStatus.Missing;
            Assert.AreEqual("invalid_grant", (await Renew(removed)).Error);
            profile = RegistrationStatus.Active;
            Assert.AreEqual("invalid_grant", (await Renew(removed)).Error);
            Assert.AreEqual("invalid_grant", (await Renew((await Start()).RefreshToken!, authority: Authority(Guid.NewGuid()))).Error);
            Assert.AreEqual("invalid_grant", (await Renew((await Start()).RefreshToken!, worker: Worker(uri: callback + "/"))).Error);
            Assert.AreEqual("invalid_grant", (await Renew((await Start(both)).RefreshToken!, worker: Worker(scopes: read))).Error);

            string allowedIssue = read + " " + InvoiceMcpScopePolicy.Issue;
            var scoped = await Start(allowedIssue, expandedClient);
            var scopedRenewed = (await Renew(scoped.RefreshToken!, worker: expandedClient)).Token;
            Assert.IsNotNull(scopedRenewed?.RefreshToken);
            Assert.AreEqual(allowedIssue, scopedRenewed.Scope);
            Assert.AreEqual("invalid_grant", (await Renew(scopedRenewed.RefreshToken)).Error);

            string idle = (await Start()).RefreshToken!;
            var session = await Start(both);
            for (int i = 0; i < 4; i++)
            {
                clock.Advance(TimeSpan.FromDays(22));
                var next = (await Renew(session.RefreshToken!, i == 0 ? read : null)).Token;
                Assert.IsNotNull(next);
                Assert.AreEqual(i == 0 ? read : both, next.Scope);
                session = next;
                if (i == 1)
                    Assert.AreEqual("invalid_grant", (await Renew(idle)).Error);
            }
            clock.Advance(TimeSpan.FromDays(2));
            Assert.AreEqual("invalid_grant", (await Renew(session.RefreshToken!)).Error);
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }
}
