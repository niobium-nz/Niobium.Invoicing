using System.Globalization;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    [DataRow(long.MinValue)]
    [DataRow(long.MaxValue)]
    public async Task Biller_scoped_lines_keep_equal_invoice_and_line_ids_in_separate_partitions(long itemID)
    {
        IssueInvoiceRequest first = await NewRequest();
        IssueInvoiceRequest second = await NewRequest();
        long id = first.InvoiceID;
        IServiceProvider services = host!.Services;
        IRepository<Billee> customers = services.GetRequiredService<IRepository<Billee>>();
        Invoice firstInvoice = await InvoiceFor(first);
        Invoice secondInvoice = await InvoiceFor(second);

        InvoiceItem firstLine = first.InvoiceItems[0];
        firstLine.ID = itemID;
        InvoiceItem secondLine = second.InvoiceItems[0];
        secondLine.Invoice = firstInvoice.Created;
        secondLine.ID = itemID;
        secondLine.Quantity = 3;
        secondLine.LineTotalCents = checked(secondLine.UnitPriceCents * secondLine.Quantity);

        IRepository<InvoiceItem> legacy = services.GetRequiredService<IRepository<InvoiceItem>>();
        await legacy.CreateAsync([firstLine]);
        IRepository<BillerInvoiceItem> scoped = services.GetRequiredService<IRepository<BillerInvoiceItem>>();
        await scoped.CreateAsync([BillerInvoiceItem.ForInvoice(firstInvoice, firstLine),
            BillerInvoiceItem.ForInvoice(secondInvoice, secondLine)]);
        string firstPartition = BillerInvoiceItem.BuildPartitionKey(first.BillerID, id);
        string secondPartition = BillerInvoiceItem.BuildPartitionKey(second.BillerID, id);
        string itemKey = itemID.ToString(CultureInfo.InvariantCulture);
        string legacyPartition = InvoiceItem.BuildPartitionKey(id);
        TableClient table = tableService!.GetTableClient(prefix + nameof(BillerInvoiceItem));
        TableEntity firstRaw = (await table.GetEntityAsync<TableEntity>(firstPartition, itemKey)).Value;
        TableEntity secondRaw = (await table.GetEntityAsync<TableEntity>(secondPartition, itemKey)).Value;
        Assert.AreNotEqual(firstRaw.PartitionKey, secondRaw.PartitionKey);
        Assert.AreEqual(itemKey, firstRaw.RowKey);
        Assert.AreEqual(itemKey, secondRaw.RowKey);

        BillerInvoiceItem firstStored = (await scoped.RetrieveAsync(firstPartition, itemKey))!;
        BillerInvoiceItem secondStored = (await scoped.RetrieveAsync(secondPartition, itemKey))!;
        InvoiceItem restoredFirst = firstStored.ReadLine(firstInvoice);
        InvoiceItem restoredSecond = secondStored.ReadLine(secondInvoice);
        Assert.IsTrue(InvoiceRevision.MatchesLines([firstLine], [restoredFirst]));
        Assert.IsTrue(InvoiceRevision.MatchesLines([secondLine], [restoredSecond]));
        Assert.AreEqual(firstRaw.ETag.ToString(), restoredFirst.ETag);
        Assert.AreEqual(secondRaw.ETag.ToString(), restoredSecond.ETag);
        Assert.ThrowsExactly<ApplicationException>(() => firstStored.ReadLine(secondInvoice));
        Assert.ThrowsExactly<ApplicationException>(() => secondStored.ReadLine(firstInvoice));

        // Use the same open generic construction as the framework registration.
        Type legacyRepository = typeof(CloudTableRepository<>).MakeGenericType(typeof(InvoiceItem));
        IRepository<InvoiceItem> legacyReader = (IRepository<InvoiceItem>)ActivatorUtilities.CreateInstance(services, legacyRepository);
        legacyRepository.GetProperty(nameof(CloudTableRepository<BillerInvoiceItem>.TableName))!
            .SetValue(legacyReader, nameof(BillerInvoiceItem));
        await Assert.ThrowsExactlyAsync<FormatException>(() => legacyReader.RetrieveAsync(firstPartition, itemKey));

        InvoiceItem source = (await legacy.RetrieveAsync(legacyPartition, itemKey))!;
        Assert.IsTrue(InvoiceRevision.MatchesLines([source], [restoredFirst]));
        restoredFirst.Quantity = 2;
        restoredFirst.LineTotalCents = checked(restoredFirst.UnitPriceCents * restoredFirst.Quantity);
        await scoped.UpdateAsync([BillerInvoiceItem.ForInvoice(firstInvoice, restoredFirst)], preconditionCheck: true);
        InvoiceItem editedCopy = (await scoped.RetrieveAsync(firstPartition, itemKey))!.ReadLine(firstInvoice);
        InvoiceItem retainedSource = (await legacy.RetrieveAsync(legacyPartition, itemKey))!;
        Assert.IsTrue(InvoiceRevision.MatchesLines([restoredFirst], [editedCopy]));
        Assert.IsFalse(InvoiceRevision.MatchesLines([retainedSource], [editedCopy]));
        Assert.AreEqual(source.ETag, retainedSource.ETag);
        Assert.AreEqual(secondRaw.ETag, (await table.GetEntityAsync<TableEntity>(secondPartition, itemKey)).Value.ETag);

        async Task<Invoice> InvoiceFor(IssueInvoiceRequest request)
        {
            Biller owner = profiles[(request.Tenant, request.BillerID)];
            Billee customer = (await customers.RetrieveAsync(Billee.BuildPartitionKey(request.BillerID),
                Billee.BuildRowKey(request.BilleeID)))!;
            return Invoice.BuildNew(id, owner, customer);
        }
    }
}
