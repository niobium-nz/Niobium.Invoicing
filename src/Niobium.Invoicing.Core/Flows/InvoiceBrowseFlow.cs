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

    public async Task<InvoiceBrowsePage> ListAsync(Guid biller, Guid tenant, Guid? billeeId, int? pageSize,
        string? continuation, CancellationToken cancellationToken)
    {
        var (matches, next) = await ListCoreAsync(DirectoryCursor.Kind.Invoice, biller, tenant, billeeId, pageSize, continuation,
            static (_, summary) => summary, cancellationToken);
        return new(matches, next);
    }

    public async Task<InvoiceApplicationPage> ListApplicationAsync(Guid biller, Guid tenant, Guid? billeeId, int? pageSize,
        string? continuation, CancellationToken cancellationToken)
    {
        var (matches, next) = await ListCoreAsync(DirectoryCursor.Kind.ApplicationInvoice, biller, tenant, billeeId, pageSize, continuation,
            static (invoice, summary) => new InvoiceApplicationCard(summary, invoice.Culture, invoice.TimeZone,
                invoice.SubtotalCurrency, invoice.TaxCurrency), cancellationToken);
        return new(matches, next);
    }

    private async Task<(IReadOnlyList<T>, string?)> ListCoreAsync<T>(DirectoryCursor.Kind kind, Guid biller, Guid tenant, Guid? billeeId,
        int? pageSize, string? continuation, Func<Invoice, InvoiceBrowseSummary, T> project,
        CancellationToken cancellationToken)
    {
        int size = pageSize ?? DefaultPageSize;
        if (biller == Guid.Empty || tenant == Guid.Empty || billeeId == Guid.Empty || size is < 1 or > MaximumPageSize)
            throw new ApplicationException(InternalError.BadRequest, "Use an optional billee ID and page size from 1 to 50.");

        DirectoryCursor.Binding context = new(kind, biller, tenant, billeeId, size);
        string? providerCursor = continuation == null ? null
            : DirectoryCursor.Read(context, continuation, clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        EntityBag<Invoice> page = await invoices.GetAsync(Invoice.BuildPartitionKey(biller), size, providerCursor,
            cancellationToken: cancellationToken);
        List<T> visible = [];
        foreach (Invoice invoice in page)
        {
            if (invoice.Biller != biller || invoice.Tenant != tenant || (billeeId.HasValue && invoice.Billee != billeeId))
                continue;
            InvoiceBrowseSummary? summary = InvoiceDomain.ProjectVisible(invoice);
            if (summary != null)
                visible.Add(project(invoice, summary));
        }

        string? next = page.ContinuationToken == null ? null : DirectoryCursor.Create(context, page.ContinuationToken,
            clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        return (visible, next);
    }

    public async Task<InvoiceBrowseDetails> GetAsync(Guid biller, Guid tenant, long invoiceId, CancellationToken cancellationToken)
    {
        InvoiceDomain domain = await LoadOwnedAsync(biller, tenant, invoiceId, cancellationToken);
        return await domain.BrowseAsync(biller, tenant, invoiceId, cancellationToken);
    }

    public async Task<InvoiceApplicationDetails> GetApplicationAsync(Guid biller, Guid tenant, long invoiceId,
        CancellationToken cancellationToken)
    {
        InvoiceDomain domain = await LoadOwnedAsync(biller, tenant, invoiceId, cancellationToken);
        return await domain.BrowseApplicationAsync(biller, tenant, invoiceId, cancellationToken);
    }

    private async Task<InvoiceDomain> LoadOwnedAsync(Guid biller, Guid tenant, long invoiceId, CancellationToken cancellationToken)
    {
        if (biller == Guid.Empty || tenant == Guid.Empty || invoiceId <= 0)
            throw new ApplicationException(InternalError.BadRequest, "A valid invoice identifier is required.");
        return await domains.GetAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceId),
            forceLoad: true, cancellationToken: cancellationToken);
    }
}
