namespace Niobium.Invoicing.Domains;

public partial class InvoiceDomain
{
    internal async Task VerifyNotificationOperationAsync(string operation, Guid biller, CancellationToken cancellationToken)
    {
        Invoice invoice = await GetEntityAsync(cancellationToken);
        if (invoice.Biller != biller || invoice.GetFullID() != operation || !HasFrozenNotificationContext(invoice))
            throw Conflict("The evidence does not match the frozen invoice notification.");
    }

    internal static bool HasFrozenNotificationContext(Invoice invoice)
    {
        InvoiceLifecycleSnapshot? lifecycle = invoice.ReadLifecycle();
        InvoicePreparationStage preparation = lifecycle?.Preparation ?? invoice.GetPreparationStage();
        // Delivery evidence describes the original notification even after its public link changes.
        return preparation == InvoicePreparationStage.Frozen
            && !String.IsNullOrWhiteSpace(invoice.IssuanceNotificationEndpoint)
            && (lifecycle?.FrozenRecipientLink != null || !String.IsNullOrWhiteSpace(invoice.Token));
    }
}
