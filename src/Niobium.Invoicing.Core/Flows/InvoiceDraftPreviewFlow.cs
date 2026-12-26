using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Profile;

namespace Niobium.Invoicing.Flows;

/// <summary>Calculates a new draft using the same party and billing rules as issuance.</summary>
public sealed class InvoiceDraftPreviewFlow(IProfileService<Biller> profiles, IRepository<Billee> billees,
    TimeProvider clock, BilleeDisablementStore disablements) : IFlow
{
    public async Task<InvoiceDraftPreview> RunAsync(Guid billerID, Guid tenant, Guid billeeID,
        IReadOnlyList<InvoiceDraftLine> lines, DateTimeOffset? dueBy, CancellationToken cancellationToken)
    {
        if (billerID == Guid.Empty || tenant == Guid.Empty || billeeID == Guid.Empty)
            throw new ApplicationException(InternalError.BadRequest, "Invoice draft identities are required.");
        if (lines == null || lines.Count is < 1 or > InvoicePlanning.MaximumLines || lines.Any(line => line == null))
            throw new ApplicationException(InternalError.BadRequest, "An invoice draft needs between 1 and 100 lines.");

        var parties = await InvoicePlanning.ReadPartiesAsync(profiles, billees, billerID, tenant, billeeID, cancellationToken);
        Biller biller = parties.Biller
            ?? throw new ApplicationException(InternalError.NotFound, "Biller does not exist.");
        Billee billee = parties.Billee
            ?? throw new ApplicationException(InternalError.NotFound, "Billee does not exist.");

        await disablements.RequireNewUseAsync(billerID, billeeID, billee, cancellationToken);
        long invoiceID = Invoice.ParseID(clock.GetUtcNow());
        // A draft estimate deliberately allows incomplete line descriptions and
        // requires no reviewed issuance reservation or BillerHome.
        InvoiceIssueInput estimate = new(billeeID,
            [.. lines.Select(line => new InvoiceDraftItem(String.Empty, null, line.UnitPriceCents, line.Quantity))], dueBy);
        InvoiceCommercialPlan plan = InvoicePlanning.Build(invoiceID, billerID, tenant, estimate, biller, billee,
            index => index + 1L);
        Invoice snapshot = plan.Snapshot;
        InvoiceValidation.Totals totals = plan.Totals;
        return new InvoiceDraftPreview(snapshot.GrandTotalCurrency, totals.Subtotal, totals.Tax, totals.GrandTotal, totals.DueBy);
    }
}
