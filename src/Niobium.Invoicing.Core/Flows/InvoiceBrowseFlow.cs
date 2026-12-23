using Microsoft.Extensions.Options;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Flows;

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
            InvoiceBrowseSummary? summary = InvoiceDomain.ProjectVisible(invoice);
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
}
