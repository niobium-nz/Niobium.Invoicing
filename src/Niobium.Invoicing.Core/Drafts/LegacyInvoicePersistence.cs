using System.Text.Json.Serialization;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Drafts;

/// <summary>
/// Stable private persistence and hash preimages written by the original MCP
/// implementation. These names are deliberate disk-format fields, not public
/// request/response aliases. Do not rename, reorder or add fields under existing
/// draft, operation or revision versions.
/// </summary>
internal static class LegacyInvoicePersistence
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Draft(Guid CustomerId, IReadOnlyList<InvoiceDraftItem> Lines, DateTimeOffset? DueBy)
    {
        internal static Draft From(InvoiceDraftContent content)
            => new(content.BilleeId, content.Lines, content.DueBy?.ToUniversalTime());
        internal InvoiceDraftContent ToContent() => new(CustomerId, Lines, DueBy);
    }

    internal sealed record IssueInput(Guid CustomerId, IReadOnlyList<InvoiceDraftItem> Lines,
        DateTimeOffset? DueBy = null, int InvoiceCycle = 0, DateTimeOffset? BillingPeriodStart = null,
        DateTimeOffset? BillingPeriodEnd = null, string? Terms = null, string? PaymentInstructions = null)
    {
        internal static IssueInput From(InvoiceIssueInput input)
            => new(input.BilleeId, input.Lines, input.DueBy, input.InvoiceCycle, input.BillingPeriodStart,
                input.BillingPeriodEnd, input.Terms, input.PaymentInstructions);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record IssueQuote(Guid CustomerId, string CustomerName, string Currency,
        long SubtotalCents, long TaxCents, long GrandTotalCents, DateTimeOffset DueBy,
        string? PaymentInstructions, string ReviewRevision)
    {
        internal static IssueQuote From(InvoiceIssueQuote quote)
            => new(quote.BilleeId, quote.BilleeName, quote.Currency, quote.SubtotalCents, quote.TaxCents,
                quote.GrandTotalCents, quote.DueBy, quote.PaymentInstructions, quote.ReviewRevision);
        internal InvoiceIssueQuote ToQuote()
            => new(CustomerId, CustomerName, Currency, SubtotalCents, TaxCents,
                GrandTotalCents, DueBy, PaymentInstructions, ReviewRevision);
    }
}
