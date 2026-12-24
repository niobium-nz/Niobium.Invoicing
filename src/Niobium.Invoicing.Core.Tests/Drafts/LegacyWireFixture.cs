using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Core.Tests.Drafts;

// Independent fixture containing the original f21e7b0 records and full exact
// production hash preimage. No dependency on the new private codec.
internal static class LegacyWireFixture
{
    internal static readonly JsonSerializerOptions Codec = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };
    internal sealed record OldDraft(Guid CustomerId, IReadOnlyList<InvoiceDraftItem> Lines, DateTimeOffset? DueBy);
    internal sealed record OldInput(Guid CustomerId, IReadOnlyList<InvoiceDraftItem> Lines,
        DateTimeOffset? DueBy=null,int InvoiceCycle=0,DateTimeOffset? BillingPeriodStart=null,
        DateTimeOffset? BillingPeriodEnd=null,string? Terms=null,string? PaymentInstructions=null)
    {
        internal static OldInput From(InvoiceIssueInput x) => new(x.BilleeId,x.Lines,x.DueBy,x.InvoiceCycle,x.BillingPeriodStart,
            x.BillingPeriodEnd,x.Terms,x.PaymentInstructions);
    }
    internal sealed record OldQuote(Guid CustomerId,string CustomerName,string Currency,long SubtotalCents,
        long TaxCents,long GrandTotalCents,DateTimeOffset DueBy,string? PaymentInstructions,string ReviewRevision)
    {
        internal static OldQuote From(InvoiceIssueQuote x)=>new(x.BilleeId,x.BilleeName,x.Currency,x.SubtotalCents,
            x.TaxCents,x.GrandTotalCents,x.DueBy,x.PaymentInstructions,x.ReviewRevision);
    }

    internal static string ContentRevision(OldInput input, string quoteRevision)
        => Revision(new
        {
            input,
            quoteRevision
        });

    internal static string ReviewRevision(Guid biller, Guid group, OldInput input, OldQuote quote,
        Invoice document)
        => Revision(new
        {
            biller,
            group,
            input,
            quote,
            // Only fields copied onto the final commercial document. Never include the new
            // invoice ID/reference, server-generated issue time or an unreviewed default due date.
            document.BillerName,
            document.BillerBusinessID,
            document.BillerTaxID,
            document.BillerLogo,
            document.BillerAddressLine1,
            document.BillerAddressLine2,
            document.BillerAddressSuburb,
            document.BillerAddressCity,
            document.BillerAddressState,
            document.BillerAddressZipcode,
            document.BillerAddressCountry,
            document.ContactName,
            document.ContactEmailAddress,
            document.ContactPhoneNumber,
            document.BilleeBusinessID,
            document.BilleeAddressLine1,
            document.BilleeAddressLine2,
            document.BilleeAddressSuburb,
            document.BilleeAddressCity,
            document.BilleeAddressState,
            document.BilleeAddressZipcode,
            document.BilleeAddressCountry,
            document.RecipientEmail,
            document.TimeZone,
            document.Culture,
            document.Template,
            document.TaxRatePercentile,
            document.TaxKind
        });

    private static string Revision<T>(T value)
        => "v1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Codec))));

    // The entity values are synthesized exactly as the old writer did. Use a
    // reflected version only in this fixture, so no new capture/mapping logic
    // can accidentally make the assertions tautological.
    internal static InvoiceIssueOperation OldOperation(Guid biller, Guid group, Guid actor, Guid operation,
        long invoiceId, int version, InvoiceIssueInput input, InvoiceIssueQuote quote, bool complete)
    {
        InvoiceIssueOperation persisted = new();
        void Field(string name, object value) => typeof(InvoiceIssueOperation).GetProperty(name)!.SetValue(persisted,value);
        Field(nameof(InvoiceIssueOperation.Biller),biller);
        Field(nameof(InvoiceIssueOperation.ManagementGroup),group);
        Field(nameof(InvoiceIssueOperation.Actor),actor);
        Field(nameof(InvoiceIssueOperation.OperationId),operation);
        Field(nameof(InvoiceIssueOperation.InvoiceId),invoiceId);
        Field(nameof(InvoiceIssueOperation.Version),version);
        Field(nameof(InvoiceIssueOperation.ETag),"synthetic-old-etag");
        Field(nameof(InvoiceIssueOperation.Completed),complete);
        Field(nameof(InvoiceIssueOperation.InputRevision),ContentRevision(OldInput.From(input),quote.ReviewRevision));
        Field(nameof(InvoiceIssueOperation.ReviewedQuote),JsonSerializer.Serialize(OldQuote.From(quote),Codec));
        return persisted;
    }
}
