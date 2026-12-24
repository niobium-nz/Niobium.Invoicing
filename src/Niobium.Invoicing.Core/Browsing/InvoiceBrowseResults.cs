using System.Text.Json.Serialization;

namespace Niobium.Invoicing.Browsing;

public sealed record InvoiceBrowseSummary(long InvoiceId, DateTimeOffset IssuedAt, Guid BilleeId, string BilleeName,
    string Currency, long SubtotalCents, long TaxCents, long GrandTotalCents, InvoicePreparationStage Preparation, bool Cancelled);

public sealed record InvoiceBrowsePage(IReadOnlyList<InvoiceBrowseSummary> Invoices, string? Continuation);

public sealed record InvoiceBrowseLine(long LineId, string Subject, string? Description, int Quantity,
    string UnitPriceCurrency, long UnitPriceCents, string LineTotalCurrency, long LineTotalCents);

[JsonConverter(typeof(JsonStringEnumConverter<InvoiceBrowseLineStatus>))]
public enum InvoiceBrowseLineStatus
{
    Verified,
    Unverified,
}

public sealed record InvoiceBrowseAddress(string? AddressLine1, string? AddressLine2, string? Suburb,
    string? City, string? State, string? Country, string? PostalCode);

public sealed record InvoiceBrowseDetails(InvoiceBrowseSummary Summary, string BillerName, string? BillerBusinessId,
    InvoiceBrowseAddress BillerAddress, string? BilleeBusinessId, InvoiceBrowseAddress BilleeAddress,
    DateTimeOffset? DueBy, int BillingCycle, DateTimeOffset? BillingPeriodStart, DateTimeOffset? BillingPeriodEnd,
    int TaxRatePercentile, string? Reference, string? Terms, string? PaymentInstructions,
    InvoiceBrowseLineStatus LineStatus, IReadOnlyList<InvoiceBrowseLine>? Lines)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceHtmlLink? HtmlView
    {
        get;
        init;
    }
}
