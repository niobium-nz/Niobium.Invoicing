using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;
using Niobium.Messaging;
using Niobium.Notification;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    [DataRow(NotificationSubmissionFailureKind.TemplateMissing, InvoiceNotificationFailure.TemplateMissing)]
    [DataRow(NotificationSubmissionFailureKind.ProviderRejected, InvoiceNotificationFailure.ProviderRejected)]
    public async Task SubmissionFailure_ProjectsOnceForTheFrozenInvoiceAndPreservesItsLifecycle(
        NotificationSubmissionFailureKind outcome, InvoiceNotificationFailure expected)
    {
        IssueInvoiceRequest request = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, default);
        string biller = Invoice.BuildPartitionKey(request.BillerID);
        string invoice = Invoice.BuildRowKey(request.InvoiceID);
        InvoiceNotificationDeliveryFlow notifications = host.Services.GetRequiredService<InvoiceNotificationDeliveryFlow>();
        InvoiceNotificationFailureConsumer consumer = new(notifications);
        DateTimeOffset at = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        NotificationSubmissionFailureEvent failure = new()
        {
            ID = "submission-failure",
            Tenant = request.BillerID,
            Channel = "Invoice",
            NotificationID = Invoice.BuildFullID(request.BillerID, request.InvoiceID),
            SubmissionID = "original-invoice-submission",
            Kind = outcome,
            OccurredAt = at,
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReceiveFailure(consumer, failure, "wrong-envelope"));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));

        var invoices = host.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain owner = await invoices.GetAsync(biller, invoice, forceLoad: true);
        await owner.FreezeAsync(request.InvoiceItems.ToArray(), "synthetic-integration-salt", default);
        InvoiceLifecycleFlow lifecycle = host.Services.GetRequiredService<InvoiceLifecycleFlow>();
        InvoiceLifecycleStatus cancelled = await lifecycle.CancelAsync(request.BillerID, request.InvoiceID,
            request.Tenant, new() { Operation = Guid.NewGuid(), Reason = "Owned failure test cancellation" });
        IRepository<Invoice> invoiceRows = host.Services.GetRequiredService<IRepository<Invoice>>();
        Invoice original = (await invoiceRows.RetrieveAsync(biller, invoice))!;

        failure.Tenant = request.Tenant;
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));
        failure.Tenant = request.BillerID;
        failure.Channel = "ContactUs";
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));
        failure.Channel = "Invoice";
        await ReceiveFailure(consumer, failure);

        IRepository<InvoiceSubmissionFailure> evidenceRows = host.Services.GetRequiredService<IRepository<InvoiceSubmissionFailure>>();
        InvoiceSubmissionFailure stored = (await evidenceRows.RetrieveAsync(biller, invoice))!;
        await ReceiveFailure(consumer, failure);
        failure.OccurredAt = at.AddSeconds(1);
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => ReceiveFailure(consumer, failure));
        Assert.AreEqual(stored.ETag, (await evidenceRows.RetrieveAsync(biller, invoice))?.ETag);

        InvoiceLifecycleStatus withFailure = await lifecycle.GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual(cancelled.Delivery, withFailure.Delivery);
        Assert.IsNull(withFailure.ConfirmedDeliveredAt);
        Assert.AreEqual(new InvoiceNotificationProgress(null, null, at, expected), withFailure.Notification);

        InvoiceNotificationDeliveryConsumer receipts = new(notifications);
        await Receive(receipts, Receipt(request, NotificationDeliveryKind.Delivered, "delivered", at.AddSeconds(2)));
        InvoiceLifecycleStatus confirmed = await lifecycle.GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual(InvoiceDeliveryState.Delivered, confirmed.Delivery);
        Assert.AreEqual(expected, confirmed.Notification?.LastFailure);
        Assert.IsTrue(confirmed.Cancelled);
        Assert.AreEqual(cancelled.PaymentHistory, confirmed.PaymentHistory);
        await Receive(receipts, Receipt(request, NotificationDeliveryKind.Complained, "complained", at.AddSeconds(3)));
        InvoiceLifecycleStatus latest = await lifecycle.GetAsync(request.BillerID, request.InvoiceID, request.Tenant);
        Assert.AreEqual(InvoiceNotificationFailure.Complained, latest.Notification?.LastFailure);
        Assert.AreEqual(original.ETag, (await invoiceRows.RetrieveAsync(biller, invoice))?.ETag);
        Assert.IsEmpty(messages);
    }

    private static Task ReceiveFailure(InvoiceNotificationFailureConsumer consumer, NotificationSubmissionFailureEvent failure,
        string? envelopeID = null)
    {
        MessagingEntry<NotificationSubmissionFailureEvent> entry = new() { ID = failure.ID, Value = failure };
        ServiceBusReceivedMessage message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(entry.Body), messageId: envelopeID ?? failure.ID, contentType: "application/json");
        return consumer.Run(message, default);
    }
}
