using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Domains;
using Niobium.Notification;

namespace Niobium.Invoicing.Flows;

public sealed class InvoiceNotificationDeliveryFlow(IDomainRepository<InvoiceDomain, Invoice> invoices,
    IDomainRepository<InvoiceNotificationDeliveryDomain, InvoiceNotificationDelivery> deliveries) : IFlow
{
    public async Task RunAsync(NotificationDeliveryEvent receipt, CancellationToken cancellationToken = default)
    {
        (Guid biller, long invoice) = InvoiceNotificationDeliveryDomain.VerifyReference(receipt);
        StorageKey key = await VerifyOperationAsync(biller, invoice, receipt.NotificationID, cancellationToken);

        InvoiceNotificationDeliveryDomain delivery = await deliveries.GetAsync(key.PartitionKey, key.RowKey,
            forceLoad: true, cancellationToken: cancellationToken);
        await delivery.RecordAsync(receipt, biller, invoice, cancellationToken);
    }

    public async Task RunAsync(NotificationSubmissionFailureEvent failure, CancellationToken cancellationToken = default)
    {
        (Guid biller, long invoice) = InvoiceNotificationDeliveryDomain.VerifyReference(failure);
        StorageKey key = await VerifyOperationAsync(biller, invoice, failure.NotificationID, cancellationToken);
        InvoiceNotificationDeliveryDomain delivery = await deliveries.GetAsync(key.PartitionKey, key.RowKey,
            forceLoad: true, cancellationToken: cancellationToken);
        await delivery.RecordFailureAsync(failure, key, cancellationToken);
    }

    private async Task<StorageKey> VerifyOperationAsync(Guid biller, long invoice, string operation, CancellationToken cancellationToken)
    {
        StorageKey key = InvoiceNotificationDelivery.BuildKey(biller, invoice);
        InvoiceDomain owner = await invoices.GetAsync(key.PartitionKey, key.RowKey, forceLoad: true, cancellationToken: cancellationToken);
        await owner.VerifyNotificationOperationAsync(operation, biller, cancellationToken);
        return key;
    }
}
