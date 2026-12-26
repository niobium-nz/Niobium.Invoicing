namespace Niobium.Invoicing.Items;

/// <summary>Reads and replaces the lines selected by an invoice's committed layout.</summary>
public sealed class InvoiceItemStore(IRepository<InvoiceItem> legacy, IRepository<BillerInvoiceItem> scoped,
    InvoiceItemPlacementPolicy? placement = null)
{
    internal InvoiceItemLayout LayoutForNewInvoice(InvoiceItemCreationIntent intent)
        => (placement ?? InvoiceItemPlacementPolicy.LegacyOrdinary).SelectNew(intent);

    internal bool UseBillerScopedItemsForNewInvoices
        => LayoutForNewInvoice(InvoiceItemCreationIntent.Ordinary) == InvoiceItemLayout.BillerScoped;

    internal async Task RequireEmptyBillerPartitionAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        string partition = BillerInvoiceItem.BuildPartitionKey(invoice.Biller, invoice.GetID());
        bool hasUnclaimedLines = await scoped.GetAsync(partition, cancellationToken: cancellationToken).AnyAsync(cancellationToken);
        if (hasUnclaimedLines)
            throw new ApplicationException(InternalError.Conflict, "The new biller-scoped item partition already contains lines.");
    }

    internal IAsyncEnumerable<InvoiceItem> ReadAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        long id = invoice.GetID();
        if (GetLayout(invoice) == InvoiceItemLayout.BillerScoped)
        {
            string partition = BillerInvoiceItem.BuildPartitionKey(invoice.Biller, id);
            return scoped.GetAsync(partition, cancellationToken: cancellationToken).Select(line => line.ReadLine(invoice));
        }
        return legacy.GetAsync(InvoiceItem.BuildPartitionKey(id), cancellationToken: cancellationToken);
    }

    internal async Task ReplaceAsync(Invoice invoice, IReadOnlyList<InvoiceItem> existing,
        IReadOnlyList<InvoiceItem> proposed, CancellationToken cancellationToken)
    {
        if (GetLayout(invoice) == InvoiceItemLayout.BillerScoped)
        {
            BillerInvoiceItem[] currentLines = existing.Select(line => BillerInvoiceItem.ForInvoice(invoice, line)).ToArray();
            BillerInvoiceItem[] proposedLines = proposed.Select(line => BillerInvoiceItem.ForInvoice(invoice, line)).ToArray();
            await ReplaceRowsAsync(scoped, currentLines, proposedLines, cancellationToken);
            return;
        }
        await ReplaceRowsAsync(legacy, existing, proposed, cancellationToken);
    }

    internal static InvoiceItemLayout GetLayout(Invoice invoice)
    {
        try
        {
            return invoice.GetItemLayout();
        }
        catch (InvalidOperationException)
        {
            throw new ApplicationException(InternalError.Conflict, "Invoice lifecycle version is not supported.");
        }
    }

    private static async Task ReplaceRowsAsync<T>(IRepository<T> rows, IReadOnlyList<T> existing,
        IReadOnlyList<T> proposed, CancellationToken cancellationToken)
    {
        bool deleted = existing.Count > 0;
        if (deleted)
            await rows.DeleteAsync(existing, preconditionCheck: true, successIfNotExist: true, cancellationToken: cancellationToken);
        try
        {
            await rows.CreateAsync(proposed, replaceIfExist: false, cancellationToken: cancellationToken);
        }
        catch (RepositoryFailureException failure) when (deleted && failure.WriteOutcome == RepositoryWriteOutcome.NotCommitted)
        {
            // The later create was definitively rejected, but the earlier
            // independent delete has already completed. The entire replacement
            // has potentially changed storage and must keep its preparation fence.
            throw new RepositoryFailureException(failure.Kind, RepositoryWriteOutcome.PossiblyCommitted, failure);
        }
    }
}
