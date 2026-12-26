using System.Globalization;
using System.Text.Encodings.Web;
using Niobium.Invoicing.Domains;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Core.Tests.Drafts;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class InvoiceMcpIssueTests
{
    private static readonly DateTimeOffset IssuedAt = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(10, true)]
    [DataRow(100, false)]
    public async Task Draft_estimate_and_reviewed_quote_share_commercial_rules_without_issuing(int lineCount, bool explicitDue)
    {
        Fixture f = new();
        InvoiceIssueInput input = f.Input with
        {
            Lines = [.. Enumerable.Range(0, lineCount).Select(index => new InvoiceDraftItem(
                "Synthetic " + index.ToString(CultureInfo.InvariantCulture), null, 101 + index, 2))],
            DueBy = explicitDue ? IssuedAt.AddDays(14) : null,
        };
        InvoiceIssueQuote reviewed = await f.PreviewAsync(input);
        Mock<TimeProvider> clock = new();
        clock.Setup(c => c.GetUtcNow()).Returns(IssuedAt);
        InvoiceDraftPreviewFlow draft = new(f.Scenario.Profiles.Object, f.Scenario.BilleeRepo.Object, clock.Object,
            f.Scenario.Disablements);
        InvoiceDraftPreview estimate = await draft.RunAsync(f.Scenario.Request.BillerID, f.Scenario.Request.Tenant,
            input.BilleeId, [.. input.Lines.Select(line => new InvoiceDraftLine(line.UnitPriceCents, line.Quantity))],
            input.DueBy, CancellationToken.None);
        Assert.AreEqual(reviewed.Currency, estimate.Currency);
        Assert.AreEqual(reviewed.SubtotalCents, estimate.SubtotalCents);
        Assert.AreEqual(reviewed.TaxCents, estimate.TaxCents);
        Assert.AreEqual(reviewed.GrandTotalCents, estimate.GrandTotalCents);
        Assert.AreEqual(reviewed.DueBy, estimate.DueBy);
        Assert.AreEqual(input.DueBy ?? IssuedAt.AddDays(7), estimate.DueBy);
        Assert.AreEqual(0, f.PreparationCalls);
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
        Assert.IsEmpty(f.Scenario.Messages);
    }

    [TestMethod]
    public void Persisted_planning_contracts_are_channel_neutral()
    {
        Assert.AreEqual("Niobium.Invoicing", typeof(InvoiceIssueInput).Namespace);
        Assert.AreEqual("Niobium.Invoicing", typeof(InvoiceIssueQuote).Namespace);
        Assert.AreEqual("Niobium.Invoicing", typeof(InvoiceIssueReceipt).Namespace);
        Assert.AreEqual("Niobium.Invoicing", typeof(InvoicePlanning).Namespace);
        Assert.AreEqual(100, InvoicePlanning.MaximumLines);
    }

    [TestMethod]
    public async Task Preview_reuses_canonical_tax_and_revisions_change_when_billing_details_change()
    {
        Fixture f = new();
        InvoiceIssueQuote quote = await f.PreviewAsync();
        Assert.AreEqual("NZD", quote.Currency);
        Assert.AreEqual(10000L, quote.SubtotalCents);
        Assert.AreEqual(1500L, quote.TaxCents);
        Assert.AreEqual(11500L, quote.GrandTotalCents);
        Assert.AreEqual(IssuedAt.AddDays(7), quote.DueBy);
        Assert.AreEqual("Bank transfer", quote.PaymentInstructions);

        InvoiceIssueQuote terms = await f.PreviewAsync(f.Input with
        {
            Terms = "Different terms"
        });
        Assert.AreEqual(quote.GrandTotalCents, terms.GrandTotalCents);
        Assert.AreNotEqual(quote.ReviewRevision, terms.ReviewRevision);

        InvoiceIssueQuote equivalent = await f.PreviewAsync(f.Input with
        {
            DueBy = quote.DueBy.ToOffset(TimeSpan.FromHours(13))
        });
        Assert.AreEqual(quote, equivalent);
        Assert.AreEqual(0, f.PreparationCalls);
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Rendered_preview_reuses_review_quote_line_order_real_fields_and_exact_cent_totals_without_writes()
    {
        Fixture f = new();
        const string unsafeText = "Synthetic <script>alert('preview')</script> & details";
        f.Scenario.Biller.BusinessName = unsafeText;
        f.Scenario.Billee.Name = "Synthetic bill recipient";
        f.Scenario.Biller.AddressLine1 = "Issuer commercial address";
        f.Scenario.Billee.AddressLine1 = "Recipient commercial address";
        f.Scenario.Biller.Logo = "javascript:alert(1)";
        string[] subjects = "LKJIHGFEDCBA".Select(c => "Line " + c).ToArray();
        InvoiceIssueInput input = f.Input with
        {
            Lines = subjects.Select((name, index) => new InvoiceDraftItem(name,
                index == 0 ? unsafeText : "Details", 101, 2)).ToArray(),
            DueBy = IssuedAt.AddDays(14),
            Terms = "Preview terms <encoded>",
            PaymentInstructions = "Bank account shown here",
            InvoiceCycle = (int)InvoiceCycle.Range,
            BillingPeriodStart = IssuedAt.AddDays(-10),
            BillingPeriodEnd = IssuedAt,
        };
        InvoiceIssueQuote quote = await f.PreviewAsync(input);
        InvoiceRenderedPreview rendered = await f.RenderAsync(input);
        Assert.AreEqual(quote, rendered.Quote);
        Assert.AreEqual(2424L, quote.SubtotalCents);
        string html = rendered.Html;
        StringAssert.Contains(html, "Invoice preview");
        StringAssert.Contains(html, "Preview &#x2014; not issued. Do not pay.");
        StringAssert.Contains(html, "Reference: Assigned when issued");
        Assert.DoesNotContain(Invoice.ParseID(IssuedAt).ToString(CultureInfo.InvariantCulture), html);
        Assert.DoesNotContain("Tax Invoice", html);
        StringAssert.Contains(html, HtmlEncoder.Default.Encode(unsafeText));
        Assert.DoesNotContain(unsafeText, html);
        StringAssert.Contains(html, "Issuer commercial address");
        StringAssert.Contains(html, "Recipient commercial address");
        StringAssert.Contains(html, "Preview terms &lt;encoded&gt;");
        StringAssert.Contains(html, "Bank account shown here");
        StringAssert.Contains(html, "Billing Period:");
        StringAssert.Contains(html, "Payment is due by:");
        StringAssert.Contains(html, HtmlEncoder.Default.Encode(InvoiceContent.DisplayAmount(quote.SubtotalCents, quote.Currency, true)));
        StringAssert.Contains(html, HtmlEncoder.Default.Encode(InvoiceContent.DisplayAmount(quote.TaxCents, quote.Currency, true)));
        StringAssert.Contains(html, HtmlEncoder.Default.Encode(InvoiceContent.DisplayAmount(quote.GrandTotalCents, quote.Currency, true)));
        StringAssert.Contains(html, HtmlEncoder.Default.Encode(InvoiceContent.DisplayAmount(202L, quote.Currency, true)));
        Assert.DoesNotContain("javascript:alert(1)", html);
        int prior = -1;
        foreach (string subject in subjects)
        {
            int next = html.IndexOf(subject, StringComparison.Ordinal);
            Assert.IsTrue(next > prior);
            prior = next;
        }
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
        Assert.IsEmpty(f.Scenario.History.Revisions);
        Assert.IsEmpty(f.Scenario.Messages);
    }

    [TestMethod]
    public async Task Rendered_preview_rejects_invalid_ownership_without_persisting()
    {
        Fixture f = new();
        f.HasHome = false;
        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() => f.RenderAsync(f.Input));
        Assert.AreEqual(404, rejected.ErrorCode);
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
        Assert.IsEmpty(f.Scenario.Messages);
    }

    [TestMethod]
    [DataRow("disabled", 409)]
    [DataRow("unreserved", 404)]
    [DataRow("overflow", 400)]
    [DataRow("negative-price", 400)]
    [DataRow("period-order", 400)]
    public async Task Bad_or_unowned_inputs_fail_before_a_quote_or_persistence(string cause, int status)
    {
        Fixture f = new();
        InvoiceIssueInput input = f.Input;
        if (cause == "disabled")
            f.Scenario.Billee.DisabledAt = IssuedAt;
        if (cause == "unreserved")
            f.HasHome = false;
        if (cause == "overflow")
            input = input with
            {
                Lines = [new("Synthetic", null, long.MaxValue, 2)]
            };
        if (cause == "negative-price")
            input = input with
            {
                Lines = [new("Synthetic", null, -1, 1)]
            };
        if (cause == "period-order")
            input = input with
            {
                BillingPeriodStart = IssuedAt.AddDays(2),
                BillingPeriodEnd = IssuedAt
            };

        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() => f.PreviewAsync(input));
        Assert.AreEqual(status, rejected.ErrorCode);
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("billee address")]
    [DataRow("biller tax ID")]
    [DataRow("recipient contact")]
    public async Task Material_party_changes_at_unchanged_totals_require_new_review(string field)
    {
        Fixture f = new(scoped: true);
        InvoiceIssueQuote original = await f.PreviewAsync();
        switch (field)
        {
            case "billee address":
                f.Scenario.Billee.AddressLine1 = "42 Example Road";
                break;
            case "biller tax ID":
                f.Scenario.Biller.TaxID = "changed synthetic tax ID";
                break;
            case "recipient contact":
                f.Scenario.Billee.Email = "revised@example.invalid";
                break;
        }
        InvoiceIssueQuote revised = await f.PreviewAsync();
        Assert.AreEqual(original.GrandTotalCents, revised.GrandTotalCents);
        Assert.AreNotEqual(original.ReviewRevision, revised.ReviewRevision);
        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() => f.IssueAsync(original));
        Assert.AreEqual(409, rejected.ErrorCode);
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(false, 409)]
    [DataRow(true, 409)]
    public async Task Stale_tax_quote_cannot_reserve_an_operation_regardless_of_pilot(bool scoped, int status)
    {
        Fixture f = new(scoped);
        InvoiceIssueQuote quote = await f.PreviewAsync();
        f.Scenario.Biller.TaxRatePercentile = 0;
        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() => f.IssueAsync(quote));
        Assert.AreEqual(status, rejected.ErrorCode);
        f.Operations.Verify(r => r.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()),
            Times.Once);
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Existing_exact_receipt_can_be_returned_after_billee_and_directory_become_unavailable()
    {
        Fixture f = new();
        InvoiceIssueQuote quote = await f.PreviewAsync();
        InvoiceIssueInput normalized = f.Input with
        {
            DueBy = quote.DueBy
        };
        long id = Invoice.ParseID(IssuedAt);
        f.Stored = InvoiceIssueOperation.Begin(f.Biller, f.Group, f.Biller, f.Operation, id,
            InvoiceIssueOperation.ContentRevision(normalized, quote.ReviewRevision), quote).MarkCompleted();
        f.Scenario.Billee.DisabledAt = IssuedAt;
        f.Scenario.MissingBillee = true;
        f.HasHome = false;
        Assert.AreEqual(new InvoiceIssueReceipt(id, quote), await f.IssueAsync(quote));
        Assert.AreEqual(0, f.PreparationCalls);
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();

        ApplicationException otherGroup = await Assert.ThrowsExactlyAsync<ApplicationException>(
            () => f.IssueAsync(quote, group: Guid.NewGuid()));
        Assert.AreEqual(404, otherGroup.ErrorCode);
        ApplicationException different = await Assert.ThrowsExactlyAsync<ApplicationException>(
            () => f.IssueAsync(quote, f.Input with { Terms = "Different" }));
        Assert.AreEqual(409, different.ErrorCode);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Exact_old_operation_hash_and_completed_receipt_survive_canonical_rename(int version)
    {
        Fixture f = new(scoped: true);
        InvoiceIssueQuote quote = await f.PreviewAsync();
        var normalized = f.Input with { DueBy = quote.DueBy };
        long id = Invoice.ParseID(IssuedAt);
        var document = Invoice.BuildNew(id, f.Scenario.Biller, f.Scenario.Billee);
        string oldReview = LegacyWireFixture.ReviewRevision(f.Biller, f.Group, LegacyWireFixture.OldInput.From(normalized),
            LegacyWireFixture.OldQuote.From(quote with { ReviewRevision = "" }), document);
        Assert.AreEqual(oldReview, quote.ReviewRevision);
        string oldContent = LegacyWireFixture.ContentRevision(LegacyWireFixture.OldInput.From(normalized), oldReview);
        Assert.AreEqual(oldContent, InvoiceIssueOperation.ContentRevision(normalized, quote.ReviewRevision));
        f.Stored = LegacyWireFixture.OldOperation(f.Biller, f.Group, f.Biller, f.Operation, id, version, normalized, quote, complete: true);
        // New records must retain the exact same private representation.
        var newRecord = InvoiceIssueOperation.Begin(f.Biller,f.Group,f.Biller,f.Operation,id,oldContent,quote);
        Assert.AreEqual(f.Stored.ReviewedQuote,newRecord.ReviewedQuote);
        f.Scenario.MissingBillee = true;
        f.HasHome = false;
        Assert.AreEqual(new InvoiceIssueReceipt(id, quote), await f.IssueAsync(quote));
        f.Operations.Verify(r => r.RetrieveAsync(f.Biller.ToString("D"),f.Operation.ToString("D"),null,It.IsAny<CancellationToken>()),Times.Once);
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
        Assert.IsEmpty(f.Scenario.Messages);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Old_inflight_operation_with_owned_ready_parent_completes_original_allocation(int version)
    {
        Fixture f = new(scoped: true);
        InvoiceIssueQuote quote = await f.PreviewAsync();
        long id = Invoice.ParseID(IssuedAt);
        f.Stored = LegacyWireFixture.OldOperation(f.Biller,f.Group,f.Biller,f.Operation,id,version,
            f.Input with{DueBy=quote.DueBy},quote,complete:false);
        Invoice ready=Invoice.BuildNew(id,f.Scenario.Biller,f.Scenario.Billee);
        ready.ClaimMcpOperation(f.Operation);
        ready.StoreLifecycle(InvoiceLifecycleSnapshot.Create(InvoicePreparationStage.Preparing));
        ready.IssuanceOperation = Guid.NewGuid().ToString("D");
        ready.ReferenceHistory(Guid.NewGuid());
        ready.SelectInitialBillerScopedItems();
        ready.SetPreparationStage(InvoicePreparationStage.Ready);
        f.Scenario.InvoiceRepo.Setup(r=>r.RetrieveAsync(Invoice.BuildPartitionKey(f.Biller),Invoice.BuildRowKey(id),
            null,It.IsAny<CancellationToken>())).ReturnsAsync(ready);
        f.Operations.Setup(r=>r.UpdateAsync(It.IsAny<IEnumerable<InvoiceIssueOperation>>(),true,false,It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<InvoiceIssueOperation>,bool,bool,CancellationToken>((rows,_,_,_)=>f.Stored=rows.Single())
            .Returns<IEnumerable<InvoiceIssueOperation>,bool,bool,CancellationToken>((rows,_,_,_)=>Task.FromResult(rows));
        Assert.AreEqual(new InvoiceIssueReceipt(id,quote),await f.IssueAsync(quote));
        Assert.IsTrue(f.Stored.Completed);
        Assert.AreEqual(id,f.Stored.InvoiceId);
        Assert.AreEqual(f.Operation,f.Stored.OperationId);
        Assert.AreEqual(version,f.Stored.Version);
        Assert.AreEqual(new InvoiceIssueReceipt(id,quote),await f.IssueAsync(quote));
        f.Operations.Verify(r=>r.UpdateAsync(It.IsAny<IEnumerable<InvoiceIssueOperation>>(),true,false,It.IsAny<CancellationToken>()),Times.Once);
        f.Operations.Verify(r=>r.RetrieveAsync(f.Biller.ToString("D"),f.Operation.ToString("D"),null,It.IsAny<CancellationToken>()),Times.Exactly(3));
        f.Operations.VerifyNoOtherCalls();
        f.Scenario.InvoiceRepo.Verify(r=>r.RetrieveAsync(Invoice.BuildPartitionKey(f.Biller),Invoice.BuildRowKey(id),
            null,It.IsAny<CancellationToken>()),Times.Once);
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
        Assert.IsEmpty(f.Scenario.Messages);
    }

    [TestMethod]
    public void Operation_marker_is_once_only_and_matches_all_owner_coordinates()
    {
        Fixture f = new(scoped: true);
        long id = Invoice.ParseID(IssuedAt);
        Invoice row = Invoice.BuildNew(id, f.Scenario.Biller, f.Scenario.Billee);
        Assert.IsFalse(row.OwnedByMcpOperation(f.Biller, f.Group, id, Guid.Empty));
        Assert.ThrowsExactly<ArgumentException>(() => row.ClaimMcpOperation(Guid.Empty));
        row.ClaimMcpOperation(f.Operation);
        row.ClaimMcpOperation(f.Operation);
        Assert.AreEqual(f.Operation.ToString("D"), row.McpIssueOperation);
        Assert.IsTrue(row.OwnedByMcpOperation(f.Biller, f.Group, id, f.Operation));
        Assert.IsFalse(row.OwnedByMcpOperation(Guid.NewGuid(), f.Group, id, f.Operation));
        Assert.IsFalse(row.OwnedByMcpOperation(f.Biller, Guid.NewGuid(), id, f.Operation));
        Assert.IsFalse(row.OwnedByMcpOperation(f.Biller, f.Group, id - 1, f.Operation));
        Assert.IsFalse(row.OwnedByMcpOperation(f.Biller, f.Group, id, Guid.NewGuid()));
        Assert.ThrowsExactly<InvalidOperationException>(() => row.ClaimMcpOperation(Guid.NewGuid()));
        Assert.AreEqual(f.Operation.ToString("D"), row.McpIssueOperation);
    }

    [TestMethod]
    public async Task A_lost_receipt_write_response_does_not_repeat_invoice_preparation()
    {
        Fixture f = new(scoped: true);
        InvoiceIssueQuote quote = await f.PreviewAsync();
        long id = Invoice.ParseID(IssuedAt);
        InvoiceIssueOperation pending = InvoiceIssueOperation.Begin(f.Biller, f.Group, f.Biller, f.Operation, id,
            InvoiceIssueOperation.ContentRevision(f.Input with
            {
                DueBy = quote.DueBy
            }, quote.ReviewRevision), quote);
        typeof(InvoiceIssueOperation).GetProperty(nameof(InvoiceIssueOperation.ETag))!.SetValue(pending, "synthetic-version");
        f.Stored = pending;
        Invoice ready = Invoice.BuildNew(id, f.Scenario.Biller, f.Scenario.Billee);
        ready.ClaimMcpOperation(f.Operation);
        ready.StoreLifecycle(InvoiceLifecycleSnapshot.Create(InvoicePreparationStage.Preparing));
        ready.IssuanceOperation = Guid.NewGuid().ToString("D");
        ready.ReferenceHistory(Guid.NewGuid());
        ready.SelectInitialBillerScopedItems();
        ready.SetPreparationStage(InvoicePreparationStage.Ready);
        f.Scenario.InvoiceRepo.Setup(r => r.RetrieveAsync(Invoice.BuildPartitionKey(f.Biller), Invoice.BuildRowKey(id),
            null, It.IsAny<CancellationToken>())).ReturnsAsync(ready);
        f.Operations.Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<InvoiceIssueOperation>>(), true, false,
            It.IsAny<CancellationToken>())).Callback<IEnumerable<InvoiceIssueOperation>, bool, bool, CancellationToken>(
                (entries, _, _, _) => f.Stored = entries.Single()).ThrowsAsync(new TimeoutException("Lost test response"));

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => f.IssueAsync(quote));
        Assert.AreEqual(new InvoiceIssueReceipt(id, quote), await f.IssueAsync(quote));
        f.Scenario.InvoiceRepo.Verify(r => r.RetrieveAsync(Invoice.BuildPartitionKey(f.Biller), Invoice.BuildRowKey(id),
            null, It.IsAny<CancellationToken>()), Times.Once);
        f.Scenario.InvoiceRepo.VerifyNoOtherCalls();
        f.Scenario.ItemRepo.VerifyNoOtherCalls();
        Assert.IsEmpty(f.Scenario.Messages);
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(9, 1)]
    [DataRow(10, 1001)]
    [DataRow(100, 1001)]
    public void New_operations_keep_amount_independent_line_order_for_every_storage_consumer(int count, int first)
    {
        long[] ids = Enumerable.Range(0, count).Select(index => InvoiceIssueOperation.OrderedLineId(index, count)).ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(first, count).Select(value => (long)value).ToArray(), ids);
        long[] rowOrder = ids.OrderBy(id => id.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(ids, rowOrder);
    }

    private sealed class Fixture
    {
        internal IssuanceScenario Scenario { get; } = new();
        internal Mock<IRepository<InvoiceIssueOperation>> Operations { get; } = new(MockBehavior.Strict);
        internal InvoiceIssueOperation? Stored
        {
            get; set;
        }
        internal bool HasHome { get; set; } = true;
        internal int PreparationCalls { get; private set; }
        internal Guid Operation { get; } = Guid.NewGuid();
        internal Guid Biller => Scenario.Request.BillerID;
        internal Guid Group => Scenario.Request.Tenant;
        internal InvoiceIssueInput Input
        {
            get;
        }
        private readonly InvoiceMcpIssueFlow flow;

        internal Fixture(bool scoped = false)
        {
            Input = new(Scenario.Billee.ID, [new("Synthetic work", "Synthetic service", 5000, 2)]);
            Mock<TimeProvider> clock = new();
            clock.Setup(c => c.GetUtcNow()).Returns(IssuedAt);
            Mock<IRepository<BillerHome>> homes = new(MockBehavior.Strict);
            BillerHome home = BillerHome.For(new(Group, Biller));
            homes.Setup(r => r.RetrieveAsync(home.UserPrefix, BillerHome.BuildRowKey(Biller), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => HasHome ? home : null);
            Operations.Setup(r => r.RetrieveAsync(Biller.ToString("D"), Operation.ToString("D"), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Stored);
            Scenario.Options.UseBillerScopedItemsForNewInvoices = scoped;
            flow = new(new InvoiceIssueOperationDomain(Operations.Object, Scenario.InvoiceRepo.Object, clock.Object),
                Scenario.BilleeRepo.Object, Scenario.Profiles.Object,
                new BilleeDirectoryFlow(Scenario.BilleeRepo.Object, homes.Object, clock.Object,
                    Microsoft.Extensions.Options.Options.Create(Scenario.Options), Scenario.Disablements), CreateIssuer, clock.Object);
        }

        private IssueFlow CreateIssuer()
        {
            PreparationCalls++;
            return Scenario.CreateFlow();
        }

        internal Task<InvoiceIssueQuote> PreviewAsync(InvoiceIssueInput? input = null)
            => flow.PreviewAsync(Biller, Group, input ?? Input, default);

        internal Task<InvoiceRenderedPreview> RenderAsync(InvoiceIssueInput? input = null)
            => flow.RenderPreviewAsync(Biller, Group, input ?? Input, default);

        internal Task<InvoiceIssueReceipt> IssueAsync(InvoiceIssueQuote quote, InvoiceIssueInput? input = null, Guid? group = null)
            => flow.IssueAsync(Biller, group ?? Group, Biller, Operation, input ?? Input, quote.DueBy, quote.ReviewRevision, default);
    }
}
