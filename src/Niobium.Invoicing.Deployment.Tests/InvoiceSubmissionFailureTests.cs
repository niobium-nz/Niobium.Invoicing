using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Messaging.ServiceBus;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_submission_failure_listener_uses_the_dedicated_queue_and_table()
    {
        string app = await VerifiedTestFunctionApp();
        string[] function = ["functionapp", "function", "show", "--resource-group", Required("AZURE_RESOURCE_GROUP"),
            "--name", app, "--function-name", "InvoiceNotificationFailureConsumer", "--query",
            "length(config.bindings[?type=='serviceBusTrigger' && queueName=='notificationsubmissionfailureevent-invoicing' && connection=='NotificationQueueOptions'])"];
        await Eventually(async () =>
        {
            (int code, string count, _) = await QueryAzureAsync("tsv", CancellationToken.None, function);
            return code == 0 && count == "1";
        }, "The test submission failure trigger did not index with its dedicated queue.");

        string disabled = await ReadAzureValue("functionapp", "config", "appsettings", "list", "--resource-group",
            Required("AZURE_RESOURCE_GROUP"), "--name", app, "--query",
            "length([?name=='AzureWebJobs.InvoiceNotificationFailureConsumer.Disabled' && value=='true'])");
        Assert.AreEqual("0", disabled, "The test submission failure listener must be enabled.");

        int tableCount = 0;
        await foreach (TableItem _ in tables.QueryAsync(filter: $"TableName eq '{nameof(InvoiceNotificationDelivery)}'"))
            tableCount++;
        Assert.AreEqual(1, tableCount);
    }

    [TestMethod]
    public async Task Deployed_missing_template_projects_invoice_status()
    {
        Guid failureBiller = Guid.NewGuid();
        Guid failureGroup = Guid.NewGuid();
        Assert.AreNotEqual(referenceBiller, failureBiller, "The missing-template fixture needs a separate synthetic TEST biller.");
        string recipient = Required("TEST_NOTIFICATION_RECIPIENT");
        Assert.IsTrue(MailAddress.TryCreate(recipient, out _), "A valid approved test mailbox is required.");

        await using ServiceBusSender incoming = bus.CreateSender("issueinvoicecommand");
        long id = await SeedInvoice(failureBiller, failureGroup, recipient);
        IssueInvoiceCommand command = new()
        {
            Tenant = failureGroup,
            BillerID = failureBiller,
            BilleeID = billee,
            InvoiceID = id,
            Billee = BuildFixtureBillee(failureBiller, recipient),
            InvoiceItems = Request(id).InvoiceItems,
            NotifyBillee = true
        };
        ServiceBusMessage message = new(JsonMarshaller.Marshall(command))
        {
            MessageId = Guid.NewGuid().ToString(),
            ContentType = "application/json"
        };
        string bearer = Token(failureBiller, failureGroup);
        Console.WriteLine($"Owned missing-template TEST invoice {id} for synthetic biller {failureBiller:D}");
        // An unacknowledged send can still reach the consumer. Wait for the
        // terminal failure evidence before removing the invoice and projection.
        Assert.IsTrue(invoices.Remove((failureBiller, id)));
        RememberSyntheticCleanup(failureBiller,id,null,null,"missing-template-invoice",true);
        await RequireRetainedTestReleaseAsync();
        await incoming.SendMessageAsync(message);

        InvoiceLifecycleStatus? status = null;
        await Eventually(async () =>
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"/{failureBiller}/invoices/{id}/status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using HttpResponseMessage response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }
            status = await response.Content.ReadFromJsonAsync<InvoiceLifecycleStatus>();
            return status is { QueuedAt: not null, Notification: { LastFailureAt: not null, LastFailure: InvoiceNotificationFailure.TemplateMissing } };
        }, "The owned invoice did not project its missing-template failure.");

        InvoiceLifecycleStatus failed = status ?? throw new InvalidOperationException("Invoice status is required.");
        InvoiceNotificationProgress notification = failed.Notification
            ?? throw new InvalidOperationException("Invoice notification evidence is required.");
        DateTimeOffset failedAt = notification.LastFailureAt
            ?? throw new InvalidOperationException("The notification failure time is required.");
        Assert.AreEqual(InvoicePreparationStage.Frozen, failed.Preparation);
        Assert.AreEqual(InvoiceDeliveryState.Delivering, failed.Delivery);
        Assert.IsNull(failed.ConfirmedDeliveredAt);
        Assert.IsNull(notification.SubmittedAt);
        Assert.IsNull(notification.LastDelayedAt);
        TableEntity owned = await Read(id, failureBiller);
        Assert.IsTrue(owned.GetString(nameof(Invoice.RecipientEmail)) == recipient,
            "The stored recipient must match the approved TEST mailbox.");

        await InvoiceDeliveryFixture.RemoveAfterMissingTemplateAsync(tables.GetTableClient(InvoiceDeliveryFixture.Table),
            Invoice.BuildPartitionKey(failureBiller), Invoice.BuildRowKey(id), failedAt,
            condition => Eventually(condition, "The cleanup could not verify the expected missing-template projection."),
            () => DeleteOwnedInvoiceRows(failureBiller, id), RequireRetainedTestReleaseAsync);
        ForgetSyntheticCleanup(failureBiller,id,null,null,"missing-template-invoice");
        Assert.IsNotNull(InvoiceCheckpoint.ReadEvidence(owned).FrozenRecipientLink,
            "The missing-template evidence must correlate to a newly issued managed link.");
    }
}
