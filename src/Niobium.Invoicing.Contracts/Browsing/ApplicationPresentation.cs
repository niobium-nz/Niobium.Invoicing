namespace Niobium.Invoicing.Browsing;

/// <summary>Application list projection matching the biller-facing directory card, not a storage entity.</summary>
public sealed record BilleeApplicationCard(Guid BilleeId, string Name, string? BusinessID, string? AddressLine1,
    string? Email, string Currency, bool Disabled);

public sealed record BilleeApplicationPage(IReadOnlyList<BilleeApplicationCard> Billees, string? NextCursor);

/// <summary>Application invoice card preserves the original regional and amount presentation metadata.</summary>
public sealed record InvoiceApplicationCard(InvoiceBrowseSummary Summary, string Culture, string TimeZone,
    string SubtotalCurrency, string TaxCurrency);

public sealed record InvoiceApplicationPage(IReadOnlyList<InvoiceApplicationCard> Invoices, string? Continuation);

/// <summary>Owned committed invoice data needed for presentation and the existing normal issue workflow.
/// No physical keys, storage-only state, recipient token or computed write authority.</summary>
public sealed record InvoiceApplicationDetails(InvoiceBrowseDetails Details, string Culture, string TimeZone,
    string SubtotalCurrency, string TaxCurrency, long SettledCents, string? Particulars, int? TaxKind);
