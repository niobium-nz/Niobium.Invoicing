using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Flows;

public sealed record InvoiceBrowseSummary(long InvoiceId, DateTimeOffset IssuedAt, Guid CustomerId, string CustomerName,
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
    InvoiceBrowseAddress BillerAddress, string? CustomerBusinessId, InvoiceBrowseAddress CustomerAddress,
    DateTimeOffset? DueBy, int BillingCycle, DateTimeOffset? BillingPeriodStart, DateTimeOffset? BillingPeriodEnd,
    int TaxRatePercentile, string? Reference, string? Terms, string? PaymentInstructions,
    InvoiceBrowseLineStatus LineStatus, IReadOnlyList<InvoiceBrowseLine>? Lines);

/// <summary>Enumerates only the caller's biller partition and retrieves no unverified legacy lines.</summary>
public sealed class InvoiceBrowseFlow(IRepository<Invoice> invoices, IDomainRepository<InvoiceDomain, Invoice> domains,
    IOptions<BillingOptions> options, TimeProvider clock) : IFlow
{
    internal const int DefaultPageSize = 25;
    internal const int MaximumPageSize = 50;

    public async Task<InvoiceBrowsePage> ListAsync(Guid biller, Guid tenant, Guid? customerId, int? pageSize,
        string? continuation, CancellationToken cancellationToken)
    {
        int size = pageSize ?? DefaultPageSize;
        if (biller == Guid.Empty || tenant == Guid.Empty || customerId == Guid.Empty || size is < 1 or > MaximumPageSize)
            throw new ApplicationException(InternalError.BadRequest, "Use an optional customer ID and page size from 1 to 50.");

        DirectoryCursor.Binding context = new(DirectoryCursor.Kind.Invoice, biller, tenant, customerId, size);
        string? providerCursor = continuation == null ? null
            : DirectoryCursor.Read(context, continuation, clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        EntityBag<Invoice> page = await invoices.GetAsync(Invoice.BuildPartitionKey(biller), size, providerCursor,
            cancellationToken: cancellationToken);
        List<InvoiceBrowseSummary> visible = [];
        foreach (Invoice invoice in page)
        {
            if (invoice.Biller != biller || invoice.Tenant != tenant || (customerId.HasValue && invoice.Billee != customerId))
                continue;
            InvoiceBrowseSummary? summary = ProjectVisible(invoice);
            if (summary != null)
                visible.Add(summary);
        }

        string? next = page.ContinuationToken == null ? null : DirectoryCursor.Create(context, page.ContinuationToken,
            clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        return new(visible, next);
    }

    public async Task<InvoiceBrowseDetails> GetAsync(Guid biller, Guid tenant, long invoiceId, CancellationToken cancellationToken)
    {
        if (biller == Guid.Empty || tenant == Guid.Empty || invoiceId <= 0)
            throw new ApplicationException(InternalError.BadRequest, "A valid invoice identifier is required.");
        InvoiceDomain domain = await domains.GetAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceId),
            forceLoad: true, cancellationToken: cancellationToken);
        return await domain.BrowseAsync(biller, tenant, invoiceId, cancellationToken);
    }

    internal static InvoiceBrowseSummary? ProjectVisible(Invoice invoice)
    {
        try
        {
            InvoiceLifecycleSnapshot? lifecycle = invoice.ReadLifecycle();
            if (lifecycle?.SoftDeletion != null)
                return null;
            InvoicePreparationStage preparation = invoice.GetPreparationStage();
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
