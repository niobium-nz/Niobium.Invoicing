using System.Net;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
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

        TableEntity retained = await ScopeIssuedFixtureItems(id);
        TableEntity selected = await Read(id);
        VerifyOwnedRestoreInvoice(selected, id, InvoiceItemLayout.BillerScoped);
        string invoiceKey = Invoice.BuildRowKey(id);
        string rowKey = InvoiceItem.BuildRowKey(1);
        TableClient legacy = tables.GetTableClient(nameof(InvoiceItem));
        string partition = BillerInvoiceItem.BuildPartitionKey(biller, id);

        const string description = "Scoped TEST quantity edit";
        request.InvoiceItems[0].Quantity = 3;
        request.InvoiceItems[0].Description = description;
        using (HttpResponseMessage edited = await Post(request, credential))
            Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode);

        TableEntity checkpoint = await Read(id);
        Assert.IsTrue(InvoiceCheckpoint.HasBillerScopedItems(checkpoint));
        Assert.AreNotEqual(selected.ETag, checkpoint.ETag);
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
        TableEntity duplicate = new(partition, rowKey) { [nameof(InvoiceItem.Subject)] = itemSubject };
        Assert.AreEqual(403, await SasInsert(reader, duplicate));

        using HttpResponseMessage oldGrant = await ItemResourceToken(invoiceKey, credential);
        Assert.AreEqual(HttpStatusCode.Forbidden, oldGrant.StatusCode);
        using HttpResponseMessage wrongOwner = await ItemResourceToken(invoiceKey, Token(Guid.NewGuid(), tenant), nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOwner.StatusCode);
        using HttpResponseMessage wrongGroup = await ItemResourceToken(invoiceKey, Token(biller, Guid.NewGuid()), nameof(BillerInvoiceItem));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongGroup.StatusCode);
    }

    [TestMethod]
    public async Task Deployed_test_issuance_selects_scoped_storage_on_the_first_line_write()
    {
        Guid owner = configuredReferenceBiller
            ?? throw new InvalidOperationException("Fresh TEST issuance requires the configured test biller and its existing profile.");
        TableEntity reference = await Read(referenceInvoice, owner);
        Guid group = reference.GetGuid(nameof(Invoice.Tenant)) ?? Guid.Empty;
        Assert.AreNotEqual(Guid.Empty, group, "The TEST reference invoice must identify its management group.");
        string? currency = reference.GetString(nameof(Invoice.GrandTotalCurrency));
        Assert.IsTrue(currency is "NZD" or "AUD", "The TEST reference invoice must use a supported currency.");

        long id = Invoice.ParseID(DateTimeOffset.UtcNow.AddMilliseconds(invoices.Count));
        string billerKey = Invoice.BuildPartitionKey(owner);
        string invoiceKey = Invoice.BuildRowKey(id);
        string lineKey = InvoiceItem.BuildRowKey(1);
        string scopedPartition = BillerInvoiceItem.BuildPartitionKey(owner, id);
        TableClient legacy = tables.GetTableClient(nameof(InvoiceItem));
        TableClient scoped = tables.GetTableClient(nameof(BillerInvoiceItem));
        await RequireUnsharedFixtureParent(owner, id, observedVersion: null);
        await AssertEmptyPartition(legacy, invoiceKey);
        await AssertEmptyPartition(scoped, scopedPartition);

        Billee fixtureCustomer = Customer(owner, String.Empty);
        fixtureCustomer.Currency = currency!;
        await services.GetRequiredService<IRepository<Billee>>().CreateAsync([fixtureCustomer], replaceIfExist: false);
        TableClient customers = tables.GetTableClient(nameof(Billee));
        TableEntity createdCustomer = (await customers.GetEntityAsync<TableEntity>(billerKey, Billee.BuildRowKey(customer))).Value;
        Assert.IsTrue(createdCustomer.ETag != ETag.All && !String.IsNullOrWhiteSpace(createdCustomer.ETag.ToString()),
            "Customer cleanup requires an observed version.");

        try
        {
            IssueInvoiceRequest request = Request(id);
            request.BillerID = owner;
            request.Tenant = group;
            request.Terms = "Synthetic first scoped pilot issuance";
            request.InvoiceItems[0].UnitPriceCurrency = request.InvoiceItems[0].LineTotalCurrency = currency!;
            using HttpResponseMessage issued = await Post(request, Token(owner, group));
            TableClient parents = tables.GetTableClient(nameof(Invoice));
            NullableResponse<TableEntity> observed = await parents.GetEntityIfExistsAsync<TableEntity>(billerKey, invoiceKey);
            if (observed.HasValue)
            {
                TableEntity saved = observed.Value;
                Assert.IsTrue(saved.GetGuid(nameof(Invoice.Billee)) == customer
                    && saved.GetGuid(nameof(Invoice.Tenant)) == group
                    && saved.GetString(nameof(Invoice.Terms)) == request.Terms,
                    "The pilot runner may clean up only its own invoice.");
                invoices.Add((owner, id));
                Assert.IsTrue(scopedItemFixtures.Add((owner, id)));
            }

            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
            Assert.IsTrue(observed.HasValue && InvoiceCheckpoint.HasBillerScopedItems(observed.Value));
            Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(observed.Value));
            TableEntity stored = (await scoped.GetEntityAsync<TableEntity>(scopedPartition, lineKey)).Value;
            Assert.AreEqual(itemSubject, stored.GetString(nameof(InvoiceItem.Subject)));
            Assert.AreEqual(1, stored.GetInt32(nameof(InvoiceItem.Quantity)));
            await AssertEmptyPartition(legacy, invoiceKey);
            var history = await ReadHistory(id, owner);
            Assert.HasCount(2, history);
            Assert.AreEqual(itemSubject, history[0].Snapshot.Lines.Single().Subject);
        }
        finally
        {
            Response removed = await customers.DeleteEntityAsync(createdCustomer.PartitionKey, createdCustomer.RowKey, createdCustomer.ETag);
            Assert.AreEqual((int)HttpStatusCode.NoContent, removed.Status);
        }

        static async Task AssertEmptyPartition(TableClient table, string partition)
        {
            await foreach (TableEntity _ in table.QueryAsync<TableEntity>(
                TableClient.CreateQueryFilter($"PartitionKey eq {partition}"), maxPerPage: 1))
                Assert.Fail("The pilot requires an empty item partition.");
        }
    }

    private static async Task<TableEntity> ScopeIssuedFixtureItems(long id)
    {
        Assert.Contains((biller, id), invoices, "The runner must own the seeded invoice.");
        TableEntity parent = await Read(id);
        VerifyOwnedRestoreInvoice(parent, id);
        Assert.IsTrue(String.IsNullOrWhiteSpace(parent.GetString(nameof(Invoice.RecipientEmail))),
            "The scoped fixture must have a blank recipient.");
        string invoiceKey = Invoice.BuildRowKey(id);
        string rowKey = InvoiceItem.BuildRowKey(1);
        TableClient legacy = tables.GetTableClient(nameof(InvoiceItem));
        TableEntity retained = (await legacy.GetEntityAsync<TableEntity>(invoiceKey, rowKey)).Value;
        Assert.AreEqual(itemSubject, retained.GetString(nameof(InvoiceItem.Subject)));
        await RequireUnsharedFixtureParent(biller, id, parent.ETag);

        string partition = BillerInvoiceItem.BuildPartitionKey(biller, id);
        TableEntity copy = (Backup(legacy, retained) with { Partition = partition }).BuildEntity();
        await tables.GetTableClient(nameof(BillerInvoiceItem)).AddEntityAsync(copy);
        Assert.IsTrue(scopedItemFixtures.Add((biller, id)));
        InvoiceCheckpoint.SelectBillerScopedFixtureItems(parent);
        await tables.GetTableClient(nameof(Invoice)).UpdateEntityAsync(parent, parent.ETag, TableUpdateMode.Merge);
        return retained;
    }
}
