using Azure.Data.Tables;
using Azure.Messaging.ServiceBus;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    [DataRow("test", false)]
    [DataRow("test", true)]
    [DataRow("prod", false)]
    [DataRow("prod", true)]
    [DataRow("Development", false)]
    [DataRow("Development", true)]
    [DataRow(null, false)]
    [DataRow(null, true)]
    [DataRow("test", null)]
    public async Task Ordinary_handlers_bind_new_placement_and_keep_committed_layout_on_retry_and_edit(
        string? environment, bool? configured)
    {
        // Bind each host before resolving the real handlers. Both hosts use the same isolated Tables.
        var tables = host!.Services.GetRequiredService<IAzureTableClientFactory>();
        bool scoped = configured ?? false;
        using IHost initial = CreateStorageHost(tables, environment, configured);
        using IHost changed = CreateStorageHost(tables, environment, !scoped);
        foreach (IHost current in new[] { initial, changed })
        {
            var items = current.Services.GetRequiredService<InvoiceItemStore>();
            Assert.AreEqual(current == initial ? scoped : !scoped, items.UseBillerScopedItemsForNewInvoices);
            Assert.AreEqual(InvoiceItemLayout.BillerScoped, items.LayoutForNewInvoice(InvoiceItemCreationIntent.ReviewedOperation));
        }

        IssueInvoiceRequest http = await NewRequest();
        var caller = await ItemRequestAsync(http.BillerID, http.Tenant);
        http.NotifyBillee = true;
        NewInvoice create = new(initial.Services.GetRequiredService<IssueFlow>());
        Assert.IsInstanceOfType<OkResult>(await create.Run(caller, http, default));
        Assert.IsFalse(http.NotifyBillee);
        await AssertOrdinaryRows(http, scoped, 1);

        // A later configuration change must never move the already committed lines.
        http.InvoiceItems[0].Quantity = 2;
        NewInvoice edit = new(changed.Services.GetRequiredService<IssueFlow>());
        Assert.IsInstanceOfType<OkResult>(await edit.Run(caller, http, default));
        await AssertOrdinaryRows(http, scoped, 2);

        IssueInvoiceRequest queued = await NewRequest();
        Billee? billee = await initial.Services.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(queued.BillerID), Billee.BuildRowKey(queued.BilleeID));
        Assert.IsNotNull(billee);
        IssueInvoiceCommand command = new()
        {
            BillerID = queued.BillerID, Tenant = queued.Tenant, Billee = billee, BilleeID = queued.BilleeID,
            InvoiceID = queued.InvoiceID, InvoiceItems = queued.InvoiceItems, NotifyBillee = false
        };
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(JsonMarshaller.Marshall(command)),
            contentType: "application/json", messageId: "synthetic-placement");
        await Consumer(initial.Services).Run(message, default);
        var original = await AssertOrdinaryRows(queued, scoped, 1);
        await Consumer(changed.Services).Run(message, default);
        Assert.AreEqual(original, await AssertOrdinaryRows(queued, scoped, 1));
        Assert.IsEmpty(messages);

        static IssueInvoiceCommandConsumer Consumer(IServiceProvider services) => new(
            services.GetRequiredService<IssueFlow>(), NullLogger<IssueInvoiceCommandConsumer>.Instance,
            services.GetRequiredService<InvoiceQueueTelemetry>());
    }

    private static async Task<(string Parent, Azure.ETag Line)> AssertOrdinaryRows(
        IssueInvoiceRequest request, bool scoped, int quantity)
    {
        string invoiceKey = Invoice.BuildRowKey(request.InvoiceID);
        Invoice? saved = await host!.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(request.BillerID), invoiceKey);
        Assert.IsNotNull(saved);
        Assert.AreEqual(request.Tenant, saved.Tenant);
        Assert.AreEqual(scoped ? InvoiceItemLayout.BillerScoped : InvoiceItemLayout.Legacy, saved.GetItemLayout());
        Assert.AreEqual(InvoicePreparationStage.Ready, saved.GetPreparationStage());
        Assert.AreEqual(11500L * quantity, saved.GrandTotalCents);

        string lineKey = InvoiceItem.BuildRowKey(1);
        var legacyLine = await tableService!.GetTableClient(prefix + nameof(InvoiceItem))
            .GetEntityIfExistsAsync<TableEntity>(InvoiceItem.BuildPartitionKey(request.InvoiceID), lineKey);
        var scopedLine = await tableService.GetTableClient(prefix + nameof(BillerInvoiceItem))
            .GetEntityIfExistsAsync<TableEntity>(BillerInvoiceItem.BuildPartitionKey(request.BillerID, request.InvoiceID), lineKey);
        Assert.AreEqual(!scoped, legacyLine.HasValue);
        Assert.AreEqual(scoped, scopedLine.HasValue);
        TableEntity line = scoped ? scopedLine.Value! : legacyLine.Value!;
        Assert.AreEqual(request.InvoiceItems[0].Subject, line.GetString(nameof(InvoiceItem.Subject)));
        Assert.AreEqual(quantity, line.GetInt32(nameof(InvoiceItem.Quantity)));
        Assert.AreEqual(10000L * quantity, line.GetInt64(nameof(InvoiceItem.LineTotalCents)));
        Assert.IsFalse(string.IsNullOrWhiteSpace(saved.ETag));
        Assert.AreNotEqual("*", saved.ETag);
        Assert.IsFalse(string.IsNullOrWhiteSpace(line.ETag.ToString()));
        Assert.AreNotEqual(Azure.ETag.All, line.ETag);
        return (saved.ETag, line.ETag);
    }
}
