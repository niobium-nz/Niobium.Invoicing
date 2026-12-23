using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Customers;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Customer_tools_find_and_update_an_owned_customer_then_preserve_history_on_disable()
    {
        IssueInvoiceRequest invoice = await NewRequest();
        Guid id = Guid.NewGuid();
        var readOnly = User(invoice.BillerID, invoice.Tenant, InvoiceMcpScopePolicy.Directory);
        var writer = User(invoice.BillerID, invoice.Tenant, InvoiceMcpScopePolicy.Customers);
        await ReserveHome(invoice.BillerID, invoice.Tenant);
        CustomerDetails details = new("Same name", "NZD", "en-NZ", "Pacific/Auckland", City: "Auckland", Email: "billing@example.invalid");
        var create = new
        {
            customerId = id,
            details
        };
        JsonElement denied = await CallCustomer(readOnly, "create_customer", create);
        Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
        Assert.IsNull(await host!.Services.GetRequiredService<IRepository<Billee>>()
            .RetrieveAsync(Billee.BuildPartitionKey(invoice.BillerID), Billee.BuildRowKey(id)));
        JsonElement created = Success(await CallCustomer(writer, "create_customer", create));
        Assert.AreEqual(id, created.GetProperty("customerId").GetGuid());
        AssertMutationReceipt(created);
        string version = created.GetProperty("version").GetString()!;
        // A second registration with an identical display name must remain distinguishable by stable ID.
        Guid similar = Guid.NewGuid();
        Success(await CallCustomer(writer, "create_customer", new
        {
            customerId = similar,
            details = details with
            {
                City = "Wellington"
            }
        }));
        List<Guid> observed = [];
        string? cursor = null;
        do
        {
            var page = Success(await CallCustomer(readOnly, "list_customers", new
            {
                name = "same",
                limit = 1,
                cursor
            }));
            foreach (JsonElement entry in page.GetProperty("customers").EnumerateArray())
            {
                observed.Add(entry.GetProperty("customerId").GetGuid());
                Assert.IsFalse(entry.TryGetProperty("email", out _));
            }
            cursor = page.TryGetProperty("nextCursor", out JsonElement next) ? next.GetString() : null;
        } while (cursor != null);
        CollectionAssert.AreEquivalent(new[] { id, similar }, observed.ToArray());
        Assert.AreEqual(version, Success(await CallCustomer(writer, "create_customer", create)).GetProperty("version").GetString());
        JsonElement conflicting = await CallCustomer(writer, "create_customer", new
        {
            customerId = id,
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
        var updated = Success(await CallCustomer(writer, "update_customer", new
        {
            customerId = id,
            version,
            details = adjusted
        }));
        string updatedVersion = updated.GetProperty("version").GetString()!;
        AssertMutationReceipt(updated);
        var updatedDetails = Success(await CallCustomer(readOnly, "get_customer", new
        {
            customerId = id
        })).GetProperty("details");
        Assert.IsTrue(!updatedDetails.TryGetProperty("email", out var removedEmail) || removedEmail.ValueKind == JsonValueKind.Null);
        var retry = Success(await CallCustomer(writer, "create_customer", create));
        AssertMutationReceipt(retry); // An earlier create cannot read later edits to the customer.
        Assert.AreEqual(updatedVersion, retry.GetProperty("version").GetString());
        Assert.AreNotEqual(version, updatedVersion);
        var stale = await CallCustomer(writer, "disable_customer", new
        {
            customerId = id,
            version
        });
        Assert.IsTrue(stale.GetProperty("isError").GetBoolean());

        var drafts = host.Services.GetRequiredService<InvoiceDraftFlow>();
        Guid draftId = Guid.NewGuid();
        var draft = new InvoiceDraftContent(id, [new("Synthetic", null, 123, 2)], null);
        _ = await drafts.CreateAsync(invoice.BillerID, invoice.Tenant, draftId, invoice.BillerID, draft, CancellationToken.None);
        var disabled = Success(await CallCustomer(writer, "disable_customer", new
        {
            customerId = id,
            version = updatedVersion
        }));
        AssertMutationReceipt(disabled);
        Assert.IsTrue(disabled.GetProperty("disabledAt").GetDateTimeOffset() > DateTimeOffset.UnixEpoch);
        var exactCreateReplay = Success(await CallCustomer(writer, "create_customer", create));
        AssertMutationReceipt(exactCreateReplay);
        Assert.AreEqual(disabled.GetRawText(), exactCreateReplay.GetRawText());
        Assert.AreEqual(disabled.GetProperty("version").GetString(),
            Success(await CallCustomer(writer, "disable_customer", new
            {
                customerId = id,
                version = "opaque-version-unused-on-durable-replay"
            })).GetProperty("version").GetString());
        Assert.AreEqual("New name", Success(await CallCustomer(readOnly, "get_customer", new
        {
            customerId = id
        }))
            .GetProperty("details").GetProperty("name").GetString());
        var hidden = Success(await CallCustomer(readOnly, "list_customers", new
        {
            name = "New name"
        }));
        Assert.AreEqual(0, hidden.GetProperty("customers").GetArrayLength());
        var explicitList = Success(await CallCustomer(readOnly, "list_customers", new
        {
            name = "New name",
            includeDisabled = true
        }));
        Assert.IsTrue(explicitList.GetProperty("customers")[0].GetProperty("disabled").GetBoolean());
        Assert.IsTrue((await CallCustomer(writer, "update_customer", new
        {
            customerId = id,
            version = updatedVersion,
            details
        })).GetProperty("isError").GetBoolean());
        Assert.IsTrue((await CallCustomer(readOnly, "preview_invoice_draft", new
        {
            customerId = id,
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
        var directory = host!.Services.GetRequiredService<CustomerDirectoryFlow>();
        var customer = new CustomerDetails("One", "NZD", "en-NZ", "Pacific/Auckland");
        var one = await directory.CreateAsync(first, group, first, id, customer, CancellationToken.None);
        var two = await directory.CreateAsync(second, group, second, id, customer with
        {
            Name = "Two"
        }, CancellationToken.None);
        Assert.AreEqual(id, one.CustomerId);
        Assert.AreEqual(id, two.CustomerId);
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
        var invalid = await Assert.ThrowsAsync<ApplicationException>(() => directory.CreateAsync(first, group, first, Guid.NewGuid(), customer with { Culture = "not-a-valid-culture-zzz" }, CancellationToken.None));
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
        var directory = services.GetRequiredService<CustomerDirectoryFlow>();
        var customers = services.GetRequiredService<IRepository<Billee>>();
        var markers = services.GetRequiredService<IRepository<CustomerDisablement>>();
        var issue = services.GetRequiredService<IssueFlow>();
        var draftFlow = services.GetRequiredService<InvoiceDraftFlow>();
        var previewFlow = services.GetRequiredService<InvoiceDraftPreviewFlow>();
        var reviewFlow = services.GetRequiredService<InvoiceMcpIssueFlow>();
        var writable = User(fixture.BillerID, fixture.Tenant, InvoiceMcpScopePolicy.Customers);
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

        CustomerMutationReceipt[] replays = await Task.WhenAll(
            directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID, id, version, default),
            directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID, id, version, default));
        Assert.AreEqual(replays[0], replays[1]);
        Assert.AreEqual(version, replays[0].Version);
        CustomerDisablement? marker = await markers.RetrieveAsync(partition, rowKey);
        Assert.IsNotNull(marker);
        Assert.AreEqual(fixture.BillerID, marker.Actor);
        Assert.AreEqual(fixture.Tenant, marker.ManagementGroup);
        Assert.AreEqual(replays[0].DisabledAt, marker.DisabledAt);
        Assert.HasCount(1, await markers.GetAsync(partition).ToArrayAsync());
        Billee? fenced = await customers.RetrieveAsync(partition, rowKey);
        Assert.IsNotNull(fenced);
        Assert.AreNotEqual(version, fenced.ETag);
        Assert.AreEqual(version, fenced.DisableRequestVersion);
        Assert.AreEqual(marker.DisabledAt, fenced.DisabledAt);

        await customers.UpdateAsync([LegacyReplacement("Synthetic replaced", fenced.ETag)], preconditionCheck: true, mergeIfExists: false);
        await RequireIneligibleAsync("Synthetic replaced");
        Billee? replaced = await customers.RetrieveAsync(partition, rowKey);
        Assert.IsNotNull(replaced);
        await customers.DeleteAsync([replaced], preconditionCheck: true);
        Assert.AreEqual(replays[0], await directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
            id, "opaque-replay-version", default));
        await customers.CreateAsync([LegacyReplacement("Synthetic recreated")], replaceIfExist: false);
        await RequireIneligibleAsync("Synthetic recreated");

        SavedInvoiceDraft retryDraft = await draftFlow.CreateAsync(fixture.BillerID, fixture.Tenant, draftId, fixture.BillerID, draft, default);
        Assert.AreEqual(savedDraft.CreatedAt, retryDraft.CreatedAt);
        await issue.RunAsync(fixture, null, default);
        Assert.AreEqual(initial.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.ETag);
        Assert.AreEqual("Synthetic customer", (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.BilleeName);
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
            CustomerRecord record = await directory.GetAsync(fixture.BillerID, fixture.Tenant, id, default);
            Assert.AreEqual(name, record.Details.Name);
            Assert.AreEqual(marker!.DisabledAt, record.DisabledAt);
            var visible = await directory.ListAsync(fixture.BillerID, fixture.Tenant, 10, null, name, false, default);
            Assert.IsEmpty(visible.Customers);
            var explicitlyDisabled = await directory.ListAsync(fixture.BillerID, fixture.Tenant, 10, null, name, true, default);
            Assert.IsTrue(explicitlyDisabled.Customers.Single().Disabled);
            JsonElement denied = await CallCustomer(writable, "get_customer", new
            {
                customerId = id
            });
            Assert.IsTrue(denied.GetProperty("isError").GetBoolean());
            AssertMutationReceipt(Success(await CallCustomer(writable, "disable_customer", new
            {
                customerId = id,
                version = "opaque-replay-version",
            })));
            Assert.IsTrue((await CallCustomer(readable, "get_customer", new
            {
                customerId = id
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
            await RunWithScopedPilot("test", async () => await Assert.ThrowsExactlyAsync<ApplicationException>(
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
                Billee = LegacyReplacement("Embedded trusted customer"),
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
        Assert.IsTrue(fields.All(field => field is "customerId" or "version" or "disabledAt"));
        Assert.AreNotEqual(Guid.Empty, receipt.GetProperty("customerId").GetGuid());
        Assert.IsFalse(String.IsNullOrWhiteSpace(receipt.GetProperty("version").GetString()));
    }

    private static Task<IEnumerable<BillerHome>> ReserveHome(Guid biller, Guid group) =>
        host!.Services.GetRequiredService<IRepository<BillerHome>>().CreateAsync([BillerHome.For(new(group, biller))]);

    private static ClaimsPrincipal User(Guid biller, Guid group, string permission) =>
        new(new ClaimsIdentity([new(ClaimTypes.Sid, biller.ToString()), new(ClaimTypes.GroupSid, group.ToString()),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Read), new(ClaimTypes.Role, permission)], "component"));

    private static async Task<JsonElement> CallCustomer(ClaimsPrincipal principal, string name, object arguments)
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
