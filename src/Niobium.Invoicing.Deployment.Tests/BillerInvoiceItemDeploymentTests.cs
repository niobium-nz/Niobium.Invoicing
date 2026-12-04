using System.Net;
using Azure;
using Azure.Data.Tables;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_scoped_checkpoint_selects_the_owned_line_for_edits_history_rendering_and_grants()
    {
        long id = await SeedInvoice(recipient: String.Empty);
        IssueInvoiceRequest request = Request(id);
        string credential = Token(biller, tenant);
        using (HttpResponseMessage issued = await Post(request, credential))
            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);

        TableEntity parent = await Read(id);
        VerifyOwnedRestoreInvoice(parent, id);
        string invoiceKey = Invoice.BuildRowKey(id);
        string rowKey = InvoiceItem.BuildRowKey(1);
        TableClient legacy = tables.GetTableClient(nameof(InvoiceItem));
        TableEntity retained = (await legacy.GetEntityAsync<TableEntity>(invoiceKey, rowKey)).Value;
        Assert.AreEqual(itemSubject, retained.GetString(nameof(InvoiceItem.Subject)));
        await RequireUnsharedFixtureParent(biller, id, parent.ETag);

        TableClient scoped = tables.GetTableClient(nameof(BillerInvoiceItem));
        string partition = BillerInvoiceItem.BuildPartitionKey(biller, id);
        TableEntity copy = new(retained.ToDictionary(field => field.Key, field => field.Value))
        {
            PartitionKey = partition,
            RowKey = rowKey,
            Timestamp = null,
            ETag = default
        };
        await scoped.AddEntityAsync(copy);
        Assert.IsTrue(scopedItemFixtures.Add((biller, id)));
        InvoiceCheckpoint.SelectBillerScopedFixtureItems(parent);
        await tables.GetTableClient(nameof(Invoice)).UpdateEntityAsync(parent, parent.ETag, TableUpdateMode.Merge);
        Assert.IsTrue(InvoiceCheckpoint.HasBillerScopedItems(await Read(id)));

        const string description = "Scoped TEST quantity edit";
        request.InvoiceItems[0].Quantity = 3;
        request.InvoiceItems[0].Description = description;
        using (HttpResponseMessage edited = await Post(request, credential))
            Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode);

        TableEntity checkpoint = await Read(id);
        Assert.IsTrue(InvoiceCheckpoint.HasBillerScopedItems(checkpoint));
        Assert.AreNotEqual(parent.ETag, checkpoint.ETag);
        var history = (await ReadHistory(id))[0];
        Assert.AreEqual(InvoiceCheckpoint.ReadHistoryReference(checkpoint), history.Revision.ID);
        InvoiceItem line = history.Snapshot.Lines.Single();
        Assert.AreEqual(description, line.Description);
        Assert.AreEqual(3, line.Quantity);
        TableEntity unchanged = (await legacy.GetEntityAsync<TableEntity>(invoiceKey, rowKey)).Value;
        Assert.AreEqual(retained.ETag, unchanged.ETag);
        Assert.AreEqual(1, unchanged.GetInt32(nameof(InvoiceItem.Quantity)));

        using (HttpRequestMessage render = new(HttpMethod.Get, $"/debug/{biller}/invoices/{id}"))
        {
            render.Headers.Add("x-functions-key", await ReadExistingTestFunctionKey());
            using HttpResponseMessage html = await http.SendAsync(render);
            Assert.AreEqual(HttpStatusCode.OK, html.StatusCode);
            Assert.IsTrue((await html.Content.ReadAsStringAsync()).Contains(description, StringComparison.Ordinal),
                "The debug view must render the scoped line edit.");
        }

        using HttpResponseMessage response = await ItemResourceToken(invoiceKey, credential, nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StorageSignature signature = await ReadStorageSignature(response);
        Assert.IsFalse(String.IsNullOrWhiteSpace(signature.Signature));
        Assert.AreEqual(nameof(BillerInvoiceItem), signature.Control.Resource);
        Assert.AreEqual((int)DatabasePermissions.Query, signature.Control.Permission);
        Assert.AreEqual(partition, signature.Control.StartPartitionKey);
        Assert.AreEqual(partition, signature.Control.EndPartitionKey);

        TableClientOptions options = new();
        options.Retry.MaxRetries = 0;
        TableClient reader = new(new Uri(tables.Uri, nameof(BillerInvoiceItem)),
            new AzureSasCredential(signature.Signature), options);
        (int status, TableEntity? editedLine) = await SasRead(reader, partition, rowKey);
        Assert.AreEqual(200, status);
        Assert.IsNotNull(editedLine);
        Assert.AreEqual(3, editedLine.GetInt32(nameof(InvoiceItem.Quantity)));
        Assert.AreEqual(description, editedLine.GetString(nameof(InvoiceItem.Description)));
        // The row already exists. An unexpectedly writable grant still cannot create a duplicate.
        Assert.AreEqual(403, await SasInsert(reader, copy));

        using HttpResponseMessage oldGrant = await ItemResourceToken(invoiceKey, credential);
        Assert.AreEqual(HttpStatusCode.Forbidden, oldGrant.StatusCode);
        using HttpResponseMessage wrongOwner = await ItemResourceToken(invoiceKey, Token(Guid.NewGuid(), tenant), nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOwner.StatusCode);
        using HttpResponseMessage wrongGroup = await ItemResourceToken(invoiceKey, Token(biller, Guid.NewGuid()), nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongGroup.StatusCode);
    }
}
