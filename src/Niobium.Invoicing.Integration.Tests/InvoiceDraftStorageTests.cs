using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Core.Tests.Drafts;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Scoped_mcp_tokens_apply_stored_ownership_and_preserve_the_draft_actor()
    {
        const string issuer = "https://invoice.example.invalid";
        const string resource = issuer + "/mcp";
        const string callback = "https://client.example.invalid/callback";
        const string client = "local-test-client";
        const string readScope = "invoicing.mcp.read";
        const string draftScope = readScope + " invoicing.mcp.draft";
        IssueInvoiceRequest fixture = await NewRequest();
        Guid subject = fixture.BillerID;
        IssueInvoiceRequest unrelated = await NewRequest();
        Guid otherGroup = unrelated.Tenant;
        Guid otherUser = unrelated.BillerID;
        Guid draftId = Guid.NewGuid();
        InvoiceMcpOAuthTokenService tokens = new(issuer, resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [fixture.Tenant, otherGroup]);
        OAuthTransactionDomain transactions = new(host!.Services.GetRequiredService<IRepository<OAuthTransaction>>(), TimeProvider.System);
        OAuthAuthorizationCodeFlow flow = new(transactions, resource,
        [
            new OAuthClientRegistration
            {
                ClientId = client,
                Type = OAuthClientType.Public,
                RedirectUris = [callback],
                AllowedScopes = draftScope,
            },
        ], maximumStartsPerMinute: 10);
        OAuthBusinessGrant read = new(subject, fixture.BillerID, fixture.Tenant, readScope);
        OAuthBusinessGrant write = read with
        {
            Scope = draftScope
        };
        var draftArguments = new
        {
            draftId,
            draft = new
            {
                billeeId = fixture.BilleeID,
                lines = new[] { new { subject = "Synthetic draft", unitPriceCents = 1200, quantity = 2 } },
            },
        };

        var previewArguments = new
        {
            billeeId = fixture.BilleeID,
            lines = new[] { new { unitPriceCents = 300, quantity = 2 } },
        };
        JsonElement preview = await InvokeAsync(read, "preview_invoice_draft", previewArguments);
        JsonElement totals = preview.GetProperty("structuredContent");
        Assert.AreEqual("NZD", totals.GetProperty("currency").GetString());
        Assert.AreEqual(600L, totals.GetProperty("subtotalCents").GetInt64());
        Assert.AreEqual(90L, totals.GetProperty("taxCents").GetInt64());
        Assert.AreEqual(690L, totals.GetProperty("grandTotalCents").GetInt64());
        JsonElement unrelatedBillee = await InvokeAsync(read, "preview_invoice_draft", new
        {
            billeeId = unrelated.BilleeID,
            previewArguments.lines,
        });
        JsonElement unrelatedProfile = await InvokeAsync(read with
        {
            ManagementGroup = unrelated.Tenant,
        }, "preview_invoice_draft", previewArguments);
        foreach (JsonElement unavailable in new[] { unrelatedBillee, unrelatedProfile })
        {
            Assert.IsTrue(unavailable.GetProperty("isError").GetBoolean());
            Assert.IsFalse(unavailable.TryGetProperty("structuredContent", out _));
        }

        await InvokeAsync(read, "create_invoice_draft", draftArguments, expectedStatus: 403);
        IRepository<InvoiceDraft> drafts = host!.Services.GetRequiredService<IRepository<InvoiceDraft>>();
        StorageKey key = InvoiceDraft.Key(fixture.BillerID, draftId);
        Assert.IsNull(await drafts.RetrieveAsync(key.PartitionKey, key.RowKey));

        JsonElement created = await InvokeAsync(write, "create_invoice_draft", draftArguments);
        Assert.AreEqual(draftId, created.GetProperty("structuredContent").GetProperty("draftId").GetGuid());
        InvoiceDraft? saved = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
        Assert.IsNotNull(saved);
        Assert.AreEqual(subject, saved.CreatedBy);
        Assert.AreEqual(fixture.Tenant, saved.ManagementGroup);

        JsonElement owned = await InvokeAsync(read, "get_invoice_draft", new
        {
            draftId
        });
        Assert.AreEqual(draftId, owned.GetProperty("structuredContent").GetProperty("draftId").GetGuid());
        JsonElement foreignBiller = await InvokeAsync(read with
        {
            Biller = otherUser, Subject = otherUser
        }, "get_invoice_draft", new
        {
            draftId
        });
        Assert.IsTrue(foreignBiller.GetProperty("isError").GetBoolean());
        JsonElement foreignGroup = await InvokeAsync(read with
        {
            ManagementGroup = otherGroup
        }, "get_invoice_draft", new
        {
            draftId
        });
        Assert.IsTrue(foreignGroup.GetProperty("isError").GetBoolean());
        Assert.IsEmpty(messages);

        async Task<JsonElement> InvokeAsync(OAuthBusinessGrant grant, string tool, object arguments, int expectedStatus = 200)
        {
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = tool,
                    arguments
                },
            });
            string verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            string challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            OAuthAuthorizationRequest authorization = new(client, callback, resource, grant.Scope, "test-state", challenge);
            OAuthLoginTicket? ticket = (await flow.BeginAsync(authorization, "code", "S256", default)).Ticket;
            Assert.IsNotNull(ticket);
            var attempt = await transactions.BeginLoginAttemptAsync(ticket.Transaction, ticket.BrowserSecret, ticket.Csrf, default);
            Assert.IsNotNull(attempt);
            string? code = await transactions.AuthorizeAsync(ticket.Transaction, ticket.BrowserSecret, grant, attempt.Number, default);
            Assert.IsNotNull(code);
            OAuthCodeRedemptionResult redemption = await flow.RedeemAsync(new OAuthCodeRedemption
            {
                Code = code,
                ClientId = client,
                RedirectUri = callback,
                Resource = resource,
                CodeVerifier = verifier,
            }, default);
            Assert.IsNotNull(redemption.Code);
            InvoiceMcpAccessToken token = tokens.Issue(redemption.Code);
            (int status, string body, var headers) = await InvoiceMcpHttpTests.SendAsync(host!, new ClaimsPrincipal(), "POST", false,
                request, token.AccessToken, tokens, new InvoiceMcpOAuthMetadata(flow, tokens));
            Assert.AreEqual(expectedStatus, status);
            if (expectedStatus == 403)
            {
                Assert.AreEqual("", body);
                Assert.AreEqual($"Bearer resource_metadata=\"{issuer}/.well-known/oauth-protected-resource/mcp\", error=\"insufficient_scope\", scope=\"{draftScope}\"",
                    headers.WWWAuthenticate.ToString());
                return default;
            }
            Assert.IsFalse(headers.ContainsKey("WWW-Authenticate"));
            using JsonDocument message = InvoiceMcpHttpTests.ParseMessage(body);
            return message.RootElement.GetProperty("result").Clone();
        }
    }

    [TestMethod]
    public async Task Draft_creation_handles_concurrent_exact_replays_and_keeps_issued_invoices_separate()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        InvoiceDraftFlow flow = host!.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid id = Guid.NewGuid();
        Guid actor = Guid.NewGuid();
        InvoiceDraftContent content = new(fixture.BilleeID, [new("Synthetic draft", "One line", 1200, 2)], null);

        SavedInvoiceDraft[] results = await Task.WhenAll(
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, actor, content, default),
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, actor, content, default));
        Assert.AreEqual(results[0].CreatedAt, results[1].CreatedAt);

        SavedInvoiceDraft saved = await flow.GetAsync(fixture.BillerID, fixture.Tenant, id, default);
        Assert.AreEqual(id, saved.DraftId);
        Assert.AreEqual(content.BilleeId, saved.Content.BilleeId);
        CollectionAssert.AreEqual(content.Lines.ToArray(), saved.Content.Lines.ToArray());
        IRepository<InvoiceDraft> drafts = host.Services.GetRequiredService<IRepository<InvoiceDraft>>();
        StorageKey key = InvoiceDraft.Key(fixture.BillerID, id);
        InvoiceDraft? row = await drafts.RetrieveAsync(key.PartitionKey, key.RowKey);
        Assert.IsNotNull(row);
        Assert.AreEqual(actor, row.CreatedBy);
        Assert.AreEqual(fixture.Tenant, row.ManagementGroup);
        Assert.IsNotNull(row.ETag);
        Invoice? invoice = await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(fixture.BillerID), Invoice.BuildRowKey(fixture.InvoiceID));
        Assert.IsNull(invoice);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Old_wire_draft_storage_reopens_and_exact_retry_does_not_change_original_ETag()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        var drafts=host!.Services.GetRequiredService<IRepository<InvoiceDraft>>();
        var flow=host.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid id=Guid.NewGuid();
        DateTimeOffset now=DateTimeOffset.UtcNow;
        InvoiceDraftContent canonical=new(fixture.BilleeID,[new("Synthetic old draft","Fixture",1200,2)],now.AddDays(3));
        string legacyJson=JsonSerializer.Serialize(new LegacyWireFixture.OldDraft(canonical.BilleeId,canonical.Lines,canonical.DueBy),LegacyWireFixture.Codec);
        InvoiceDraft stored=new();
        void Field(string name,object value)=>typeof(InvoiceDraft).GetProperty(name)!.SetValue(stored,value);
        Field(nameof(InvoiceDraft.Biller),fixture.BillerID);Field(nameof(InvoiceDraft.ManagementGroup),fixture.Tenant);
        Field(nameof(InvoiceDraft.DraftId),id);Field(nameof(InvoiceDraft.CreatedBy),fixture.BillerID);
        Field(nameof(InvoiceDraft.CreatedAt),now);Field(nameof(InvoiceDraft.Version),1);
        Field(nameof(InvoiceDraft.DraftData),legacyJson);
        await drafts.CreateAsync([stored],replaceIfExist:false);
        var key=InvoiceDraft.Key(fixture.BillerID,id);
        var before=await drafts.RetrieveAsync(key.PartitionKey,key.RowKey);
        Assert.IsNotNull(before);
        var read=await flow.GetAsync(fixture.BillerID,fixture.Tenant,id,default);
        Assert.AreEqual(id,read.DraftId);
        Assert.AreEqual(canonical.BilleeId,read.Content.BilleeId);
        CollectionAssert.AreEqual(canonical.Lines.ToArray(),read.Content.Lines.ToArray());
        Assert.AreEqual(canonical.DueBy,read.Content.DueBy);
        var retry=await flow.CreateAsync(fixture.BillerID,fixture.Tenant,id,fixture.BillerID,canonical,default);
        Assert.AreEqual(read.CreatedAt,retry.CreatedAt);
        var after=await drafts.RetrieveAsync(key.PartitionKey,key.RowKey);
        Assert.IsNotNull(after);
        Assert.AreEqual(before.ETag,after.ETag);
        Assert.AreEqual(legacyJson,after.DraftData);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Draft_ownership_and_operation_identity_are_checked_before_a_replay_can_return_content()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        InvoiceDraftFlow flow = host!.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid id = Guid.NewGuid();
        InvoiceDraftContent content = new(fixture.BilleeID, [new("Synthetic draft", null, 100, 1)], null);
        await flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, fixture.BillerID, content, default);

        ApplicationException wrongGroup = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.GetAsync(fixture.BillerID, Guid.NewGuid(), id, default));
        Assert.AreEqual(404, wrongGroup.ErrorCode);
        ApplicationException wrongBiller = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.GetAsync(Guid.NewGuid(), fixture.Tenant, id, default));
        Assert.AreEqual(404, wrongBiller.ErrorCode);
        ApplicationException changed = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, id, fixture.BillerID,
                content with { Lines = [new("Changed draft", null, 100, 1)] }, default));
        Assert.AreEqual(409, changed.ErrorCode);
        ApplicationException billee = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            flow.CreateAsync(fixture.BillerID, fixture.Tenant, Guid.NewGuid(), fixture.BillerID,
                content with { BilleeId = Guid.NewGuid() }, default));
        Assert.AreEqual(404, billee.ErrorCode);
    }
}
