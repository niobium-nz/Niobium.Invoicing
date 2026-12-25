using Niobium.Invoicing.Core.Tests.Drafts;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Profile;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Mcp_preview_issue_and_exact_retry_store_owned_verified_lines_without_notification()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        Guid operationId = Guid.NewGuid();
        InvoiceIssueInput input = new(fixture.BilleeID, [new("Synthetic work", "Line description", 4800, 2)],
            Terms: "Net seven days", PaymentInstructions: "Use test reference");
        ClaimsPrincipal principal = new(new ClaimsIdentity([
            new(ClaimTypes.Sid, fixture.BillerID.ToString("D")),
            new(ClaimTypes.GroupSid, fixture.Tenant.ToString("D")),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Read),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Directory),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Issue),
        ], "test"));

        await RunWithScopedPilot("test", async () =>
        {
            JsonElement quote = await InvokeAsync("preview_invoice_issue", new
            {
                input
            });
            Assert.AreEqual("NZD", quote.GetProperty("currency").GetString());
            Assert.AreEqual(11040L, quote.GetProperty("grandTotalCents").GetInt64());
            var arguments = new
            {
                operationId,
                input,
                reviewedDueBy = quote.GetProperty("dueBy").GetDateTimeOffset(),
                reviewRevision = quote.GetProperty("reviewRevision").GetString(),
            };
            JsonElement first = await InvokeAsync("issue_invoice", arguments);
            long id = first.GetProperty("invoiceId").GetInt64();
            Invoice? invoice = await ReadMcpInvoiceAsync(fixture.BillerID, id);
            Assert.IsNotNull(invoice);
            Assert.AreEqual(fixture.BilleeID, invoice.Billee);
            Assert.AreEqual(InvoiceItemLayout.BillerScoped, invoice.GetItemLayout());
            Assert.AreEqual(InvoicePreparationStage.Ready, invoice.GetPreparationStage());
            Assert.AreEqual(11040L, invoice.GrandTotalCents);
            Assert.AreEqual(input.Terms, invoice.Terms);
            Assert.AreEqual(input.PaymentInstructions, invoice.PaymentInstructions);
            Assert.AreEqual(operationId.ToString("D"), invoice.McpIssueOperation);
            Assert.IsNull(invoice.Token);

            var history = await History(invoice);
            Assert.AreEqual(InvoiceChangeKind.PreparationCompleted, history[0].Revision.ReadChange().Kind);
            Assert.AreEqual(fixture.BillerID.ToString("D"), history[0].Revision.ReadChange().Actor);
            Assert.AreEqual(InvoiceLineEvidence.Verified, history[0].Snapshot.LineEvidence);
            InvoiceItem line = history[0].Snapshot.Lines.Single();
            Assert.AreEqual("Line description", line.Description);
            Assert.AreEqual(9600L, line.LineTotalCents);

            IServiceProvider services = host!.Services;
            IRepository<Billee> billees = services.GetRequiredService<IRepository<Billee>>();
            Billee? billee = await billees.RetrieveAsync(Billee.BuildPartitionKey(fixture.BillerID), Billee.BuildRowKey(fixture.BilleeID));
            Assert.IsNotNull(billee);
            BilleeDirectoryFlow directory = services.GetRequiredService<BilleeDirectoryFlow>();
            await directory.DisableAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
                fixture.BilleeID, billee.ETag!, default);
            JsonElement retry = await InvokeAsync("issue_invoice", arguments);
            Assert.AreEqual(first.GetRawText(), retry.GetRawText());
            Assert.AreEqual(invoice.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, id))!.ETag);
            Assert.IsEmpty(messages);
        });

        async Task<JsonElement> InvokeAsync(string tool, object arguments)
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
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            (int status, string body, _) = await InvoiceMcpHttpTests.SendAsync(host!, principal, "POST", false, request);
            Assert.AreEqual(200, status);
            using JsonDocument parsed = InvoiceMcpHttpTests.ParseMessage(body);
            JsonElement result = parsed.RootElement.GetProperty("result");
            Assert.IsFalse(result.TryGetProperty("isError", out JsonElement error) && error.GetBoolean(), result.GetRawText());
            return result.GetProperty("structuredContent").Clone();
        }
    }

    [TestMethod]
    public async Task Rendered_preview_matches_issued_owned_html_except_unallocated_heading_and_reference()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        IServiceProvider services = host!.Services;
        DateTimeOffset now = Invoice.ParseID(fixture.InvoiceID);
        InvoiceMcpIssueFlow flow = NewMcpIssueFlow(services, new IssueTestClock(now));
        InvoiceIssueInput input = new(fixture.BilleeID,
            "LKJIHGFEDCBA".Select(c => new InvoiceDraftItem("Synthetic " + c, "Commercial <description>", 101, 2)).ToArray(),
            DueBy: now.AddDays(14), InvoiceCycle: (int)InvoiceCycle.Range,
            BillingPeriodStart: now.AddDays(-7), BillingPeriodEnd: now,
            Terms: "Exact invoice terms", PaymentInstructions: "Synthetic payment instructions");
        string partition = Invoice.BuildPartitionKey(fixture.BillerID);
        Guid operation = Guid.NewGuid();
        var parents = services.GetRequiredService<IRepository<Invoice>>();
        var operations = services.GetRequiredService<IRepository<InvoiceIssueOperation>>();
        var drafts = services.GetRequiredService<IRepository<InvoiceDraft>>();
        InvoiceRenderedPreview preview = await flow.RenderPreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
        Assert.AreEqual(await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default), preview.Quote);
        Assert.IsEmpty(await parents.GetAsync(partition).ToArrayAsync());
        Assert.IsEmpty(await operations.GetAsync(partition).ToArrayAsync());
        Assert.IsEmpty(await drafts.GetAsync(partition).ToArrayAsync());
        Assert.IsEmpty(messages);
        InvoiceIssueReceipt receipt = await flow.IssueAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
            operation, input, preview.Quote.DueBy, preview.Quote.ReviewRevision, default);
        Assert.AreEqual(preview.Quote, receipt.Quote);
        Assert.AreEqual(fixture.InvoiceID, receipt.InvoiceId);
        Invoice parent = (await ReadMcpInvoiceAsync(fixture.BillerID, receipt.InvoiceId))!;
        Assert.IsNotNull(parent);
        Assert.IsNull(parent.Token);
        string beforeVersion = parent.ETag!;
        string actual = await services.GetRequiredService<HTMLFlow>().RunForBillerAsync(
            fixture.BillerID, fixture.Tenant, receipt.InvoiceId, default);
        string expected = preview.Html.Replace("Invoice preview", "Tax Invoice", StringComparison.Ordinal)
            .Replace("Preview &#x2014; not issued. Do not pay.", String.Empty, StringComparison.Ordinal)
            .Replace("Reference: Assigned when issued", "Reference: " + HtmlEncoder.Default.Encode(parent.Reference ?? ""), StringComparison.Ordinal)
            .Replace("PREVIEW TOTAL AMOUNT DUE", "TOTAL AMOUNT DUE", StringComparison.Ordinal);
        Assert.AreEqual(expected, actual, "Only the unallocated preview labels may differ from actual issued HTML.");
        Assert.AreEqual(beforeVersion, (await ReadMcpInvoiceAsync(fixture.BillerID, receipt.InvoiceId))!.ETag);
        Assert.IsNull((await ReadMcpInvoiceAsync(fixture.BillerID, receipt.InvoiceId))!.Token);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Independent_preparation_domains_cannot_observe_an_unpersisted_invoice()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        IServiceProvider services = host!.Services;
        Biller biller = profiles[(fixture.Tenant, fixture.BillerID)];
        Billee? billee = await services.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(fixture.BillerID), Billee.BuildRowKey(fixture.BilleeID));
        Assert.IsNotNull(billee);
        using IServiceScope scope = services.CreateScope();
        IDomainRepository<InvoiceDomain, Invoice> first = scope.ServiceProvider.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        IDomainRepository<InvoiceDomain, Invoice> second = scope.ServiceProvider.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        Assert.AreNotSame(first, second, "Each transient preparation must own its unit-of-work cache.");
        Invoice unpersisted = Invoice.BuildNew(fixture.InvoiceID, biller, billee);
        unpersisted.ClaimMcpOperation(Guid.NewGuid());
        InvoiceDomain draft = await first.BuildAsync(unpersisted);
        Assert.IsNotNull(await draft.TryGetEntityAsync());
        // Characterize the pinned framework at the exact pre-persistence point;
        // forceLoad removes the instance entry, not the partition's built domain.
        InvoiceDomain shared = await first.GetAsync(Invoice.BuildPartitionKey(fixture.BillerID),
            Invoice.BuildRowKey(fixture.InvoiceID), forceLoad: true);
        Assert.AreSame(draft, shared, "The pinned framework exposes its own uncommitted domain within this unit of work.");
        Assert.IsNotNull(await shared.TryGetEntityAsync());
        Assert.IsNull(await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID));
        InvoiceDomain independent = await second.GetAsync(Invoice.BuildPartitionKey(fixture.BillerID),
            Invoice.BuildRowKey(fixture.InvoiceID), forceLoad: true);
        Assert.AreNotSame(draft, independent);
        Assert.IsNull(await independent.TryGetEntityAsync());
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Distinct_operations_at_the_same_millisecond_get_distinct_invoices_and_never_replace_a_legacy_invoice()
    {
        // Exercise the same in-process flow concurrently, not merely two isolated
        // requests. The factory barrier holds both after selecting the same free
        // allocation and before either may begin conditional preparation.
        for (int round = 0; round < 8; round++)
        {
            IssueInvoiceRequest fixture = await IssueFixtureAsync();
            IServiceProvider services = host!.Services;
            IssueFlow legacyIssuer = services.GetRequiredService<IssueFlow>();
            await RunWithScopedPilot("prod", () => legacyIssuer.RunAsync(fixture, null, default));
            Invoice? original = await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID);
            Assert.IsNotNull(original);
            using Barrier preparationBarrier = new(2);
            int preparationCalls = 0;
            InvoiceMcpIssueFlow flow = NewMcpIssueFlow(services, new IssueTestClock(Invoice.ParseID(fixture.InvoiceID)),
                CreateIssuer);
            InvoiceIssueInput input = new(fixture.BilleeID, [new("Synthetic service", null, 100, 1)]);
            InvoiceIssueQuote quote = await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
            Assert.AreEqual(0, preparationCalls, "Preview must not construct an issuance flow.");
            await RunWithScopedPilot("test", async () =>
            {
                Guid firstId = Guid.NewGuid();
                Guid secondId = Guid.NewGuid();
                InvoiceIssueReceipt[] both = await Task.WhenAll(
                    Task.Run(() => RunAsync(firstId)), Task.Run(() => RunAsync(secondId)));
                CollectionAssert.AreEquivalent(new[] { fixture.InvoiceID - 1, fixture.InvoiceID - 2 },
                    both.Select(result => result.InvoiceId).ToArray());
                Assert.AreEqual(original.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))?.ETag);
                Assert.AreEqual(3, preparationCalls, "The two simultaneous contenders and one slot retry use fresh preparations.");
                await AssertOwnedAsync(both[0], firstId);
                await AssertOwnedAsync(both[1], secondId);
                Assert.AreEqual(both[0], await RunAsync(firstId));
                Assert.AreEqual(both[1], await RunAsync(secondId));
                Assert.AreEqual(3, preparationCalls, "Completed exact retries must not prepare again.");
                Assert.IsEmpty(messages);
            });

            IssueFlow CreateIssuer()
            {
                int ordinal = Interlocked.Increment(ref preparationCalls);
                if (ordinal <= 2 && !preparationBarrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Both synthetic contenders must reach preparation before continuing.");
                return services.GetRequiredService<IssueFlow>();
            }

            Task<InvoiceIssueReceipt> RunAsync(Guid op) => flow.IssueAsync(fixture.BillerID, fixture.Tenant,
                fixture.BillerID, op, input, quote.DueBy, quote.ReviewRevision, default);

            async Task AssertOwnedAsync(InvoiceIssueReceipt receipt, Guid operation)
            {
                Invoice? saved = await ReadMcpInvoiceAsync(fixture.BillerID, receipt.InvoiceId);
                Assert.IsNotNull(saved);
                Assert.IsTrue(saved.OwnedByMcpOperation(fixture.BillerID, fixture.Tenant, receipt.InvoiceId, operation));
                Assert.AreEqual(InvoiceItemLayout.BillerScoped, saved.GetItemLayout());
                InvoiceItem[] items = await services.GetRequiredService<InvoiceItemStore>().ReadAsync(saved, default).ToArrayAsync();
                Assert.HasCount(1, items);
                Assert.AreEqual("Synthetic service", items[0].Subject);
                Assert.IsNull(saved.Token);
            }
        }
    }

    [TestMethod]
    public async Task Concurrent_exact_operation_writes_one_invoice_and_reopens_the_same_receipt_after_completion()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        IServiceProvider services = host!.Services;
        InvoiceMcpIssueFlow flow = NewMcpIssueFlow(services, new IssueTestClock(Invoice.ParseID(fixture.InvoiceID)));
        InvoiceIssueInput input = new(fixture.BilleeID, [new("Synthetic service", null, 100, 1)]);
        InvoiceIssueQuote quote = await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
        Guid operation = Guid.NewGuid();
        await RunWithScopedPilot("test", async () =>
        {
            InvoiceIssueReceipt?[] results = await Task.WhenAll(AttemptAsync(), AttemptAsync());
            InvoiceIssueReceipt winner = results.OfType<InvoiceIssueReceipt>().First();
            Assert.IsTrue(results.All(entry => entry == null || entry == winner));
            Assert.AreEqual(winner, await RunAsync());
            Invoice[] invoices = await services.GetRequiredService<IRepository<Invoice>>()
                .GetAsync(Invoice.BuildPartitionKey(fixture.BillerID)).ToArrayAsync();
            Assert.HasCount(1, invoices);
            Assert.AreEqual(winner.InvoiceId, invoices.Single().GetID());
            Assert.IsEmpty(messages);

            async Task<InvoiceIssueReceipt?> AttemptAsync()
            {
                try
                {
                    return await RunAsync();
                }
                catch (ApplicationException ex) when (ex.ErrorCode == 409)
                {
                    return null; // The existing preparation may still be running; do not generate a new operation ID.
                }
            }
        });

        Task<InvoiceIssueReceipt> RunAsync() => flow.IssueAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
            operation, input, quote.DueBy, quote.ReviewRevision, default);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Mcp_line_order_survives_storage_html_notification_and_exact_retry(bool legacyOperation)
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        IServiceProvider services = host!.Services;
        InvoiceMcpIssueFlow flow = NewMcpIssueFlow(services, new IssueTestClock(Invoice.ParseID(fixture.InvoiceID)));
        string[] submitted = "LKJIHGFEDCBA".Select(label => $"Synthetic example {label}").ToArray();
        InvoiceIssueInput input = new(fixture.BilleeID,
            submitted.Select(name => new InvoiceDraftItem(name, null, 100, 1)).ToArray(),
            Invoice.ParseID(fixture.InvoiceID).AddDays(7));
        InvoiceIssueQuote quote = await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
        Guid operation = Guid.NewGuid();
        if (legacyOperation)
        {
            InvoiceIssueOperation pending = LegacyWireFixture.OldOperation(fixture.BillerID, fixture.Tenant, fixture.BillerID,
                operation, fixture.InvoiceID, 1, input, quote, complete: false);
            typeof(InvoiceIssueOperation).GetProperty(nameof(InvoiceIssueOperation.ETag))!.SetValue(pending, null);
            await services.GetRequiredService<IRepository<InvoiceIssueOperation>>().CreateAsync([pending], replaceIfExist: false);
        }
        await RunWithScopedPilot("test", async () =>
        {
            InvoiceIssueReceipt issued = await RunAsync();
            Assert.IsEmpty(messages, "MCP issue itself cannot send a notification.");
            Assert.AreEqual(1380L, issued.Quote.GrandTotalCents);
            Invoice? parent = await ReadMcpInvoiceAsync(fixture.BillerID, issued.InvoiceId);
            Assert.IsNotNull(parent);
            InvoiceItem[] stored = await services.GetRequiredService<InvoiceItemStore>().ReadAsync(parent, default).ToArrayAsync();
            string[] storageOrder = legacyOperation
                ? Enumerable.Range(0, submitted.Length).OrderBy(index => (index + 1).ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal)
                    .Select(index => submitted[index]).ToArray()
                : submitted;
            CollectionAssert.AreEqual(storageOrder, stored.Select(line => line.Subject).ToArray());
            StorageKey key = InvoiceIssueOperation.Key(fixture.BillerID, operation);
            InvoiceIssueOperation? saved = await services.GetRequiredService<IRepository<InvoiceIssueOperation>>()
                .RetrieveAsync(key.PartitionKey, key.RowKey);
            Assert.IsNotNull(saved);
            Assert.AreEqual(legacyOperation ? 1 : 2, saved.Version);
            Assert.AreEqual(legacyOperation ? 1L : 1001L, stored[0].ID);

            InvoiceBrowseDetails browser = await services.GetRequiredService<InvoiceBrowseFlow>()
                .GetAsync(fixture.BillerID, fixture.Tenant, issued.InvoiceId, default);
            Assert.AreEqual(InvoiceBrowseLineStatus.Verified, browser.LineStatus);
            CollectionAssert.AreEqual(submitted, browser.Lines!.Select(line => line.Subject).ToArray());

            string html = await services.GetRequiredService<HTMLFlow>().RunForDebugAsync(fixture.BillerID, issued.InvoiceId, default);
            int previous = -1;
            foreach (string subject in storageOrder)
            {
                int current = html.IndexOf(subject, StringComparison.Ordinal);
                Assert.IsTrue(current > previous, $"Rendered line {subject} is absent or out of order.");
                previous = current;
            }

            // This host's notification broker only records synthetic messages in memory.
            EmailFlow email = services.GetRequiredService<EmailFlow>();
            await email.RunAsync(fixture.BillerID, issued.InvoiceId, default);
            await email.RunAsync(fixture.BillerID, issued.InvoiceId, default);
            Assert.HasCount(2, messages);
            Assert.AreEqual(messages[0].ID, messages[1].ID);
            string payload = JsonSerializer.Serialize(messages[0].Value);
            Assert.AreEqual(payload, JsonSerializer.Serialize(messages[1].Value));
            using JsonDocument lines = JsonDocument.Parse(JsonSerializer.Serialize(messages[0].Value!.Parameters["INVOICE_ITEM"]));
            CollectionAssert.AreEqual(storageOrder, lines.RootElement.EnumerateArray().Select(line => line.GetProperty("SUBJECT").GetString()).ToArray());
            Assert.AreEqual(issued, await RunAsync());
        });

        Task<InvoiceIssueReceipt> RunAsync() => flow.IssueAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
            operation, input, quote.DueBy, quote.ReviewRevision, default);
    }

    [TestMethod]
    public async Task Prod_equivalent_new_mcp_issue_is_scoped_while_http_and_queue_remain_legacy()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        IssueInvoiceRequest legacy = await NewRequest();
        IssueInvoiceRequest queued = await NewRequest();
        IServiceProvider services = host!.Services;
        IssueFlow issuer = services.GetRequiredService<IssueFlow>();
        legacy.InvoiceID = fixture.InvoiceID;
        legacy.InvoiceItems[0].Invoice = Invoice.ParseID(fixture.InvoiceID);
        Billee? embedded = await services.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(queued.BillerID), Billee.BuildRowKey(queued.BilleeID));
        Assert.IsNotNull(embedded);
        IssueInvoiceCommand command = new()
        {
            InvoiceID = queued.InvoiceID - 10,
            Tenant = queued.Tenant,
            BillerID = queued.BillerID,
            BilleeID = queued.BilleeID,
            InvoiceItems = queued.InvoiceItems,
            Billee = embedded,
        };
        command.InvoiceItems[0].Invoice = Invoice.ParseID(command.InvoiceID);
        await RunWithScopedPilot("prod", async () =>
        {
            services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Niobium.Invoicing.Options.BillingOptions>>()
                .Value.UseBillerScopedItemsForNewInvoices = false;
            Assert.IsFalse(services.GetRequiredService<InvoiceItemStore>().UseBillerScopedItemsForNewInvoices);
            await issuer.RunAsync(legacy, null, default);
            await issuer.RunAsync(command, command.Billee, default);
            Invoice? legacyParent = await ReadMcpInvoiceAsync(legacy.BillerID, legacy.InvoiceID);
            Invoice? queueParent = await ReadMcpInvoiceAsync(command.BillerID, command.InvoiceID);
            Assert.IsNotNull(legacyParent);
            Assert.IsNotNull(queueParent);
            Assert.AreEqual(InvoiceItemLayout.Legacy, legacyParent.GetItemLayout());
            Assert.AreEqual(InvoiceItemLayout.Legacy, queueParent.GetItemLayout());
            InvoiceItem[] preserved = await services.GetRequiredService<InvoiceItemStore>().ReadAsync(legacyParent, default).ToArrayAsync();

            InvoiceMcpIssueFlow flow = NewMcpIssueFlow(services, new IssueTestClock(Invoice.ParseID(fixture.InvoiceID)));
            InvoiceIssueInput input = new(fixture.BilleeID, [new("Synthetic isolated MCP line", null, 100, 1)]);
            InvoiceIssueQuote quote = await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
            Guid operation = Guid.NewGuid();
            InvoiceIssueReceipt issued = await RunAsync();
            Assert.AreEqual(legacy.InvoiceID, issued.InvoiceId);
            Invoice? parent = await ReadMcpInvoiceAsync(fixture.BillerID, issued.InvoiceId);
            Assert.IsNotNull(parent);
            Assert.AreEqual(InvoiceItemLayout.BillerScoped, parent.GetItemLayout());
            InvoiceItem[] scoped = await services.GetRequiredService<InvoiceItemStore>().ReadAsync(parent, default).ToArrayAsync();
            Assert.AreEqual("Synthetic isolated MCP line", scoped.Single().Subject);
            InvoiceItem[] retained = await services.GetRequiredService<InvoiceItemStore>().ReadAsync(legacyParent, default).ToArrayAsync();
            Assert.AreEqual(preserved.Single().ETag, retained.Single().ETag);
            Assert.AreEqual(preserved.Single().Subject, retained.Single().Subject);
            Assert.AreEqual(issued, await RunAsync());
            Assert.IsEmpty(messages);

            IRepository<InvoiceIssueOperation> records = services.GetRequiredService<IRepository<InvoiceIssueOperation>>();
            StorageKey key = InvoiceIssueOperation.Key(fixture.BillerID, operation);
            InvoiceIssueOperation? copy = await records.RetrieveAsync(key.PartitionKey, key.RowKey);
            Assert.IsNotNull(copy);
            await records.DeleteAsync([copy], preconditionCheck: true);
            await records.CreateAsync([copy], replaceIfExist: false);
            Assert.AreEqual(issued, await RunAsync());
            Assert.AreEqual(parent.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, issued.InvoiceId))!.ETag);
            Assert.HasCount(1, await services.GetRequiredService<IRepository<Invoice>>()
                .GetAsync(Invoice.BuildPartitionKey(fixture.BillerID)).ToArrayAsync());
            Assert.IsEmpty(messages);

            Task<InvoiceIssueReceipt> RunAsync() => flow.IssueAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
                operation, input, quote.DueBy, quote.ReviewRevision, default);
        });
    }

    private static InvoiceMcpIssueFlow NewMcpIssueFlow(IServiceProvider services, TimeProvider clock, Func<IssueFlow>? createIssuer = null) => new(
        new InvoiceIssueOperationDomain(services.GetRequiredService<IRepository<InvoiceIssueOperation>>(),
            services.GetRequiredService<IRepository<Invoice>>(), clock),
        services.GetRequiredService<IRepository<Billee>>(), services.GetRequiredService<IProfileService<Biller>>(),
        services.GetRequiredService<BilleeDirectoryFlow>(),
        createIssuer ?? (() => services.GetRequiredService<IssueFlow>()), clock);

    private static async Task<IssueInvoiceRequest> IssueFixtureAsync()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        IRepository<BillerHome> homes = host!.Services.GetRequiredService<IRepository<BillerHome>>();
        await homes.CreateAsync([BillerHome.For(new(fixture.Tenant, fixture.BillerID))]);
        return fixture;
    }

    private static Task<Invoice?> ReadMcpInvoiceAsync(Guid biller, long invoiceId) => host!.Services
        .GetRequiredService<IRepository<Invoice>>().RetrieveAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceId));

    private sealed class IssueTestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
