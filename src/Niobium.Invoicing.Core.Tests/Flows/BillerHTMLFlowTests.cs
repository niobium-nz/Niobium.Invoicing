using Moq;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class BillerHTMLFlowTests
{
    private static HTMLFlow Flow(IssuanceScenario s)
    {
        GenericDomainRepository<InvoiceDomain, Invoice> domains = new(() =>
            new(Microsoft.Extensions.Options.Options.Create(s.Options), new(() => s.InvoiceRepo.Object), [], s.History.Domains(),
                s.ItemStore, s.Clock, s.PaymentRecords.Payments.Object, s.PaymentRecords.Postings.Object, s.PaymentRecords.Index.Object),
            new(() => s.InvoiceRepo.Object));
        return new(domains, s.ItemStore);
    }

    [TestMethod]
    public async Task Owned_actual_html_uses_committed_verified_data_not_legacy_partition_and_no_recipient_token()
    {
        IssuanceScenario s = new();
        s.Request.Terms = "Synthetic exact terms";
        await s.RunAsync();
        int invoiceWrites = s.InvoiceWrites, itemWrites = s.ItemWrites, historyCount = s.History.Revisions.Count;
        s.ItemRepo.Invocations.Clear();
        s.Items[0].Subject = "Unverified other biller line";
        s.Billee.Name = "Changed directory name";
        Assert.IsNull(s.Stored!.Token);
        string html = await Flow(s).RunForBillerAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default);
        StringAssert.Contains(html, "Tax Invoice");
        StringAssert.Contains(html, "Synthetic billee");
        StringAssert.Contains(html, "Synthetic service");
        StringAssert.Contains(html, "Synthetic exact terms");
        Assert.DoesNotContain("Unverified other biller line", html);
        Assert.DoesNotContain("Changed directory name", html);
        Assert.DoesNotContain("Preview", html);
        Assert.AreEqual(invoiceWrites, s.InvoiceWrites);
        Assert.AreEqual(itemWrites, s.ItemWrites);
        Assert.AreEqual(historyCount, s.History.Revisions.Count);
        Assert.IsNull(s.Stored.Token);
        Assert.IsEmpty(s.Messages);
        s.ItemRepo.VerifyNoOtherCalls();
        // Ownership-only rendering must not create a token accepted by public viewing.
        var denied = await Assert.ThrowsExactlyAsync<ApplicationException>(
            () => Flow(s).RunAsync(s.Request.BillerID, s.Request.InvoiceID, "arbitrary", default));
        Assert.AreEqual(403, denied.ErrorCode);
    }

    [TestMethod]
    public async Task Cancelled_and_payment_balance_render_the_same_as_saved_invoice()
    {
        IssuanceScenario paid = new();
        await paid.RunAsync();
        await paid.Domain().RecordPaymentAsync(paid.Request.Tenant, paid.Request.BillerID, new()
        {
            Operation = Guid.NewGuid(), AmountCents = 1000, Currency = "NZD",
            OccurredAt = DateTimeOffset.UtcNow, Reason = "Synthetic receipt", Evidence = "Synthetic"
        });
        int writes = paid.InvoiceWrites;
        string paidHtml = await Flow(paid).RunForBillerAsync(paid.Request.BillerID, paid.Request.Tenant, paid.Request.InvoiceID, default);
        StringAssert.Contains(paidHtml, new Niobium.Finance.Amount(10500, "NZD").ToString());
        Assert.AreEqual(writes, paid.InvoiceWrites);

        IssuanceScenario cancelled = new();
        await cancelled.RunAsync();
        await cancelled.Domain().CancelAsync(cancelled.Request.Tenant, cancelled.Request.BillerID,
            new() { Operation = Guid.NewGuid(), Reason = "Synthetic cancellation" }, cancelled.Clock.GetUtcNow());
        writes = cancelled.InvoiceWrites;
        string cancelledHtml = await Flow(cancelled).RunForBillerAsync(cancelled.Request.BillerID,
            cancelled.Request.Tenant, cancelled.Request.InvoiceID, default);
        StringAssert.Contains(cancelledHtml, "Cancelled");
        StringAssert.Contains(cancelledHtml, "Not payable");
        StringAssert.Contains(cancelledHtml, "This invoice is cancelled. No payment is requested.");
        Assert.DoesNotContain("Payment is due by:", cancelledHtml);
        Assert.AreEqual(writes, cancelled.InvoiceWrites);
    }

    [TestMethod]
    public async Task Wrong_owner_wrong_tenant_deleted_unverified_and_changed_parent_never_render()
    {
        IssuanceScenario s = new();
        await s.RunAsync();
        Guid wrong = Guid.NewGuid();
        s.InvoiceRepo.Setup(r => r.RetrieveAsync(Invoice.BuildPartitionKey(wrong), Invoice.BuildRowKey(s.Request.InvoiceID),
            It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(s.Stored);
        var wrongOwner = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            Flow(s).RunForBillerAsync(wrong, s.Request.Tenant, s.Request.InvoiceID, default));
        Assert.AreEqual(403, wrongOwner.ErrorCode);
        var wrongTenant = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            Flow(s).RunForBillerAsync(s.Request.BillerID, wrong, s.Request.InvoiceID, default));
        Assert.AreEqual(403, wrongTenant.ErrorCode);

        int reads = 0;
        s.BeforeInvoiceRead = () => { if (++reads == 2) s.Stored!.ETag = "concurrent-parent-version"; };
        var changed = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            Flow(s).RunForBillerAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default));
        Assert.AreEqual(409, changed.ErrorCode);
        s.BeforeInvoiceRead = null;

        // A parent edited outside the committed history writer cannot disclose a stale line snapshot.
        s.Stored!.Terms = "Unverified external edit";
        var inconsistent = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            Flow(s).RunForBillerAsync(s.Request.BillerID, s.Request.Tenant, s.Request.InvoiceID, default));
        Assert.AreEqual(409, inconsistent.ErrorCode);

        IssuanceScenario noHistory = new();
        noHistory.Stored = Invoice.BuildNew(noHistory.Request.InvoiceID, noHistory.Biller, noHistory.Billee);
        noHistory.ItemRepo.Invocations.Clear();
        var unverified = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            Flow(noHistory).RunForBillerAsync(noHistory.Request.BillerID, noHistory.Request.Tenant, noHistory.Request.InvoiceID, default));
        Assert.AreEqual(409, unverified.ErrorCode);
        noHistory.ItemRepo.VerifyNoOtherCalls();

        IssuanceScenario archived = new();
        await archived.RunAsync();
        await archived.Domain().SoftDeleteAsync(archived.Request.Tenant, archived.Request.BillerID,
            new() { Operation = Guid.NewGuid(), Reason = "Synthetic archive" }, archived.Clock.GetUtcNow());
        var hidden = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            Flow(archived).RunForBillerAsync(archived.Request.BillerID, archived.Request.Tenant, archived.Request.InvoiceID, default));
        Assert.AreEqual(404, hidden.ErrorCode);
    }
}
