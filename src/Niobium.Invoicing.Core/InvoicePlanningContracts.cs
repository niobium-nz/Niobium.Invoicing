using System.Text.Json.Serialization;
using Niobium.Invoicing.Drafts;

namespace Niobium.Invoicing;

public sealed record InvoiceDraftLine(long UnitPriceCents, int Quantity);

public sealed record InvoiceDraftPreview(string Currency, long SubtotalCents, long TaxCents, long GrandTotalCents,
    DateTimeOffset DueBy);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceIssueInput(Guid BilleeId, IReadOnlyList<InvoiceDraftItem> Lines,
    DateTimeOffset? DueBy = null, int InvoiceCycle = 0, DateTimeOffset? BillingPeriodStart = null,
    DateTimeOffset? BillingPeriodEnd = null, string? Terms = null, string? PaymentInstructions = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceIssueQuote(Guid BilleeId, string BilleeName, string Currency, long SubtotalCents,
    long TaxCents, long GrandTotalCents, DateTimeOffset DueBy, string? PaymentInstructions, string ReviewRevision)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceHtmlLink? HtmlPreview
    {
        get;
        init;
    }
}

public sealed record InvoiceIssueReceipt(long InvoiceId, InvoiceIssueQuote Quote);

public sealed record InvoiceRenderedPreview(InvoiceIssueQuote Quote, string Html);
