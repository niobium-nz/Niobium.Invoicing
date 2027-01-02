using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed partial class OAuthTransactionStorageTests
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
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
            {
                TableName = tableName
            }, TimeProvider.System);
            OAuthTransactionDomain domain = NewWorker();
            string verifier = new('x', 43);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", ComputeS256Challenge(verifier));
            OAuthLoginTicket ticket = await domain.CreateAsync(request, default);
            var attempt = await domain.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default);
            Assert.IsNotNull(attempt);
            OAuthBusinessGrant expected = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), request.Scope);
            string? code = await domain.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, expected, attempt.Number, default);
            Assert.IsNotNull(code);
            OAuthRedeemedCode?[] results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
                NewWorker().RedeemAsync(code, request.ClientId, request.RedirectUri, request.Resource, verifier, default)));
            Assert.AreEqual(1, results.Count(result => result != null));
            OAuthRedeemedCode? redemption = results.Single(result => result != null);
            Assert.IsNotNull(redemption);
            Assert.AreEqual(expected, redemption.Grant);
            Assert.AreEqual(request.ClientId, redemption.ClientId);
            Assert.AreEqual(request.Resource, redemption.Resource);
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
    public async Task Superseded_email_attempts_cannot_bind_delivery_register_or_complete_login()
    {
        TableServiceClient service = LocalStore();
        string table = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            var clock = new TestClock();
            OAuthTransactionDomain Worker() => new(new CloudTableRepository<OAuthTransaction>(
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
            {
                TableName = table
            }, clock);
            var first = Worker();
            var second = Worker();
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "state", ComputeS256Challenge(new string('z', 43)));
            OAuthLoginTicket ticket = await first.CreateAsync(request, default);
            string transaction = ticket.Transaction, secret = ticket.BrowserSecret;
            Guid app = Guid.NewGuid(), user = Guid.NewGuid();
            const string email = "owner@example.invalid";
            OAuthBusinessGrant grant = new(user, user, app, request.Scope);
            Task<OAuthLoginAttempt?> Begin(OAuthTransactionDomain worker, OAuthLoginAction action) =>
                worker.BeginLoginAttemptAsync(transaction, secret, ticket.Csrf, default, app, action);

            var slow = await Begin(first, OAuthLoginAction.RequestEmail);
            var fast = await Begin(second, OAuthLoginAction.RequestEmail);
            Assert.IsNotNull(slow);
            Assert.IsNotNull(fast);
            bool staleBind = await first.BindEmailAsync(transaction, secret, app, email, slow.Number, default);
            Assert.IsFalse(staleBind);
            bool bound = await second.BindEmailAsync(transaction, secret, app, email, fast.Number, default);
            Assert.IsTrue(bound);

            var verification = await Begin(first, OAuthLoginAction.VerifyEmail);
            Assert.IsNotNull(verification);
            Assert.IsTrue(await first.HasBoundEmailAsync(transaction, secret, app, email, verification.Number, default));
            Assert.IsFalse(await first.HasBoundEmailAsync(transaction, secret, app, "different@example.invalid", verification.Number, default));
            Assert.IsFalse(await first.HasBoundEmailAsync(transaction, secret, Guid.NewGuid(), email, verification.Number, default));
            Assert.IsFalse(await first.HasBoundEmailAsync(transaction, new string('a',43), app, email, verification.Number, default));
            var newer = await Begin(second, OAuthLoginAction.RequestEmail);
            Assert.IsNotNull(newer);
            Assert.IsFalse(await second.HasBoundEmailAsync(transaction, secret, app, email, newer.Number, default));
            bound = await second.BindEmailAsync(transaction, secret, app, email, newer.Number, default);
            Assert.IsTrue(bound);
            Assert.IsFalse(await first.HasBoundEmailAsync(transaction, secret, app, email, verification.Number, default));
            bool staleRegistration = await first.RequireRegistrationAsync(transaction, secret, grant, verification.Number, default);
            Assert.IsFalse(staleRegistration);
            Assert.IsNull(await first.AuthorizeAsync(transaction, secret, grant, verification.Number, default));

            // A rejected send cannot consume the last verification slot.
            Assert.IsNull(await Begin(first, OAuthLoginAction.RequestEmail));
            var last = await Begin(second, OAuthLoginAction.VerifyEmail);
            Assert.IsNotNull(last);
            Assert.AreEqual(5, last.Number);
            Assert.IsTrue(await second.HasBoundEmailAsync(transaction, secret, app, email, last.Number, default));
            Assert.IsNotNull(await second.AuthorizeAsync(transaction, secret, grant, last.Number, default));
            StorageKey key = OAuthTransaction.Key(transaction);
            TableEntity storedRow = (await service.GetTableClient(table).GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            using JsonDocument payload = JsonDocument.Parse(storedRow.GetString(nameof(OAuthTransaction.TransactionData))!);
            Assert.IsFalse(payload.RootElement.GetProperty("typedEmailDeliveryAccepted").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null,payload.RootElement.GetProperty("typedEmailDigest").ValueKind);
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }

    [TestMethod]
    [DataRow("legacy")]
    [DataRow("admission")]
    [DataRow("refresh")]
    [DataRow("cimd")]
    [DataRow("mixed")]
    [DataRow("missing")]
    [DataRow("partial")]
    [DataRow("false-with-digest")]
    [DataRow("duplicate")]
    [DataRow("request-duplicate-redirect")]
    [DataRow("request-duplicate-challenge")]
    [DataRow("request-unknown")]
    [DataRow("request-missing")]
    [DataRow("request-case-variant")]
    [DataRow("pending-grant")]
    [DataRow("pending-code")]
    [DataRow("quoted-attempts")]
    [DataRow("quoted-state")]
    [DataRow("fractional-attempts")]
    [DataRow("non-https-redirect")]
    [DataRow("redirect-userinfo")]
    [DataRow("redirect-fragment")]
    [DataRow("non-https-resource")]
    [DataRow("resource-fragment")]
    [DataRow("unknown-scope")]
    [DataRow("missing-read-scope")]
    public async Task Old_or_ambiguous_browser_rows_refuse_all_login_transitions_without_mutation(string shape)
    {
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        TableClient table = service.GetTableClient(tableName);
        await service.CreateTableAsync(tableName);
        try
        {
            OAuthTransactionDomain domain = new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = tableName }, TimeProvider.System);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", ComputeS256Challenge(new string('z',43)));
            OAuthLoginTicket ticket = await domain.CreateAsync(request, default);
            Guid app = Guid.NewGuid(), user = Guid.NewGuid();
            const string email = "owner@example.invalid";
            var attempt = await domain.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default, app, OAuthLoginAction.RequestEmail);
            Assert.IsNotNull(attempt);
            Assert.IsTrue(await domain.BindEmailAsync(ticket.Transaction, ticket.BrowserSecret, app, email, attempt.Number, default));
            StorageKey key = OAuthTransaction.Key(ticket.Transaction);
            TableEntity row = (await table.GetEntityAsync<TableEntity>(key.PartitionKey, key.RowKey)).Value;
            Assert.AreEqual(5,row.GetInt32(nameof(OAuthTransaction.Version)).GetValueOrDefault());
            var payload = System.Text.Json.Nodes.JsonNode.Parse(row.GetString(nameof(OAuthTransaction.TransactionData))!)!.AsObject();
            Assert.IsTrue(payload["typedEmailDeliveryAccepted"]!.GetValue<bool>());
            Assert.IsNotNull(payload["typedEmailDigest"]);
            Assert.IsNull(payload["emailChallenge"]);
            Assert.IsFalse(payload.ToJsonString().Contains(email, StringComparison.Ordinal));
            Assert.IsFalse(payload.ToJsonString().Contains(ticket.BrowserSecret, StringComparison.Ordinal));
            switch (shape)
            {
                case "legacy":
                    row[nameof(OAuthTransaction.Version)] = 1;
                    payload.Remove("typedEmailDeliveryAccepted");
                    payload.Remove("typedEmailDigest");
                    payload["emailChallenge"] = Guid.NewGuid().ToString("D");
                    payload["emailDigest"] = new string('a',43);
                    break;
                case "admission": row[nameof(OAuthTransaction.Version)] = 2; break;
                case "refresh": row[nameof(OAuthTransaction.Version)] = 3; break;
                case "cimd": row[nameof(OAuthTransaction.Version)] = 4; break;
                case "mixed": payload["emailChallenge"] = Guid.NewGuid().ToString("D"); break;
                case "missing": payload.Remove("typedEmailDeliveryAccepted"); break;
                case "partial": payload["typedEmailDigest"] = null; break;
                case "false-with-digest": payload["typedEmailDeliveryAccepted"] = false; break;
                case "request-unknown": payload["request"]!.AsObject()["unknown"] = true; break;
                case "request-missing": payload["request"]!.AsObject().Remove("redirectUri"); break;
                case "request-case-variant":
                    var requestFields = payload["request"]!.AsObject();
                    requestFields["RedirectUri"] = requestFields["redirectUri"]!.DeepClone();
                    requestFields.Remove("redirectUri");
                    break;
                case "pending-grant":
                    payload["grant"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["subject"] = user.ToString(), ["biller"] = user.ToString(),
                        ["managementGroup"] = app.ToString(), ["scope"] = request.Scope,
                    };
                    break;
                case "pending-code": payload["codeDigest"] = ComputeS256Challenge(new string('x',43)); break;
                case "quoted-attempts": payload["attempts"] = "1"; break;
                case "quoted-state": payload["state"] = "0"; break;
                case "fractional-attempts": payload["attempts"] = 1.5; break;
                case "non-https-redirect": payload["request"]!.AsObject()["redirectUri"] = "http://client.example.invalid/callback"; break;
                case "redirect-userinfo": payload["request"]!.AsObject()["redirectUri"] = "https://fictional@client.example.invalid/callback"; break;
                case "redirect-fragment": payload["request"]!.AsObject()["redirectUri"] = "https://client.example.invalid/callback#fragment"; break;
                case "non-https-resource": payload["request"]!.AsObject()["resource"] = "http://invoicing.example.invalid/mcp"; break;
                case "resource-fragment": payload["request"]!.AsObject()["resource"] = "https://invoicing.example.invalid/mcp#fragment"; break;
                case "unknown-scope": payload["request"]!.AsObject()["scope"] = "invoicing.mcp.read fictional"; break;
                case "missing-read-scope": payload["request"]!.AsObject()["scope"] = "invoicing.mcp.draft"; break;
            }
            string data = payload.ToJsonString();
            if (shape == "duplicate")
                data = data[..^1] + ",\"typedEmailDeliveryAccepted\":true}";
            if (shape == "request-duplicate-redirect")
                data = data.Replace("\"redirectUri\":", "\"redirectUri\":\"https://other.example.invalid/callback\",\"redirectUri\":", StringComparison.Ordinal);
            if (shape == "request-duplicate-challenge")
                data = data.Replace("\"codeChallenge\":", "\"codeChallenge\":\"" + ComputeS256Challenge(new string('x',43)) + "\",\"codeChallenge\":", StringComparison.Ordinal);
            row[nameof(OAuthTransaction.TransactionData)] = data;
            await table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace);
            TableEntity before = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            foreach (OAuthLoginAction action in Enum.GetValues<OAuthLoginAction>())
                Assert.IsNull(await domain.BeginLoginAttemptAsync(ticket.Transaction,ticket.BrowserSecret,ticket.Csrf,default,app,action));
            Assert.IsFalse(await domain.BindEmailAsync(ticket.Transaction,ticket.BrowserSecret,app,email,attempt.Number,default));
            Assert.IsFalse(await domain.HasBoundEmailAsync(ticket.Transaction,ticket.BrowserSecret,app,email,attempt.Number,default));
            OAuthBusinessGrant grant = new(user,user,app,request.Scope);
            Assert.IsFalse(await domain.RequireRegistrationAsync(ticket.Transaction,ticket.BrowserSecret,grant,attempt.Number,default));
            Assert.IsNull(await domain.AuthorizeAsync(ticket.Transaction,ticket.BrowserSecret,grant,attempt.Number,default));
            TableEntity after = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            Assert.AreEqual(before.ETag, after.ETag);
            Assert.AreEqual(before.GetString(nameof(OAuthTransaction.TransactionData)), after.GetString(nameof(OAuthTransaction.TransactionData)));
        }
        finally
        {
            await service.DeleteTableAsync(tableName);
        }
    }

    [TestMethod]
    [DataRow("duplicate")]
    [DataRow("unknown")]
    [DataRow("missing")]
    [DataRow("case-variant")]
    [DataRow("wrong-group")]
    [DataRow("code-present")]
    [DataRow("typed-marker-present")]
    public async Task Ambiguous_nonnull_registration_grants_cannot_advance_or_mutate(string shape)
    {
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        TableClient table = service.GetTableClient(tableName);
        await service.CreateTableAsync(tableName);
        try
        {
            OAuthTransactionDomain domain = new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = tableName }, TimeProvider.System);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", ComputeS256Challenge(new string('z',43)));
            OAuthLoginTicket ticket = await domain.CreateAsync(request, default);
            Guid app = Guid.NewGuid(), user = Guid.NewGuid();
            var attempt = await domain.BeginLoginAttemptAsync(ticket.Transaction,ticket.BrowserSecret,ticket.Csrf,default,app,OAuthLoginAction.RequestEmail);
            Assert.IsNotNull(attempt);
            Assert.IsTrue(await domain.BindEmailAsync(ticket.Transaction,ticket.BrowserSecret,app,"owner@example.invalid",attempt.Number,default));
            var verify = await domain.BeginLoginAttemptAsync(ticket.Transaction,ticket.BrowserSecret,ticket.Csrf,default,app,OAuthLoginAction.VerifyEmail);
            Assert.IsNotNull(verify);
            OAuthBusinessGrant grant = new(user,user,app,request.Scope);
            Assert.IsTrue(await domain.RequireRegistrationAsync(ticket.Transaction,ticket.BrowserSecret,grant,verify.Number,default));
            StorageKey key = OAuthTransaction.Key(ticket.Transaction);
            TableEntity row = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            var payload = System.Text.Json.Nodes.JsonNode.Parse(row.GetString(nameof(OAuthTransaction.TransactionData))!)!.AsObject();
            Assert.IsFalse(payload["typedEmailDeliveryAccepted"]!.GetValue<bool>());
            Assert.IsNull(payload["typedEmailDigest"]);
            Assert.IsNull(payload["emailChallenge"]);
            Assert.IsNull(payload["emailDigest"]);
            var grantFields = payload["grant"]!.AsObject();
            switch (shape)
            {
                case "unknown": grantFields["unknown"] = true; break;
                case "missing": grantFields.Remove("biller"); break;
                case "case-variant":
                    grantFields["Subject"] = grantFields["subject"]!.DeepClone();
                    grantFields.Remove("subject");
                    break;
                case "wrong-group": grantFields["managementGroup"] = Guid.NewGuid().ToString("D"); break;
                case "code-present": payload["codeDigest"] = ComputeS256Challenge(new string('x',43)); break;
                case "typed-marker-present":
                    payload["typedEmailDeliveryAccepted"] = true;
                    payload["typedEmailDigest"] = ComputeS256Challenge(new string('x',43));
                    break;
            }
            string data = payload.ToJsonString();
            if (shape == "duplicate")
                data = data.Replace("\"subject\":", "\"subject\":\"" + Guid.NewGuid().ToString("D") + "\",\"subject\":", StringComparison.Ordinal);
            row[nameof(OAuthTransaction.TransactionData)] = data;
            await table.UpdateEntityAsync(row,row.ETag,TableUpdateMode.Replace);
            TableEntity before = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            foreach (RegistrationAction action in Enum.GetValues<RegistrationAction>())
                Assert.IsNull(await domain.RegistrationAsync(ticket.Transaction,ticket.BrowserSecret,ticket.Csrf,action,default));
            Assert.IsNull(await domain.AuthorizeAsync(ticket.Transaction,ticket.BrowserSecret,grant,verify.Number,default));
            TableEntity after = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
            Assert.AreEqual(before.ETag,after.ETag);
            Assert.AreEqual(before.GetString(nameof(OAuthTransaction.TransactionData)),after.GetString(nameof(OAuthTransaction.TransactionData)));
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
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
            {
                TableName = tableName
            }, clock);
            OAuthTransactionDomain first = NewWorker(), second = NewWorker();
            string verifier = new('z', 43);
            OAuthAuthorizationRequest request = new("synthetic-client", "https://client.example.invalid/callback",
                "https://invoicing.example.invalid/mcp", "invoicing.mcp.read", "synthetic-state", ComputeS256Challenge(verifier));
            OAuthBusinessGrant grant = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), request.Scope);
            OAuthLoginTicket ticket = await first.CreateAsync(request, default);
            Assert.AreEqual(request, await second.ReadPendingAsync(ticket.Transaction, ticket.BrowserSecret, default));
            Assert.IsNull(await second.BeginLoginAttemptAsync(ticket.Transaction, new string('r', 43), ticket.Csrf, default));
            Assert.IsNull(await second.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, grant, 1, default));
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.IsNull(await second.ReadPendingAsync(ticket.Transaction, ticket.BrowserSecret, default));
            Assert.IsNull(await second.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default));

            ticket = await first.CreateAsync(request, default);
            var attempt = await second.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default);
            Assert.IsNotNull(attempt);
            string? code = await first.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, grant, attempt.Number, default);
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

    [TestMethod]
    public async Task Static_clients_share_an_admission_limit_across_workers_until_the_next_window()
    {
        const string resource = "https://invoicing.example.invalid/mcp";
        const string callback = "https://client.example.invalid/callback";
        const string scope = "invoicing.mcp.read";
        string challenge = ComputeS256Challenge(new string('q', 43));
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            TestClock clock = new();
            OAuthAuthorizationCodeFlow NewWorker()
            {
                OAuthTransactionDomain transactions = new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                    NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
                {
                    TableName = tableName,
                }, clock);
                return new(transactions, resource, new[] { "first-client", "second-client" }.Select(client => new OAuthClientRegistration
                {
                    ClientId = client,
                    Type = OAuthClientType.Public,
                    RedirectUris = [callback],
                    AllowedScopes = scope,
                }), maximumStartsPerMinute: 1);
            }

            OAuthAuthorizationRequest request = new("first-client", callback, resource, scope, "synthetic-state", challenge);
            OAuthAuthorizationResult[] starts = await Task.WhenAll(Enumerable.Range(0, 12)
                .Select(_ => NewWorker().BeginAsync(request, "code", "S256", default)));
            Assert.AreEqual(1, starts.Count(start => start.Ticket != null));
            Assert.AreEqual(11, starts.Count(start => start.Error == "temporarily_unavailable" && start.MayRedirect));
            int rows = 0;
            await foreach (TableEntity _ in service.GetTableClient(tableName).QueryAsync<TableEntity>())
                rows++;
            Assert.AreEqual(2, rows);

            OAuthAuthorizationResult other = await NewWorker().BeginAsync(request with
            {
                ClientId = "second-client",
            }, "code", "S256", default);
            Assert.IsNotNull(other.Ticket);
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.IsNotNull((await NewWorker().BeginAsync(request, "code", "S256", default)).Ticket);
        }
        finally
        {
            await service.DeleteTableAsync(tableName);
        }
    }

    [TestMethod]
    [DataRow("none")]
    [DataRow("client_secret_post")]
    [DataRow("client_secret_basic")]
    public async Task Static_client_policy_checks_the_authorization_request_and_authenticates_code_redemption(string authentication)
    {
        const string resource = "https://invoicing.example.invalid/mcp";
        const string callback = "https://client.example.invalid/callback?tenant=synthetic";
        const string read = "invoicing.mcp.read";
        string verifier = new('a', 43);
        bool confidential = authentication != "none";
        string? secret = confidential ? "synthetic password:+" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : null;
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            OAuthTransactionDomain domain = new(new CloudTableRepository<OAuthTransaction>(
                new Factory(service), NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
            {
                TableName = tableName
            },
                TimeProvider.System);
            OAuthAuthorizationCodeFlow flow = new(domain, resource,
            [
                new OAuthClientRegistration
                {
                    ClientId = "registered-client",
                    Type = confidential ? OAuthClientType.Confidential : OAuthClientType.Public,
                    RedirectUris = [callback],
                    AllowedScopes = read,
                    ClientSecretSha256 = secret == null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))),
                },
            ], maximumStartsPerMinute: 10);
            OAuthAuthorizationRequest request = new("registered-client", callback, resource, read, "synthetic-state",
                ComputeS256Challenge(verifier));
            Assert.IsFalse((await flow.BeginAsync(request with
            {
                ClientId = "unregistered",
            }, "code", "S256", default)).MayRedirect);
            Assert.IsFalse((await flow.BeginAsync(request with
            {
                RedirectUri = callback + "/",
            }, "code", "S256", default)).MayRedirect);
            Assert.AreEqual("invalid_target", (await flow.BeginAsync(request with
            {
                Resource = resource + "/",
            }, "code", "S256", default)).Error);
            Assert.AreEqual("invalid_scope", (await flow.BeginAsync(request with
            {
                Scope = read + " invoicing.mcp.draft",
            }, "code", "S256", default)).Error);
            foreach (string scope in new[] { InvoiceMcpScopePolicy.Directory, InvoiceMcpScopePolicy.Billees, InvoiceMcpScopePolicy.Issue })
            {
                Assert.AreEqual("invalid_scope", (await flow.BeginAsync(request with
                {
                    Scope = read + " " + scope,
                }, "code", "S256", default)).Error);
            }
            Assert.AreEqual("invalid_request", (await flow.BeginAsync(request, "code", "plain", default)).Error);
            Assert.AreEqual("invalid_request", (await flow.BeginAsync(request, null, "S256", default)).Error);
            Assert.AreEqual("unsupported_response_type", (await flow.BeginAsync(request, "token", "S256", default)).Error);
            Assert.AreEqual("invalid_request", (await flow.BeginAsync(request with
            {
                CodeChallenge = new string('a', 42) + "B",
            }, "code", "S256", default)).Error);
            await foreach (TableEntity _ in service.GetTableClient(tableName).QueryAsync<TableEntity>())
                Assert.Fail("An invalid request must leave no login transaction.");

            OAuthLoginTicket? ticket = (await flow.BeginAsync(request, "code", "S256", default)).Ticket;
            Assert.IsNotNull(ticket);
            var attempt = await domain.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default);
            Assert.IsNotNull(attempt);
            Assert.AreEqual(request, attempt.Request);
            Guid user = Guid.NewGuid();
            OAuthBusinessGrant expected = new(user, user, Guid.NewGuid(), read);
            OAuthBusinessGrant excessive = expected with
            {
                Scope = read + " invoicing.mcp.draft",
            };
            Assert.IsNull(await domain.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, excessive, attempt.Number, default));
            string? code = await domain.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, expected, attempt.Number, default);
            Assert.IsNotNull(code);
            Dictionary<string, string> form = new(StringComparer.Ordinal)
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = request.ClientId,
                ["redirect_uri"] = callback,
                ["resource"] = resource,
                ["code_verifier"] = verifier,
            };
            InvoiceMcpOAuthTokenService tokens = new("https://invoicing.example.invalid", resource,
                RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [expected.ManagementGroup]);
            Mock<IBillerRegistration> profiles = new(MockBehavior.Strict);
            profiles.Setup(p => p.CheckAsync(new BillerAccount(expected.ManagementGroup, user), It.IsAny<CancellationToken>()))
                .ReturnsAsync(RegistrationStatus.Active);
            InvoiceMcpOAuthToken endpoint = new(flow, tokens, profiles.Object);
            string? authorization = null;
            form["client_secret"] = "wrong-synthetic-credentials";
            AssertError(await SendAsync(form), "invalid_client");
            form.Remove("client_secret");
            if (confidential)
                AssertError(await SendAsync(form), "invalid_client");
            if (secret != null)
                form["client_secret"] = secret;
            if (authentication == "client_secret_basic")
            {
                authorization = BasicCredentials(secret!);
                AssertError(await SendAsync(form), "invalid_request");
                form.Remove("client_id");
                form.Remove("client_secret");
                authorization = BasicCredentials("wrong-credential");
                AssertError(await SendAsync(form), "invalid_client", 401);
                authorization = BasicCredentials(secret!);
            }
            form["grant_type"] = "unknown";
            AssertError(await SendAsync(form), "unsupported_grant_type");
            form["grant_type"] = "authorization_code";
            AssertError(await SendAsync([.. form, new("resource", resource)]), "invalid_request");
            AssertError(await SendAsync(form.Where(field => field.Key != "code_verifier")), "invalid_request");
            AssertError(await SendAsync(form.Select(field => field.Key == "code_verifier"
                ? new KeyValuePair<string, string>("CODE_VERIFIER", field.Value) : field)), "invalid_request");
            form["resource"] = resource + "/";
            AssertError(await SendAsync(form), "invalid_target");
            form["resource"] = resource;
            form["redirect_uri"] = callback + "&other=1";
            AssertError(await SendAsync(form), "invalid_grant");
            form["redirect_uri"] = callback;
            form["extension_hint"] = "ignored by the server";

            JsonResult allowed = await SendAsync(form);
            Assert.IsNull(allowed.StatusCode);
            Assert.IsInstanceOfType<InvoiceMcpAccessToken>(allowed.Value);
            InvoiceMcpAccessToken issued = (InvoiceMcpAccessToken)allowed.Value!;
            Assert.IsNotNull(await tokens.AuthenticateAsync(issued.AccessToken));
            Assert.AreEqual(read, issued.Scope);
            JsonElement response = JsonSerializer.SerializeToElement(issued);
            Assert.AreEqual("Bearer", response.GetProperty("token_type").GetString());
            Assert.AreEqual(300, response.GetProperty("expires_in").GetInt32());
            Assert.IsTrue(response.TryGetProperty("access_token", out _));
            AssertError(await SendAsync(form), "invalid_grant");

            Assert.AreEqual(confidential, response.TryGetProperty("refresh_token", out _));
            Assert.AreEqual(confidential, flow.SupportsRefresh);
            form.Remove("code");
            form.Remove("code_verifier");
            form.Remove("redirect_uri");
            form.Remove("resource");
            form["grant_type"] = "refresh_token";
            AssertError(await SendAsync(form), "invalid_request");
            form["refresh_token"] = issued.RefreshToken ?? "not-a-token";
            if (!confidential)
            {
                AssertError(await SendAsync(form), "invalid_client");
                return;
            }

            AssertError(await SendAsync([.. form, new("refresh_token", "duplicate")]), "invalid_request");
            AssertError(await SendAsync([.. form, new("Resource", resource)]), "invalid_request");
            AssertError(await SendAsync([.. form, new("code", "mixed")]), "invalid_request");
            AssertError(await SendAsync([.. form, new("scope", "invoicing.mcp.draft")]), "invalid_scope");
            AssertError(await SendAsync([.. form, new("resource", resource + "/")]), "invalid_target");
            if (authorization != null)
            {
                authorization = BasicCredentials("not-valid");
                AssertError(await SendAsync(form), "invalid_client", 401);
                authorization = BasicCredentials(secret!);
            }
            JsonResult refreshed = await SendAsync(form);
            InvoiceMcpAccessToken renewed = (InvoiceMcpAccessToken)refreshed.Value!;
            Assert.IsNotNull(renewed.RefreshToken);
            Assert.IsTrue(renewed.RefreshToken != issued.RefreshToken && renewed.AccessToken != issued.AccessToken);
            Assert.AreEqual(read, renewed.Scope);
            Assert.IsNotNull(await tokens.AuthenticateAsync(renewed.AccessToken));
            Assert.IsNull(await tokens.AuthenticateAsync(renewed.RefreshToken));

            form.Remove("grant_type");
            form.Remove("refresh_token");
            form["token_type_hint"] = "refresh_token";
            form["token"] = renewed.AccessToken;
            AssertError((JsonResult)await PostAsync(form, revoke: true), "unsupported_token_type");
            form["token"] = "unknown.token.value";
            Assert.IsInstanceOfType<OkResult>(await PostAsync(form, revoke: true));
            form["token_type_hint"] = "access_token";
            form["token"] = renewed.RefreshToken;
            Assert.IsInstanceOfType<OkResult>(await PostAsync(form, revoke: true));
            Assert.IsInstanceOfType<OkResult>(await PostAsync(form, revoke: true));
            form.Remove("token");
            form.Remove("token_type_hint");
            form["grant_type"] = "refresh_token";
            form["refresh_token"] = renewed.RefreshToken;
            AssertError(await SendAsync(form), "invalid_grant");

            async Task<JsonResult> SendAsync(IEnumerable<KeyValuePair<string, string>> fields)
            {
                IActionResult result = await PostAsync(fields, revoke: false);
                Assert.IsInstanceOfType<JsonResult>(result);
                return (JsonResult)result;
            }

            async Task<IActionResult> PostAsync(IEnumerable<KeyValuePair<string, string>> fields, bool revoke)
            {
                using FormUrlEncodedContent content = new(fields);
                using Stream body = await content.ReadAsStreamAsync();
                DefaultHttpContext context = new();
                context.Request.Method = "POST";
                context.Request.ContentType = content.Headers.ContentType!.ToString();
                context.Request.ContentLength = content.Headers.ContentLength;
                context.Request.Body = body;
                if (authorization != null)
                    context.Request.Headers.Authorization = authorization;
                IActionResult result = revoke ? await endpoint.InvoiceMcpOAuthRevoke(context.Request, default)
                    : await endpoint.Run(context.Request, default);
                Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
                Assert.AreEqual("no-cache", context.Response.Headers.Pragma.ToString());
                if (result is JsonResult { StatusCode: 401 })
                    Assert.AreEqual("Basic realm=\"Invoicing MCP\"", context.Response.Headers.WWWAuthenticate.ToString());
                return result;
            }

            string BasicCredentials(string credential) => "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(
                WebUtility.UrlEncode(request.ClientId) + ":" + WebUtility.UrlEncode(credential)));

            static void AssertError(JsonResult result, string expectedError, int status = 400)
            {
                Assert.AreEqual(status, result.StatusCode);
                JsonElement error = JsonSerializer.SerializeToElement(result.Value);
                Assert.AreEqual(expectedError, error.GetProperty("error").GetString());
                Assert.IsFalse(error.TryGetProperty("access_token", out _));
            }
        }
        finally
        {
            await service.DeleteTableAsync(tableName);
        }
    }

    [TestMethod]
    public async Task Scoped_token_endpoint_is_unavailable_without_composition()
    {
        DefaultHttpContext context = new();
        IActionResult result = await new InvoiceMcpOAuthToken().Run(context.Request, default);
        Assert.IsInstanceOfType<NotFoundResult>(result);
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
    }

    private const string BrowserAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    [TestMethod]
    [DataRow("returning", "", false)]
    [DataRow("returning", "*/*", false)]
    [DataRow("returning", "text/html;q=0", false)]
    [DataRow("workflow-email", "", false)]
    [DataRow("signup", "", false)]
    [DataRow("throttled", "", false)]
    [DataRow("delivery-unconfirmed", "", false)]
    [DataRow("malformed-redirect", "", false)]
    [DataRow("malformed-challenge", "", false)]
    [DataRow("malformed-quoted-attempts", "", false)]
    [DataRow("malformed-quoted-state", "", false)]
    [DataRow("malformed-unsafe-redirect", "", false)]
    [DataRow("malformed-unsafe-resource", "", false)]
    [DataRow("malformed-unknown-scope", "", false)]
    [DataRow("malformed-missing-read-scope", "", false)]
    [DataRow("last-attempt", "", false)]
    [DataRow("wrong-code", "", false)]
    [DataRow("email-returning", "", false)]
    [DataRow("mismatch", "", false)]
    [DataRow("new", "", false)]
    [DataRow("cancel", "", false)]
    [DataRow("denied", "", false)]
    [DataRow("save-failed", "", false)]
    [DataRow("expired", "", false)]
    [DataRow("returning", BrowserAccept, false)]
    [DataRow("email-returning", BrowserAccept, true)]
    [DataRow("workflow-email", BrowserAccept, true)]
    [DataRow("signup", BrowserAccept, true)]
    [DataRow("new", BrowserAccept, false)]
    [DataRow("wrong-code", BrowserAccept, true)]
    [DataRow("mismatch", BrowserAccept, true)]
    [DataRow("cancel", BrowserAccept, true)]
    [DataRow("denied", BrowserAccept, true)]
    [DataRow("save-failed", BrowserAccept, true)]
    [DataRow("expired", BrowserAccept, true)]
    [DataRow("completion-expired", BrowserAccept, true)]
    public async Task Browser_login_binds_credentials_and_callback_to_the_validated_transaction(string scenario, string accept, bool chatGpt)
    {
        const string issuer = "https://invoicing.example.invalid";
        const string resource = issuer + "/mcp";
        string callback = (chatGpt ? "https://chatgpt.com/connector_platform_oauth_redirect" : "https://client.example.invalid/callback")
            + "?channel=synthetic";
        const string client = "synthetic-browser";
        bool htmlCompletion = accept == BrowserAccept;
        bool workflow = scenario == "workflow-email";
        string scope = workflow
            ? "invoicing.mcp.read invoicing.mcp.directory invoicing.mcp.billees invoicing.mcp.issue"
            : "invoicing.mcp.read";
        const string state = "synthetic state+with&punctuation<unsafe>";
        string verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        TableServiceClient service = LocalStore();
        string tableName = "OAuth" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(tableName);
        try
        {
            TestClock clock = new();
            OAuthTransactionDomain transactions = new(new CloudTableRepository<OAuthTransaction>(new Factory(service),
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance)
            {
                TableName = tableName,
            }, clock);
            OAuthAuthorizationCodeFlow codes = new(transactions, resource,
            [
                new OAuthClientRegistration
                {
                    ClientId = client,
                    Type = OAuthClientType.Public,
                    RedirectUris = [callback, callback + "&iss=previous"],
                    AllowedScopes = scope,
                },
            ], maximumStartsPerMinute: 10);
            Guid user = Guid.NewGuid();
            OAuthBusinessGrant grant = new(user, user, Guid.NewGuid(), scope);
            BillerAccount account = new(grant.ManagementGroup, grant.Subject);
            Mock<IBillerRegistration> registration = new(MockBehavior.Strict);
            registration.Setup(service => service.CheckAsync(account, It.IsAny<CancellationToken>())).ReturnsAsync(scenario switch
            {
                "returning" or "email-returning" or "completion-expired" => RegistrationStatus.Active,
                "denied" => RegistrationStatus.Unavailable,
                _ => RegistrationStatus.Missing,
            });
            registration.Setup(service => service.RegisterAsync(account, It.Is<BillerRegistration>(d => d.BusinessName == "Example" && d.TaxRatePercentile == 1500),
                It.IsAny<CancellationToken>())).ReturnsAsync(scenario == "save-failed" ? RegistrationStatus.Unavailable : RegistrationStatus.Created);
            bool signup = scenario is "signup" or "last-attempt" or "throttled" or "delivery-unconfirmed" or "mismatch" or "wrong-code" or "email-returning" or "workflow-email"
                || scenario.StartsWith("malformed-", StringComparison.Ordinal);
            InvoiceIdentityResolver identities = new(Microsoft.Extensions.Options.Options.Create(
                new InvoiceIdentityOptions { Applications = [grant.ManagementGroup] }),
                new Niobium.Platform.Identity.PrincipalParser(Microsoft.Extensions.Options.Options.Create(new Niobium.Platform.Identity.IdentityServiceOptions())));
            Mock<IInvoiceMcpLogin> login = new(MockBehavior.Strict);
            const string address = "person@example.invalid";
            if (signup)
            {
                login.Setup(i => i.RequestEmailAsync(grant.ManagementGroup, address, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(scenario switch
                    {
                        "throttled" => new EmailRequest(HttpStatusCode.TooManyRequests),
                        "delivery-unconfirmed" => new EmailRequest(HttpStatusCode.Accepted),
                        _ => new EmailRequest(HttpStatusCode.Accepted, true),
                    });
                login.Setup(i => i.VerifyEmailAsync(grant.ManagementGroup, address, "012345", It.IsAny<CancellationToken>()))
                    .ReturnsAsync(scenario == "wrong-code" ? null : account);
            }
            login.Setup(i => i.AuthenticateAsync(grant.ManagementGroup, "owner", "test-only-password", It.IsAny<CancellationToken>())).ReturnsAsync(account);
            InvoiceMcpOAuthTokenService tokens = new(issuer, resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [grant.ManagementGroup]);
            InvoiceMcpOAuthBrowser browser = new(codes, transactions, login.Object, tokens, identities, registration.Object);

            var rejected = await AuthorizeAsync(callback + "/unregistered");
            Assert.IsInstanceOfType<BadRequestResult>(rejected.Result);
            Assert.IsFalse(rejected.Context.Response.Headers.ContainsKey("Location"));
            rejected = await AuthorizeAsync(callback + "&iss=previous");
            Assert.IsInstanceOfType<BadRequestResult>(rejected.Result);
            var redirectError = await AuthorizeAsync(callback, responseType: "token");
            Assert.AreEqual(303, ((StatusCodeResult)redirectError.Result).StatusCode);
            Uri errorTarget = new(redirectError.Context.Response.Headers.Location.ToString());
            Assert.AreEqual(new Uri(callback).GetLeftPart(UriPartial.Path), errorTarget.GetLeftPart(UriPartial.Path));
            var errorParameters = QueryHelpers.ParseQuery(errorTarget.Query);
            Assert.AreEqual("unsupported_response_type", errorParameters["error"].ToString());
            Assert.AreEqual(state, errorParameters["state"].ToString());
            Assert.AreEqual(issuer, errorParameters["iss"].ToString());
            Assert.IsFalse(redirectError.Context.Response.Headers.ContainsKey("Set-Cookie"));
            await foreach (TableEntity _ in service.GetTableClient(tableName).QueryAsync<TableEntity>())
                Assert.Fail("An invalid callback must leave no login transaction.");

            var pending = await AuthorizeAsync(callback);
            Assert.IsInstanceOfType<ContentResult>(pending.Result);
            string html = ((ContentResult)pending.Result).Content!;
            StringAssert.Contains(html, "Sign in or create a free account with email");
            if (workflow)
                VerifyWorkflowNotice(html);
            else
                Assert.IsFalse(html.Contains("Requested access", StringComparison.Ordinal));
            string transaction = Hidden(html, "transaction");
            string csrf = Hidden(html, "csrf");
            string setCookie = pending.Context.Response.Headers.SetCookie.ToString();
            StringAssert.Contains(setCookie, "__Host-invoicing-oauth-" + transaction + "=");
            StringAssert.Contains(setCookie, "; secure");
            StringAssert.Contains(setCookie, "; httponly");
            StringAssert.Contains(pending.Context.Response.Headers["Content-Security-Policy"].ToString(), "form-action 'self' " + new Uri(callback).GetLeftPart(UriPartial.Authority));
            StringAssert.Contains(html, chatGpt ? "return to ChatGPT to finish connecting" : "return to the connecting app to finish connecting");
            Assert.IsFalse(html.Contains("Signed in successfully", StringComparison.Ordinal));
            Assert.AreEqual("no-referrer", pending.Context.Response.Headers["Referrer-Policy"].ToString());
            Assert.AreEqual("no-store", pending.Context.Response.Headers.CacheControl.ToString());
            string cookie = setCookie.Split(';', 2)[0];

            var noCookie = await SignInAsync(String.Empty, csrf);
            Assert.AreEqual(403, ((StatusCodeResult)noCookie.Result).StatusCode);
            var badProof = await SignInAsync(cookie, new string('x', 43));
            Assert.AreEqual(403, ((StatusCodeResult)badProof.Result).StatusCode);
            login.VerifyNoOtherCalls();

            if (scenario.StartsWith("malformed-", StringComparison.Ordinal))
            {
                TableClient table = service.GetTableClient(tableName);
                StorageKey key = OAuthTransaction.Key(transaction);
                TableEntity row = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
                string data = row.GetString(nameof(OAuthTransaction.TransactionData))!;
                string changed;
                if (scenario is "malformed-redirect" or "malformed-challenge")
                {
                    string field = scenario == "malformed-redirect" ? "redirectUri" : "codeChallenge";
                    string alternate = scenario == "malformed-redirect" ? "https://other.example.invalid/callback" : ComputeS256Challenge(new string('x',43));
                    string prefix = "\"" + field + "\":";
                    changed = data.Replace(prefix,prefix + "\"" + alternate + "\"," + prefix,StringComparison.Ordinal);
                }
                else
                {
                    var payload = System.Text.Json.Nodes.JsonNode.Parse(data)!.AsObject();
                    var requestFields = payload["request"]!.AsObject();
                    switch (scenario)
                    {
                        case "malformed-quoted-attempts": payload["attempts"] = "0"; break;
                        case "malformed-quoted-state": payload["state"] = "0"; break;
                        case "malformed-unsafe-redirect": requestFields["redirectUri"] = "http://client.example.invalid/callback"; break;
                        case "malformed-unsafe-resource": requestFields["resource"] = "https://invoicing.example.invalid/mcp#fragment"; break;
                        case "malformed-unknown-scope": requestFields["scope"] = "invoicing.mcp.read fictional"; break;
                        case "malformed-missing-read-scope": requestFields["scope"] = "invoicing.mcp.draft"; break;
                        default: Assert.Fail("Unknown synthetic malformed case."); break;
                    }
                    changed = payload.ToJsonString();
                }
                Assert.AreNotEqual(data,changed);
                row[nameof(OAuthTransaction.TransactionData)] = changed;
                await table.UpdateEntityAsync(row,row.ETag,TableUpdateMode.Replace);
                TableEntity before = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
                Assert.AreEqual(403,((StatusCodeResult)(await SignInAsync(cookie,csrf)).Result).StatusCode);
                login.VerifyNoOtherCalls();
                registration.VerifyNoOtherCalls();
                TableEntity after = (await table.GetEntityAsync<TableEntity>(key.PartitionKey,key.RowKey)).Value;
                Assert.AreEqual(before.ETag,after.ETag);
                Assert.AreEqual(changed,after.GetString(nameof(OAuthTransaction.TransactionData)));
                return;
            }

            if (scenario == "last-attempt")
            {
                for (int i = 0; i < 4; i++)
                {
                    var sent = await SignInAsync(cookie, csrf);
                    Assert.AreEqual(200, ((ContentResult)sent.Result).StatusCode);
                }
                var lastRequest = await SignInAsync(cookie, csrf);
                Assert.AreEqual(403, ((StatusCodeResult)lastRequest.Result).StatusCode);
                login.Verify(i => i.RequestEmailAsync(grant.ManagementGroup, address, It.IsAny<CancellationToken>()),
                    Times.Exactly(4));
                registration.VerifyNoOtherCalls();
                return;
            }

            var completed = await SignInAsync(cookie, csrf);
            if (signup)
            {
                var page = (ContentResult)completed.Result;
                Assert.IsFalse(completed.Context.Response.Headers.ContainsKey("Location"));
                Assert.IsFalse(page.Content!.Contains("012345"));
                Assert.IsFalse(page.Content!.Contains("challengeId", StringComparison.OrdinalIgnoreCase));
                registration.VerifyNoOtherCalls();
                if (scenario is "throttled" or "delivery-unconfirmed")
                {
                    Assert.AreEqual(scenario == "throttled" ? 429 : 503, page.StatusCode);
                    Assert.IsFalse(page.Content!.Contains("autocomplete=\"one-time-code\"",StringComparison.Ordinal));
                    login.Verify(i => i.VerifyEmailAsync(It.IsAny<Guid>(),It.IsAny<string>(),It.IsAny<string>(),It.IsAny<CancellationToken>()),Times.Never);
                    return;
                }
                Assert.AreEqual(200, page.StatusCode);
                StringAssert.Contains(page.Content, "Verify your email");
                StringAssert.Contains(page.Content, "finish connecting");
                Assert.IsFalse(page.Content.Contains("Signed in successfully", StringComparison.Ordinal));
                if (workflow)
                    VerifyWorkflowNotice(page.Content);
                StringAssert.Contains(page.Content, "autocomplete=\"one-time-code\"");
                StringAssert.Contains(page.Content, "pattern=\"[0-9]{6}\"");
                completed = await SignInAsync(cookie, csrf, true);
                if (scenario == "mismatch")
                {
                    Assert.AreEqual(403, ((StatusCodeResult)completed.Result).StatusCode);
                    login.Verify(i => i.VerifyEmailAsync(It.IsAny<Guid>(), It.IsAny<string>(),
                        It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                    registration.VerifyNoOtherCalls();
                    return;
                }
                if (scenario == "wrong-code")
                {
                    var retry = (ContentResult)completed.Result;
                    Assert.AreEqual(401, retry.StatusCode);
                    Assert.IsFalse(retry.Content!.Contains("012345"));
                    Assert.IsFalse(retry.Content.Contains("Signed in successfully", StringComparison.Ordinal));
                    registration.VerifyNoOtherCalls();
                    return;
                }
            }
            if (scenario == "denied")
            {
                Assert.AreEqual(503, ((ContentResult)completed.Result).StatusCode);
                Assert.IsFalse(((ContentResult)completed.Result).Content!.Contains("Signed in successfully", StringComparison.Ordinal));
                Assert.IsFalse(completed.Context.Response.Headers.ContainsKey("Location"));
                return;
            }
            if (scenario is not ("returning" or "email-returning" or "completion-expired"))
            {
                string page = ((ContentResult)completed.Result).Content!;
                StringAssert.Contains(page, "Register as a biller");
                StringAssert.Contains(page, "finish connecting");
                Assert.IsFalse(page.Contains("Signed in successfully", StringComparison.Ordinal));
                if (workflow)
                    VerifyWorkflowNotice(page);
                StringAssert.Contains(page, "Billing details (required)");
                StringAssert.Contains(page, "Tax and payment (optional)");
                StringAssert.Contains(completed.Context.Response.Headers["Content-Security-Policy"].ToString(), "style-src 'nonce-");
                Assert.IsFalse(page.Contains("test-only-password") || page.Contains(grant.Biller.ToString()));
                Assert.IsFalse(completed.Context.Response.Headers.ContainsKey("Location"));
                Assert.AreEqual(403, ((StatusCodeResult)(await RegisterAsync("save", false, "invalid")).Result).StatusCode);
                Assert.AreEqual(400, ((BadRequestResult)(await RegisterAsync("save", true, csrf)).Result).StatusCode);
                var invalid = await RegisterAsync("save", false, csrf, badCurrency: true);
                Assert.AreEqual(400, ((ContentResult)invalid.Result).StatusCode);
                StringAssert.Contains(((ContentResult)invalid.Result).Content!, "Choose NZD or AUD.");
                Assert.IsFalse(((ContentResult)invalid.Result).Content!.Contains("<unsafe>"));
                var invalidRate = await RegisterAsync("save", false, csrf, rate: "15.123");
                string taxPage = ((ContentResult)invalidRate.Result).Content!;
                StringAssert.Contains(taxPage, "Enter a percentage");
                StringAssert.Contains(taxPage, "<details open>");
                StringAssert.Contains(taxPage, "value=\"Example\"");
                if (scenario == "expired")
                    clock.Advance(TimeSpan.FromMinutes(11));
                completed = await RegisterAsync(scenario == "cancel" ? "cancel" : "save", false, csrf);
                var repeated = await RegisterAsync("save", false, csrf);
                Assert.AreEqual(403, ((StatusCodeResult)repeated.Result).StatusCode);
                registration.Verify(r => r.RegisterAsync(account, It.IsAny<BillerRegistration>(), It.IsAny<CancellationToken>()),
                    scenario is "expired" or "cancel" ? Times.Never() : Times.Once());
                if (scenario == "expired")
                {
                    Assert.AreEqual(403, ((StatusCodeResult)completed.Result).StatusCode);
                    return;
                }
                if (scenario == "save-failed")
                {
                    Assert.AreEqual(503, ((ContentResult)completed.Result).StatusCode);
                    Assert.IsFalse(completed.Context.Response.Headers.ContainsKey("Location"));
                    return;
                }
                if (scenario == "cancel")
                {
                    Assert.AreEqual(303, ((StatusCodeResult)completed.Result).StatusCode);
                    var declined = QueryHelpers.ParseQuery(new Uri(completed.Context.Response.Headers.Location.ToString()).Query);
                    Assert.AreEqual("access_denied", declined["error"].ToString());
                    Assert.IsFalse(declined.ContainsKey("code"));
                    return;
                }
            }
            Uri target = CompletedCallback(completed);
            Assert.AreEqual(new Uri(callback).GetLeftPart(UriPartial.Path), target.GetLeftPart(UriPartial.Path));
            var parameters = QueryHelpers.ParseQuery(target.Query);
            Assert.AreEqual("synthetic", parameters["channel"].ToString());
            Assert.AreEqual(state, parameters["state"].ToString());
            Assert.AreEqual(issuer, parameters["iss"].ToString());
            Assert.HasCount(4, parameters);
            OAuthCodeRedemption exchange = new()
            {
                Code = parameters["code"].ToString(),
                ClientId = client,
                RedirectUri = callback,
                Resource = resource,
                CodeVerifier = verifier,
            };
            if (scenario == "completion-expired")
                clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
            OAuthCodeRedemptionResult redeemed = await codes.RedeemAsync(exchange, default);
            if (scenario == "completion-expired")
            {
                Assert.IsNull(redeemed.Code);
                return;
            }
            Assert.IsNotNull(redeemed.Code);
            Assert.IsNull((await codes.RedeemAsync(exchange, default)).Code);
            Assert.AreEqual(grant, redeemed.Code.Grant);
            var replay = await SignInAsync(cookie, csrf);
            Assert.AreEqual(403, ((StatusCodeResult)replay.Result).StatusCode);
            login.Verify(i => i.RequestEmailAsync(grant.ManagementGroup, address,
                It.IsAny<CancellationToken>()), signup ? Times.Once() : Times.Never());
            login.Verify(i => i.AuthenticateAsync(grant.ManagementGroup, "owner", "test-only-password", It.IsAny<CancellationToken>()),
                signup ? Times.Never() : Times.Once());
            login.Verify(i => i.VerifyEmailAsync(grant.ManagementGroup, address, "012345", It.IsAny<CancellationToken>()),
                signup ? Times.Once() : Times.Never());

            if (scenario == "signup")
            {
                // Password and email authentication resolve to the same Identity user.
                // A second transaction must use that user's Profile without saving again.
                registration.Setup(r => r.CheckAsync(account, It.IsAny<CancellationToken>())).ReturnsAsync(RegistrationStatus.Active);
                var next = await AuthorizeAsync(callback);
                string page = ((ContentResult)next.Result).Content!;
                transaction = Hidden(page, "transaction");
                string nextCookie = next.Context.Response.Headers.SetCookie.ToString().Split(';', 2)[0];
                var returning = await SignInAsync(nextCookie, Hidden(page, "csrf"), usePassword: true);
                var fields = QueryHelpers.ParseQuery(CompletedCallback(returning).Query);
                var secondGrant = await codes.RedeemAsync(new OAuthCodeRedemption
                {
                    Code = fields["code"].ToString(),
                    ClientId = client,
                    RedirectUri = callback,
                    Resource = resource,
                    CodeVerifier = verifier,
                }, default);
                Assert.AreEqual(grant, secondGrant.Code?.Grant);
                login.Verify(i => i.AuthenticateAsync(grant.ManagementGroup, "owner", "test-only-password", It.IsAny<CancellationToken>()), Times.Once());
                registration.Verify(r => r.RegisterAsync(account, It.IsAny<BillerRegistration>(), It.IsAny<CancellationToken>()), Times.Once());
            }

            async Task<(IActionResult Result, DefaultHttpContext Context)> AuthorizeAsync(string redirect, string responseType = "code")
            {
                DefaultHttpContext context = new();
                context.Request.Host = new HostString("untrusted.example.invalid");
                context.Request.QueryString = new(QueryHelpers.AddQueryString("", new Dictionary<string, string?>
                {
                    ["client_id"] = client,
                    ["redirect_uri"] = redirect,
                    ["resource"] = resource,
                    ["scope"] = scope,
                    ["state"] = state,
                    ["response_type"] = responseType,
                    ["code_challenge"] = ComputeS256Challenge(verifier),
                    ["code_challenge_method"] = "S256",
                }));
                return (await browser.InvoiceMcpOAuthAuthorize(context.Request, default), context);
            }

            async Task<(IActionResult Result, DefaultHttpContext Context)> SignInAsync(string browserCookie, string proof, bool verify = false, bool usePassword = false)
            {
                Dictionary<string, string> values = new()
                {
                    ["transaction"] = transaction,
                    ["csrf"] = proof,
                    ["account"] = "owner",
                    ["password"] = "test-only-password",
                };
                if (signup && !usePassword)
                {
                    values.Remove("account");
                    values.Remove("password");
                    values["email"] = verify && scenario == "mismatch" ? "other@example.invalid" : address;
                    if (verify)
                    {
                        values["application"] = grant.ManagementGroup.ToString("D");
                        values["code"] = "012345";
                    }
                }
                using FormUrlEncodedContent request = new(values);
                using Stream body = await request.ReadAsStreamAsync();
                DefaultHttpContext context = new();
                context.Request.Method = "POST";
                context.Request.ContentType = request.Headers.ContentType!.ToString();
                context.Request.Body = body;
                context.Request.Headers.Cookie = browserCookie;
                if (accept.Length > 0)
                    context.Request.Headers.Accept = accept;
                return (await browser.InvoiceMcpOAuthSignIn(context.Request, default), context);
            }

            async Task<(IActionResult Result, DefaultHttpContext Context)> RegisterAsync(string action, bool spoof, string proof,
                bool badCurrency = false, string rate = "15")
            {
                Dictionary<string, string> fields = new()
                {
                    ["transaction"] = transaction, ["csrf"] = proof, ["action"] = action,
                    ["BusinessName"] = badCurrency ? "<unsafe>" : "Example", ["Currency"] = badCurrency ? "USD" : "NZD",
                    ["Culture"] = "en-NZ", ["TimeZone"] = "Pacific/Auckland", ["TaxKind"] = "2", ["TaxRate"] = rate,
                };
                if (spoof)
                    fields["BillerID"] = Guid.NewGuid().ToString();
                using FormUrlEncodedContent request = new(fields);
                using Stream body = await request.ReadAsStreamAsync();
                DefaultHttpContext context = new();
                context.Request.Method = "POST";
                context.Request.ContentType = request.Headers.ContentType!.ToString();
                context.Request.Body = body;
                context.Request.Headers.Cookie = cookie;
                if (accept.Length > 0)
                    context.Request.Headers.Accept = accept;
                return (await browser.InvoiceMcpRegisterBiller(context.Request, default), context);
            }

            Uri CompletedCallback((IActionResult Result, DefaultHttpContext Context) completed)
            {
                HttpResponse response = completed.Context.Response;
                Assert.AreEqual("no-store", response.Headers.CacheControl.ToString());
                Assert.AreEqual("no-referrer", response.Headers["Referrer-Policy"].ToString());
                StringAssert.Contains(response.Headers.Vary.ToString(), "Accept");
                StringAssert.Contains(response.Headers.SetCookie.ToString(), "expires=Thu, 01 Jan 1970");
                if (!htmlCompletion)
                {
                    Assert.AreEqual(303, ((StatusCodeResult)completed.Result).StatusCode);
                    return new Uri(response.Headers.Location.ToString());
                }
                Assert.IsFalse(response.Headers.ContainsKey("Location"));
                ContentResult page = (ContentResult)completed.Result;
                Assert.AreEqual(200, page.StatusCode);
                Assert.AreEqual("text/html; charset=utf-8", page.ContentType);
                string body = page.Content!;
                StringAssert.Contains(body, "Signed in successfully");
                StringAssert.Contains(body, chatGpt ? "Continue to ChatGPT" : "Continue to the connecting app");
                StringAssert.Contains(body, "finish connecting");
                if (chatGpt)
                    StringAssert.Contains(body, "Plugins page");
                StringAssert.Contains(response.Headers["Content-Security-Policy"].ToString(), "default-src 'none'");
                Assert.IsFalse(body.Contains("test-only-password", StringComparison.Ordinal)
                    || body.Contains("012345", StringComparison.Ordinal) || body.Contains(address, StringComparison.Ordinal)
                    || body.Contains(grant.Subject.ToString(), StringComparison.Ordinal)
                    || body.Contains("<unsafe>", StringComparison.Ordinal)
                    || body.Contains("<script", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("http-equiv", StringComparison.OrdinalIgnoreCase));
                var link = Regex.Match(body, """<a class="continue" rel="noreferrer" href="([^"]+)">""",
                    RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                Assert.IsTrue(link.Success);
                Assert.HasCount(1, Regex.Matches(body, """ href="[^"]+" """.TrimEnd(), RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1)));
                return new Uri(WebUtility.HtmlDecode(link.Groups[1].Value));
            }

            static string Hidden(string html, string name)
            {
                var field = Regex.Match(html, $"name=\"{name}\" value=\"([A-Za-z0-9_-]{{43}})\"", RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1));
                Assert.IsTrue(field.Success);
                return field.Groups[1].Value;
            }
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

    private static void VerifyWorkflowNotice(string html)
    {
        StringAssert.Contains(html, "Browse your billees and saved invoices");
        StringAssert.Contains(html, "Create, update and disable your billees");
        StringAssert.Contains(html, "Issue invoices. This does not send them or collect payments.");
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
