using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Domains;

public partial class InvoiceDomain
{
    internal async Task<InvoiceBrowseDetails> BrowseAsync(Guid biller, Guid tenant, long invoiceId, CancellationToken cancellationToken)
        => (await BrowseCoreAsync(biller, tenant, invoiceId, cancellationToken)).Details;

    internal async Task<InvoiceApplicationDetails> BrowseApplicationAsync(Guid biller, Guid tenant, long invoiceId,
        CancellationToken cancellationToken)
    {
        var (invoice, details) = await BrowseCoreAsync(biller, tenant, invoiceId, cancellationToken);
        return new(details, invoice.Culture, invoice.TimeZone, invoice.SubtotalCurrency,
            invoice.TaxCurrency, invoice.SettledCents, invoice.Particulars, invoice.TaxKind);
    }

    private async Task<(Invoice Invoice, InvoiceBrowseDetails Details)> BrowseCoreAsync(Guid biller, Guid tenant,
        long invoiceId, CancellationToken cancellationToken)
    {
        Invoice invoice = await GetEntityAsync(cancellationToken);
        VerifyOwner(invoice, tenant, biller);
        InvoiceBrowseSummary? summary = ProjectVisible(invoice);
        if (summary == null || summary.InvoiceId != invoiceId)
            throw new ApplicationException(InternalError.NotFound, "Invoice was not found.");

        InvoiceItem[]? verified = await ReadVerifiedBrowseLinesAsync(invoice, cancellationToken);
        InvoiceBrowseLine[]? lines = verified?.Select(line => new InvoiceBrowseLine(line.ID, line.Subject, line.Description,
            line.Quantity, line.UnitPriceCurrency, line.UnitPriceCents, line.LineTotalCurrency, line.LineTotalCents)).ToArray();

        // A shared legacy item partition can contain another biller's lines under
        // the same invoice ID. A read never treats those mutable rows as evidence.
        InvoiceBrowseDetails details = new(summary, invoice.BillerName, invoice.BillerBusinessID,
            new(invoice.BillerAddressLine1, invoice.BillerAddressLine2, invoice.BillerAddressSuburb, invoice.BillerAddressCity,
                invoice.BillerAddressState, invoice.BillerAddressCountry, invoice.BillerAddressZipcode),
            invoice.BilleeBusinessID,
            new(invoice.BilleeAddressLine1, invoice.BilleeAddressLine2, invoice.BilleeAddressSuburb, invoice.BilleeAddressCity,
                invoice.BilleeAddressState, invoice.BilleeAddressCountry, invoice.BilleeAddressZipcode),
            invoice.DueBy, invoice.InvoiceCycle, invoice.BillingPeriodStartDay, invoice.BillingPeriodEndDay, invoice.TaxRatePercentile,
            invoice.Reference, invoice.Terms, invoice.PaymentInstructions,
            lines == null ? InvoiceBrowseLineStatus.Unverified : InvoiceBrowseLineStatus.Verified, lines);
        return (invoice, details);
    }

    private async Task<InvoiceItem[]?> ReadVerifiedBrowseLinesAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        Guid? revision = invoice.ReadLifecycle()?.HistoryRevision;
        if (revision is not { } committed)
            return null;
        InvoiceHistoryDomain history = await LoadRevisionAsync(invoice, committed, cancellationToken);
        InvoiceRevisionSnapshot snapshot = await history.ReadSnapshotAsync(cancellationToken);
        return snapshot.LineEvidence == InvoiceLineEvidence.Verified && InvoiceRevision.MatchesInvoice(snapshot, invoice)
            ? snapshot.Lines.ToArray()
            : null;
    }

    internal static InvoiceBrowseSummary? ProjectVisible(Invoice invoice)
    {
        try
        {
            InvoiceLifecycleSnapshot? lifecycle = invoice.ReadLifecycle();
            if (lifecycle?.SoftDeletion != null)
                return null;
            InvoicePreparationStage preparation = lifecycle?.Preparation ?? invoice.GetPreparationStage();
            if (preparation is InvoicePreparationStage.Preparing or InvoicePreparationStage.Retryable)
                return null;
            return new(invoice.GetID(), invoice.Created, invoice.Billee, invoice.BilleeName, invoice.GrandTotalCurrency,
                invoice.SubtotalCents, invoice.TaxCents, invoice.GrandTotalCents, preparation, lifecycle?.Cancellation != null);
        }
        catch (InvalidOperationException)
        {
            // Do not expose a row whose visibility may depend on an unsupported state.
            return null;
        }
    }
}
