using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Messaging;
using Niobium.Notification;
using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Flows;

/// <summary>
/// Freezes persisted invoice content, queues its notification, then records enqueue completion.
/// </summary>
/// <param name="repo">Repository for loading invoice domains by biller and invoice keys.</param>
/// <param name="itemRepo">Repository for reading persisted invoice lines.</param>
/// <param name="broker">Downstream NotifyCommand broker.</param>
/// <param name="config">Bound billing configuration for invoice links.</param>
/// <param name="logger">Logger for missing-recipient skips.</param>
public class EmailFlow(
    IDomainRepository<InvoiceDomain, Invoice> repo,
    InvoiceItemStore itemRepo,
    IMessagingBroker<NotifyCommand> broker,
    IOptions<BillingOptions> config,
    ILogger<EmailFlow> logger) : IFlow
{
    /// <summary>
    /// Loads an invoice and queues its notification unless recipient email is blank.
    /// </summary>
    /// <param name="issuer">Issuing biller identifier.</param>
    /// <param name="invoice">Invoice identifier in reverse Unix milliseconds.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>A task completing after the enqueue and status save, or after skipping an ineligible notification.</returns>
    /// <remarks>
    /// Freezes verified persisted content and its recipient link before the first enqueue. Eligible retries reuse the
    /// original notification parameters and invoiceID@biller message identity. Expired, revoked or replaced managed
    /// links cannot be enqueued again. Recipient delivery confirmation is separate from the enqueue receipt.
    /// Cancellation or failure can leave earlier side effects completed.
    /// </remarks>
    public virtual Task RunAsync(Guid issuer, long invoice, CancellationToken cancellationToken)
        => RunAsync(issuer, invoice, null, cancellationToken);

    public virtual async Task RunAsync(Guid issuer, long invoice, InvoiceChangeOrigin? origin,
        CancellationToken cancellationToken)
    {
        InvoiceDomain domain = await repo.GetAsync(
            Invoice.BuildPartitionKey(issuer),
            Invoice.BuildRowKey(invoice), forceLoad: true, cancellationToken: cancellationToken);
        Invoice entity = await domain.GetEntityAsync(cancellationToken);
        string invoiceFullId = entity.GetFullID();
        if (origin != null)
            domain.SetChangeOrigin(origin);
        if (string.IsNullOrWhiteSpace(entity.RecipientEmail))
        {
            logger.LogWarning("Invoice {Invoice} has no recipient email, skipping notification.", invoiceFullId);
            return;
        }

        InvoiceItem[] items = await itemRepo.ReadAsync(entity, cancellationToken).ToArrayAsync(cancellationToken);
        items = InvoiceContent.Order(items);
        string? token = await domain.FreezeForEmailAsync(items, config.Value.InvoiceTokenSecretSalt, cancellationToken);
        if (token == null)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Invoice {Invoice} has no usable frozen recipient link for this notification.", invoiceFullId);
            return;
        }
        entity = await domain.GetEntityAsync(cancellationToken);
        var invoiceParameters = await domain.BuildNotificationParametersAsync(token, cancellationToken);

        var parameters = new Dictionary<string, object>();
        foreach (var key in invoiceParameters.Keys)
        {
            parameters.Add(key, invoiceParameters[key]);
        }

        parameters.Add(nameof(InvoiceItem).ToSnakeCaseUpper(), items.Select(item => item.BuildTemplateParameters().ToDictionary()).ToArray());

        bool permitted = await domain.CanQueueNotificationAsync(token, cancellationToken);
        if (!permitted)
            return;

        await broker.EnqueueAsync(new MessagingEntry<NotifyCommand>
        {
            ID = invoiceFullId,
            Value = new NotifyCommand
            {
                ID = invoiceFullId,
                Tenant = issuer,
                Channel = Constants.InvoiceNotificationChannel,
                Destination = entity.RecipientEmail,
                DestinationDisplayName = entity.BilleeName,
                Parameters = parameters,
            },
        }, cancellationToken: cancellationToken);
        await domain.OnDeliveredAsync(token, cancellationToken);
    }
}
