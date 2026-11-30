using Azure.Data.Tables.Models;
using Niobium.Invoicing.Delivery;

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
}
