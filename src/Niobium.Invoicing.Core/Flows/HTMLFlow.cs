using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Items;
using System.Text;

namespace Niobium.Invoicing.Flows;

/// <summary>
/// Assembles invoice HTML and all persisted line fragments without writing storage.
/// </summary>
/// <param name="invoiceRepo">Repository for invoice domains.</param>
/// <param name="itemRepo">Repository for enumerating the selected invoice lines.</param>
public class HTMLFlow(
    IDomainRepository<InvoiceDomain, Invoice> invoiceRepo,
    InvoiceItemStore itemRepo) : IFlow
{
    /// <summary>
    /// Renders an invoice and replaces the marked template block with all persisted line fragments.
    /// </summary>
    /// <param name="issuer">Issuing biller identifier.</param>
    /// <param name="invoice">Invoice identifier in reverse Unix milliseconds.</param>
    /// <param name="token">Supplied invoice-link token.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>The assembled HTML document.</returns>
    /// <remarks>
    /// Domain token, resource and formatting failures propagate. Enumeration/rendering performs no storage
    /// writes.
    /// </remarks>
    public async Task<string> RunAsync(Guid issuer, long invoice, string token, CancellationToken cancellationToken)
    {
        InvoiceDomain domain = await invoiceRepo.GetAsync(
            Invoice.BuildPartitionKey(issuer),
            Invoice.BuildRowKey(invoice), cancellationToken: cancellationToken);
        var (parent, invoiceHTML) = await domain.BuildRecipientHTMLAsync(token, cancellationToken);
        return await RenderItemsAsync(invoiceHTML, itemRepo.ReadAsync(parent, cancellationToken), cancellationToken);
    }

    /// <summary>Renders persisted invoice data for a caller already authorized with a Functions key.</summary>
    /// <param name="issuer">Issuing biller identifier.</param>
    /// <param name="invoice">Invoice identifier in reverse Unix milliseconds.</param>
    /// <param name="cancellationToken">Token forwarded to storage and rendering.</param>
    /// <returns>The same encoded HTML used by public viewing, without invoice-link authorization.</returns>
    /// <remarks>
    /// Only the key-protected debug trigger may expose this flow over HTTP. It does not save, create a
    /// token, freeze, or notify. Separate invoice/item reads are a diagnostic view, not an atomic snapshot.
    /// </remarks>
    public virtual async Task<string> RunForDebugAsync(Guid issuer, long invoice, CancellationToken cancellationToken)
    {
        InvoiceDomain domain = await invoiceRepo.GetAsync(
            Invoice.BuildPartitionKey(issuer),
            Invoice.BuildRowKey(invoice), cancellationToken: cancellationToken);
        var (parent, invoiceHTML) = await domain.BuildDebugHTMLAsync(cancellationToken);
        return await RenderItemsAsync(invoiceHTML, itemRepo.ReadAsync(parent, cancellationToken), cancellationToken);
    }

    /// <summary>Renders a visible invoice owned by this biller and its stored tenant, without a recipient credential.</summary>
    /// <remarks>The only line source is the invoice's verified committed history; no token, persistence or notification is performed.</remarks>
    public virtual async Task<string> RunForBillerAsync(Guid biller, Guid group, long invoice, CancellationToken cancellationToken)
    {
        if (biller == Guid.Empty || group == Guid.Empty || invoice <= 0)
            throw new ApplicationException(InternalError.BadRequest, "A valid invoice identity is required.");
        InvoiceDomain domain = await invoiceRepo.GetAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoice),
            forceLoad: true, cancellationToken: cancellationToken);
        var (html, items) = await domain.BuildBillerHTMLAsync(biller, group, invoice, cancellationToken);
        return await RenderItemsAsync(html, items.ToAsyncEnumerable(), cancellationToken);
    }

    internal static async Task<string> RenderItemsAsync(string invoiceHTML, IAsyncEnumerable<InvoiceItem> items,
        CancellationToken cancellationToken)
    {
        string template = await InvoiceItemDomain.GetInvoiceLineTemplateAsync(cancellationToken);
        StringBuilder itemsHtml = new();
        await foreach (InvoiceItem item in items.WithCancellation(cancellationToken))
        {
            itemsHtml.Append(HtmlTemplate.Render(template, item.BuildTemplateParameters()));
        }

        return invoiceHTML.Replace(template, itemsHtml.ToString());
    }
}
