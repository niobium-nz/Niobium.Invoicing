using Niobium.Invoicing.Billees;
using Niobium.Profile;

namespace Niobium.Invoicing.Flows;

public sealed record InvoiceDraftLine(long UnitPriceCents, int Quantity);

public sealed record InvoiceDraftPreview(string Currency, long SubtotalCents, long TaxCents, long GrandTotalCents,
    DateTimeOffset DueBy);

/// <summary>Calculates a new draft using the same party and billing rules as issuance.</summary>
public sealed class InvoiceDraftPreviewFlow(IProfileService<Biller> profiles, IRepository<Billee> billees,
    TimeProvider clock, BilleeDisablementStore disablements) : IFlow
{
    internal const int MaximumLines = 100;

    public async Task<InvoiceDraftPreview> RunAsync(Guid billerID, Guid tenant, Guid billeeID,
        IReadOnlyList<InvoiceDraftLine> lines, DateTimeOffset? dueBy, CancellationToken cancellationToken)
    {
        if (billerID == Guid.Empty || tenant == Guid.Empty || billeeID == Guid.Empty)
            throw new ApplicationException(InternalError.BadRequest, "Invoice draft identities are required.");
        if (lines == null || lines.Count is < 1 or > MaximumLines || lines.Any(line => line == null))
            throw new ApplicationException(InternalError.BadRequest, "An invoice draft needs between 1 and 100 lines.");

        Biller biller = await profiles.RetrieveAsync(tenant, billerID, cancellationToken: cancellationToken)
            ?? throw new ApplicationException(InternalError.NotFound, "Biller does not exist.");
        Billee billee = await billees.RetrieveAsync(Billee.BuildPartitionKey(billerID),
            Billee.BuildRowKey(billeeID), cancellationToken: cancellationToken)
            ?? throw new ApplicationException(InternalError.NotFound, "Billee does not exist.");

        await disablements.RequireNewUseAsync(billerID, billeeID, billee, cancellationToken);
        long invoiceID = Invoice.ParseID(clock.GetUtcNow());
        DateTimeOffset issuedAt = Invoice.ParseID(invoiceID);
        IssueInvoiceRequest request = new()
        {
            InvoiceID = invoiceID,
            BillerID = billerID,
            Tenant = tenant,
            BilleeID = billeeID,
            DueBy = dueBy,
            InvoiceItems = [.. lines.Select((line, index) => new InvoiceItem
            {
                Invoice = issuedAt,
                ID = index + 1,
                Subject = String.Empty,
                UnitPriceCurrency = billee.Currency,
                LineTotalCurrency = billee.Currency,
                UnitPriceCents = line.UnitPriceCents,
                Quantity = line.Quantity,
            })],
        };
        InvoiceValidation.ValidateParties(request, biller, billee);
        Invoice snapshot = Invoice.BuildNew(invoiceID, biller, billee);
        snapshot.DueBy = issuedAt.AddDays(7);
        InvoiceValidation.Totals totals = InvoiceValidation.ValidateAndCalculate(request, snapshot, request.InvoiceItems);
        return new InvoiceDraftPreview(snapshot.GrandTotalCurrency, totals.Subtotal, totals.Tax, totals.GrandTotal, totals.DueBy);
    }
}
