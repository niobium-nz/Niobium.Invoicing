using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Domains;

public partial class InvoiceDomain
{
    internal async Task<InvoiceItem[]> ReadOwnedItemsAsync(Guid biller, Guid tenant, long invoiceID,
        CancellationToken cancellationToken)
    {
        Invoice invoice = await GetEntityAsync(cancellationToken);
        VerifyOwner(invoice, tenant, biller);
        InvoiceLifecycleSnapshot lifecycle = Lifecycle(invoice);
        RequireVisible(lifecycle);
        if (invoice.GetID() != invoiceID)
            throw new ApplicationException(InternalError.NotFound, "Invoice was not found.");
        if (lifecycle.Preparation is not (InvoicePreparationStage.Ready or InvoicePreparationStage.Frozen))
            throw Conflict("Invoice line preparation is not complete.");

        if (InvoiceItemStore.GetLayout(invoice) != InvoiceItemLayout.BillerScoped)
            throw Conflict("This endpoint requires the biller-scoped invoice layout.");

        InvoiceItem[] lines = await historyItems.ReadAsync(invoice, cancellationToken).ToArrayAsync(cancellationToken);
        if (lines.Length == 0 || lines.Any(line => line.GetInvoiceID() != invoiceID)
            || !invoice.MatchesIssuanceFingerprint(InvoiceContent.Fingerprint(invoice, lines)))
            throw Conflict("The selected lines do not match the committed invoice preparation.");
        // Preparation claims and completed line replacements change the parent ETag.
        // A concurrent transition must not produce a successful mixed-version read.
        Invoice? current = await Repository.RetrieveAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceID),
            cancellationToken: cancellationToken);
        if (current == null)
            throw new ApplicationException(InternalError.NotFound, "Invoice was not found.");
        VerifyOwner(current, tenant, biller);
        RequireVisible(Lifecycle(current));
        if (String.IsNullOrWhiteSpace(invoice.ETag) || invoice.ETag == "*" || current.ETag != invoice.ETag)
            throw Conflict("The invoice changed while reading its lines. Read it again.");

        return [.. lines.OrderBy(line => line.ID).Select(line => new InvoiceItem
        {
            Invoice = line.Invoice,
            ID = line.ID,
            Subject = line.Subject,
            Description = line.Description,
            UnitPriceCurrency = line.UnitPriceCurrency,
            UnitPriceCents = line.UnitPriceCents,
            Quantity = line.Quantity,
            LineTotalCurrency = line.LineTotalCurrency,
            LineTotalCents = line.LineTotalCents,
        })];
    }
}
