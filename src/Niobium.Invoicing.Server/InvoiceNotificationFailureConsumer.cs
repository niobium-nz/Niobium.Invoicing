using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Flows;
using Niobium.Notification;
using Niobium.Platform.ServiceBus;

namespace Niobium.Invoicing.Server;

/// <summary>Consumes definitive failures for the invoice channel in the Notification namespace.</summary>
public sealed class InvoiceNotificationFailureConsumer(InvoiceNotificationDeliveryFlow flow)
{
    [Function(nameof(InvoiceNotificationFailureConsumer))]
    public Task Run(
        [ServiceBusTrigger("notificationsubmissionfailureevent-invoicing", Connection = "NotificationQueueOptions")]
        ServiceBusReceivedMessage message, CancellationToken cancellationToken)
    {
        try
        {
            if (message.Body.ToMemory().Length <= 4096
                && message.TryParse(out NotificationSubmissionFailureEvent? failure, out _)
                && message.MessageId == failure.ID)
                return flow.RunAsync(failure, cancellationToken);
        }
        catch (JsonException)
        {
            // Do not include message bodies in the error.
        }
        throw new InvalidOperationException("Invalid invoice submission failure envelope.");
    }
}
