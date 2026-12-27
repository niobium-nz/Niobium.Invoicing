using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Billee_tools_find_and_update_an_owned_billee_then_preserve_history_on_disable()
    {
        IssueInvoiceRequest invoice = await NewRequest();
        Guid id = Guid.NewGuid();
        var readOnly = User(invoice.BillerID, invoice.Tenant, InvoiceMcpScopePolicy.Directory);
        var writer = User(invoice.BillerID, invoice.Tenant, InvoiceMcpScopePolicy.Billees);
        await ReserveHome(invoice.BillerID, invoice.Tenant);
        BilleeDetails details = new("Same name", "NZD", "en-NZ", "Pacific/Auckland", City: "Auckland", Email: "billing@example.invalid");
        var create = new
        {
            billeeId = id,
            details
        };
        JsonElement denied = await CallBillee(readOnly, "create_billee", create);
        Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
        Assert.IsNull(await host!.Services.GetRequiredService<IRepository<Billee>>()
            .RetrieveAsync(Billee.BuildPartitionKey(invoice.BillerID), Billee.BuildRowKey(id)));
        JsonElement created = Success(await CallBillee(writer, "create_billee", create));
        Assert.AreEqual(id, created.GetProperty("billeeId").GetGuid());
        AssertMutationReceipt(created);
        string version = created.GetProperty("version").GetString()!;
        // A second registration with an identical display name must remain distinguishable by stable ID.
        Guid similar = Guid.NewGuid();
        Success(await CallBillee(writer, "create_billee", new
        {
            billeeId = similar,
            details = details with
            {
                City = "Wellington"
            }
        }));
        List<Guid> observed = [];
        string? cursor = null;
        do
        {
            var page = Success(await CallBillee(readOnly, "list_billees", new
            {
                name = "same",
                limit = 1,
                cursor
            }));
            foreach (JsonElement entry in page.GetProperty("billees").EnumerateArray())
            {
                observed.Add(entry.GetProperty("billeeId").GetGuid());
                Assert.IsFalse(entry.TryGetProperty("email", out _));
            }
            cursor = page.TryGetProperty("nextCursor", out JsonElement next) ? next.GetString() : null;
        } while (cursor != null);
        CollectionAssert.AreEquivalent(new[] { id, similar }, observed.ToArray());
        Assert.AreEqual(version, Success(await CallBillee(writer, "create_billee", create)).GetProperty("version").GetString());
        JsonElement conflicting = await CallBillee(writer, "create_billee", new
        {
            billeeId = id,
            details = details with
            {
                Name = "Other"
            }
        });
        Assert.IsTrue(conflicting.GetProperty("isError").GetBoolean());

        invoice.BilleeID = id;
        await host.Services.GetRequiredService<IssueFlow>().RunAsync(invoice, null, CancellationToken.None);
        var adjusted = details with
        {
            Name = "New name",
            Email = null
        };
        var updated = Success(await CallBillee(writer, "update_billee", new
        {
            billeeId = id,
            version,
            details = adjusted
        }));
        string updatedVersion = updated.GetProperty("version").GetString()!;
        AssertMutationReceipt(updated);
        var updatedDetails = Success(await CallBillee(readOnly, "get_billee", new
        {
            billeeId = id
        })).GetProperty("details");
        Assert.IsTrue(!updatedDetails.TryGetProperty("email", out var removedEmail) || removedEmail.ValueKind == JsonValueKind.Null);
        var retry = Success(await CallBillee(writer, "create_billee", create));
        AssertMutationReceipt(retry); // An earlier create cannot read later edits to the billee.
        Assert.AreEqual(updatedVersion, retry.GetProperty("version").GetString());
        Assert.AreNotEqual(version, updatedVersion);
        var stale = await CallBillee(writer, "disable_billee", new
        {
            billeeId = id,
            version
        });
        Assert.IsTrue(stale.GetProperty("isError").GetBoolean());

        var drafts = host.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid draftId = Guid.NewGuid();
        var draft = new InvoiceDraftContent(id, [new("Synthetic", null, 123, 2)], null);
        _ = await drafts.CreateAsync(invoice.BillerID, invoice.Tenant, draftId, invoice.BillerID, draft, CancellationToken.None);
        var disabled = Success(await CallBillee(writer, "disable_billee", new
        {
            billeeId = id,
            version = updatedVersion
        }));
        AssertMutationReceipt(disabled);
        Assert.IsTrue(disabled.GetProperty("disabledAt").GetDateTimeOffset() > DateTimeOffset.UnixEpoch);
        var exactCreateReplay = Success(await CallBillee(writer, "create_billee", create));
        AssertMutationReceipt(exactCreateReplay);
        Assert.AreEqual(disabled.GetRawText(), exactCreateReplay.GetRawText());
        Assert.AreEqual(disabled.GetProperty("version").GetString(),
            Success(await CallBillee(writer, "disable_billee", new
            {
                billeeId = id,
                version = "opaque-version-unused-on-durable-replay"
            })).GetProperty("version").GetString());
        Assert.AreEqual("New name", Success(await CallBillee(readOnly, "get_billee", new
        {
            billeeId = id
        }))
            .GetProperty("details").GetProperty("name").GetString());
        var hidden = Success(await CallBillee(readOnly, "list_billees", new
        {
            name = "New name"
        }));
        Assert.AreEqual(0, hidden.GetProperty("billees").GetArrayLength());
        var explicitList = Success(await CallBillee(readOnly, "list_billees", new
        {
            name = "New name",
            includeDisabled = true
        }));
        Assert.IsTrue(explicitList.GetProperty("billees")[0].GetProperty("disabled").GetBoolean());
        Assert.IsTrue((await CallBillee(writer, "update_billee", new
        {
            billeeId = id,
            version = updatedVersion,
            details
        })).GetProperty("isError").GetBoolean());
        Assert.IsTrue((await CallBillee(readOnly, "preview_invoice_draft", new
        {
            billeeId = id,
            lines = new[] { new { unitPriceCents = 123, quantity = 2 } }
        })).GetProperty("isError").GetBoolean());

        _ = await drafts.CreateAsync(invoice.BillerID, invoice.Tenant, draftId, invoice.BillerID, draft, CancellationToken.None);
        await Assert.ThrowsAsync<ApplicationException>(() => drafts.CreateAsync(invoice.BillerID, invoice.Tenant, Guid.NewGuid(), invoice.BillerID, draft, CancellationToken.None));
        await host.Services.GetRequiredService<IssueFlow>().RunAsync(invoice, null, CancellationToken.None);
        Invoice? snapshot = await host.Services.GetRequiredService<IRepository<Invoice>>()
            .RetrieveAsync(Invoice.BuildPartitionKey(invoice.BillerID), Invoice.BuildRowKey(invoice.InvoiceID));
        Assert.AreEqual("Same name", snapshot!.BilleeName);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Directory_rejects_wrong_management_group_and_distinguishes_identical_ids_in_two_billers()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), group = Guid.NewGuid(), id = Guid.NewGuid();
        await ReserveHome(first, group);
        await ReserveHome(second, group);
        var directory = host!.Services.GetRequiredService<BilleeDirectoryFlow>();
        var billee = new BilleeDetails("One", "NZD", "en-NZ", "Pacific/Auckland");
        var one = await directory.CreateAsync(first, group, first, id, billee, CancellationToken.None);
        var two = await directory.CreateAsync(second, group, second, id, billee with
        {
            Name = "Two"
        }, CancellationToken.None);
        Assert.AreEqual(id, one.BilleeId);
        Assert.AreEqual(id, two.BilleeId);
        Assert.AreEqual("Two", (await directory.GetAsync(second, group, id, CancellationToken.None)).Details.Name);
        Assert.AreEqual("One", (await directory.GetAsync(first, group, id, CancellationToken.None)).Details.Name);
        await directory.DisableAsync(first, group, first, id, one.Version, default);
        Assert.IsTrue((await directory.GetAsync(first, group, id, default)).DisabledAt.HasValue);
        Assert.IsNull((await directory.GetAsync(second, group, id, default)).DisabledAt);
        var wrongGroup = await Assert.ThrowsAsync<ApplicationException>(() => directory.GetAsync(first, Guid.NewGuid(), id, CancellationToken.None));
        Assert.AreEqual(404, wrongGroup.ErrorCode);
        var wrongBiller = await Assert.ThrowsAsync<ApplicationException>(() => directory.ListAsync(Guid.NewGuid(), group, 5, null, null, false, CancellationToken.None));
        Assert.AreEqual(404, wrongBiller.ErrorCode);
        var wildcard = await Assert.ThrowsAsync<ApplicationException>(() => directory.DisableAsync(first, group, first, id, "*", CancellationToken.None));
        Assert.AreEqual(400, wildcard.ErrorCode);
        var invalid = await Assert.ThrowsAsync<ApplicationException>(() => directory.CreateAsync(first, group, first, Guid.NewGuid(), billee with { Culture = "not-a-valid-culture-zzz" }, CancellationToken.None));
        Assert.AreEqual(400, invalid.ErrorCode);
        var legacy = await NewRequest();
        await ReserveHome(legacy.BillerID, legacy.Tenant);
        var existing = await directory.GetAsync(legacy.BillerID, legacy.Tenant, legacy.BilleeID, CancellationToken.None);
        Assert.IsNull(existing.DisabledAt);
        // A legacy row has no creation fingerprint: create retries cannot claim it.
        var duplicate = await Assert.ThrowsAsync<ApplicationException>(() => directory.CreateAsync(legacy.BillerID, legacy.Tenant,
            legacy.BillerID, legacy.BilleeID, existing.Details, CancellationToken.None));
        Assert.AreEqual(409, duplicate.ErrorCode);
    }

    [TestMethod]
    public async Task Private_disablement_survives_legacy_replace_and_delete_recreate_without_preventing_prior_results()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        IServiceProvider services = host!.Services;
        await ReserveHome(fixture.BillerID, fixture.Tenant);
        var directory = services.GetRequiredService<BilleeDirectoryFlow>();
        var billees = services.GetRequiredService<IRepository<Billee>>();
        var markers = services.GetRequiredService<IRepository<BilleeDisablement>>();
        var issue = services.GetRequiredService<IssueFlow>();
        var draftFlow = services.GetRequiredService<InvoiceDraftFlow>();
        var previewFlow = services.GetRequiredService<InvoiceDraftPreviewFlow>();
        var reviewFlow = services.GetRequiredService<InvoiceMcpIssueFlow>();
        var writable = User(fixture.BillerID, fixture.Tenant, InvoiceMcpScopePolicy.Billees);
        var readable = User(fixture.BillerID, fixture.Tenant, InvoiceMcpScopePolicy.Directory);
        Guid id = fixture.BilleeID;
        string partition = Billee.BuildPartitionKey(fixture.BillerID);
        string rowKey = Billee.BuildRowKey(id);
        Guid draftId = Guid.NewGuid();
        InvoiceDraftContent draft = new(id, [new("Synthetic interrupted work", null, 100, 1)], null);
        SavedInvoiceDraft savedDraft = await draftFlow.CreateAsync(fixture.BillerID, fixture.Tenant, draftId, fixture.BillerID, draft, default);
        await issue.RunAsync(fixture, null, default);
        Invoice? initial = await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID);
        Assert.IsNotNull(initial);
        string version = (await directory.GetAsync(fixture.BillerID, fixture.Tenant, id, default)).Version;
        InvoiceIssueInput issueInput = new(id, draft.Lines);
        InvoiceIssueQuote reviewed = await reviewFlow.PreviewAsync(fixture.BillerID, fixture.Tenant, issueInput, default);

        BilleeMutationReceipt[] replays = await Task.WhenAll(
            directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID, id, version, default),
            directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID, id, version, default));
        Assert.AreEqual(replays[0], replays[1]);
        Assert.AreEqual(version, replays[0].Version);
        BilleeDisablement? marker = await markers.RetrieveAsync(partition, rowKey);
        Assert.IsNotNull(marker);
        Assert.AreEqual(fixture.BillerID, marker.Actor);
        Assert.AreEqual(fixture.Tenant, marker.ManagementGroup);
        Assert.AreEqual(replays[0].DisabledAt, marker.DisabledAt);
        Assert.HasCount(1, await markers.GetAsync(partition).ToArrayAsync());
        Billee? fenced = await billees.RetrieveAsync(partition, rowKey);
        Assert.IsNotNull(fenced);
        Assert.AreNotEqual(version, fenced.ETag);
        Assert.AreEqual(version, fenced.DisableRequestVersion);
        Assert.AreEqual(marker.DisabledAt, fenced.DisabledAt);

        await billees.UpdateAsync([LegacyReplacement("Synthetic replaced", fenced.ETag)], preconditionCheck: true, mergeIfExists: false);
        await RequireIneligibleAsync("Synthetic replaced");
        Billee? replaced = await billees.RetrieveAsync(partition, rowKey);
        Assert.IsNotNull(replaced);
        await billees.DeleteAsync([replaced], preconditionCheck: true);
        Assert.AreEqual(replays[0], await directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
            id, "opaque-replay-version", default));
        await billees.CreateAsync([LegacyReplacement("Synthetic recreated")], replaceIfExist: false);
        await RequireIneligibleAsync("Synthetic recreated");

        SavedInvoiceDraft retryDraft = await draftFlow.CreateAsync(fixture.BillerID, fixture.Tenant, draftId, fixture.BillerID, draft, default);
        Assert.AreEqual(savedDraft.CreatedAt, retryDraft.CreatedAt);
        await issue.RunAsync(fixture, null, default);
        Assert.AreEqual(initial.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.ETag);
        Assert.AreEqual("Synthetic billee", (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.BilleeName);
        Assert.IsEmpty(messages);

        Billee LegacyReplacement(string name, string? etag = null) => new()
        {
            Biller = fixture.BillerID,
            ID = id,
            ETag = etag,
            Name = name,
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland",
            Email = "legacy-recipient@example.invalid",
        };

        async Task RequireIneligibleAsync(string name)
        {
            BilleeRecord record = await directory.GetAsync(fixture.BillerID, fixture.Tenant, id, default);
            Assert.AreEqual(name, record.Details.Name);
            Assert.AreEqual(marker!.DisabledAt, record.DisabledAt);
            var visible = await directory.ListAsync(fixture.BillerID, fixture.Tenant, 10, null, name, false, default);
            Assert.IsEmpty(visible.Billees);
            var explicitlyDisabled = await directory.ListAsync(fixture.BillerID, fixture.Tenant, 10, null, name, true, default);
            Assert.IsTrue(explicitlyDisabled.Billees.Single().Disabled);
            JsonElement denied = await CallBillee(writable, "get_billee", new
            {
                billeeId = id
            });
            Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
            AssertMutationReceipt(Success(await CallBillee(writable, "disable_billee", new
            {
                billeeId = id,
                version = "opaque-replay-version",
            })));
            Assert.IsTrue((await CallBillee(readable, "get_billee", new
            {
                billeeId = id
            }))
                .GetProperty("structuredContent").GetProperty("disabledAt").GetDateTimeOffset() > DateTimeOffset.UnixEpoch);

            await Assert.ThrowsExactlyAsync<ApplicationException>(() => directory.CreateAsync(fixture.BillerID, fixture.Tenant,
                fixture.BillerID, id, record.Details, default));
            await Assert.ThrowsExactlyAsync<ApplicationException>(() => directory.UpdateAsync(fixture.BillerID, fixture.Tenant,
                fixture.BillerID, id, record.Version, record.Details, default));
            await Assert.ThrowsExactlyAsync<ApplicationException>(() => draftFlow.CreateAsync(fixture.BillerID, fixture.Tenant,
                Guid.NewGuid(), fixture.BillerID, draft, default));
            await Assert.ThrowsExactlyAsync<ApplicationException>(() => previewFlow.RunAsync(fixture.BillerID, fixture.Tenant,
                id, [new(100, 1)], null, default));
            await Assert.ThrowsExactlyAsync<ApplicationException>(() => reviewFlow.PreviewAsync(fixture.BillerID, fixture.Tenant, issueInput, default));
            await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, async () => await Assert.ThrowsExactlyAsync<ApplicationException>(
                () => reviewFlow.IssueAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID, Guid.NewGuid(), issueInput,
                    reviewed.DueBy, reviewed.ReviewRevision, default)));

            long newId = fixture.InvoiceID - 1;
            InvoiceItem line = new()
            {
                Invoice = Invoice.ParseID(newId),
                ID = 1,
                Subject = "Synthetic new",
                UnitPriceCents = 100,
                Quantity = 1,
                UnitPriceCurrency = "NZD",
                LineTotalCurrency = "NZD",
            };
            IssueInvoiceCommand import = new()
            {
                InvoiceID = newId,
                BillerID = fixture.BillerID,
                Tenant = fixture.Tenant,
                BilleeID = id,
                Billee = LegacyReplacement("Embedded trusted billee"),
                InvoiceItems = [line],
            };
            IssueInvoiceRequest portal = new()
            {
                InvoiceID = newId,
                BillerID = fixture.BillerID,
                Tenant = fixture.Tenant,
                BilleeID = id,
                InvoiceItems = [line],
            };
            await Assert.ThrowsExactlyAsync<ApplicationException>(() => issue.RunAsync(portal, null, default));
            await Assert.ThrowsExactlyAsync<ApplicationException>(() => issue.RunAsync(import, import.Billee, default));
            Assert.IsNull(await ReadMcpInvoiceAsync(fixture.BillerID, newId));
        }
    }

    private static void AssertMutationReceipt(JsonElement receipt)
    {
        string[] fields = receipt.EnumerateObject().Select(property => property.Name).ToArray();
        Assert.IsTrue(fields.All(field => field is "billeeId" or "version" or "disabledAt"));
        Assert.AreNotEqual(Guid.Empty, receipt.GetProperty("billeeId").GetGuid());
        Assert.IsFalse(String.IsNullOrWhiteSpace(receipt.GetProperty("version").GetString()));
    }

    private static Task<IEnumerable<BillerHome>> ReserveHome(Guid biller, Guid group) =>
        host!.Services.GetRequiredService<IRepository<BillerHome>>().CreateAsync([BillerHome.For(new(group, biller))]);

    private static ClaimsPrincipal User(Guid biller, Guid group, string permission) =>
        new(new ClaimsIdentity([new(ClaimTypes.Sid, biller.ToString()), new(ClaimTypes.GroupSid, group.ToString()),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Read), new(ClaimTypes.Role, permission)], "component"));

    private static async Task<JsonElement> CallBillee(ClaimsPrincipal principal, string name, object arguments)
    {
        string rpc = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name,
                arguments
            }
        }, JsonSerializerOptions.Web);
        (int status, string body, _) = await InvoiceMcpHttpTests.SendAsync(host!, principal, "POST", false, rpc);
        Assert.AreEqual(200, status);
        using var document = InvoiceMcpHttpTests.ParseMessage(body);
        return document.RootElement.GetProperty("result").Clone();
    }

    private static JsonElement Success(JsonElement result)
    {
        Assert.IsFalse(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return result.GetProperty("structuredContent");
    }
}
