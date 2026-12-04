using Niobium.Invoicing.Domains;

namespace Niobium.Invoicing.Flows;

public sealed partial class InvoiceLifecycleFlow
{
    public async Task<InvoiceRecipientLinkDetails> GetRecipientLinkAsync(Guid biller, long invoice, Guid tenant,
        CancellationToken cancellationToken = default)
    {
        InvoiceDomain domain = await LoadAsync(biller, invoice, cancellationToken);
        return await domain.GetRecipientLinkAsync(tenant, biller, cancellationToken);
    }

    public async Task<InvoiceRecipientLinkResult> ChangeRecipientLinkAsync(Guid biller, long invoice, Guid tenant,
        ChangeInvoiceRecipientLinkRequest request, InvoiceRecipientLinkAction action, CancellationToken cancellationToken = default)
    {
        InvoiceDomain domain = await LoadAsync(biller, invoice, cancellationToken);
        return await domain.ChangeRecipientLinkAsync(tenant, biller, request, action, cancellationToken);
    }
}
