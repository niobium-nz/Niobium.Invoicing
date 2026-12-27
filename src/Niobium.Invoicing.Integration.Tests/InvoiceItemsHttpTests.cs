using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Application_items_return_only_the_owned_scoped_rows_without_rewriting_storage()
    {
        IssueInvoiceRequest legacy = await NewRequest();
        IssueInvoiceRequest first = await NewRequest();
        IssueInvoiceRequest second = await NewRequest();
        long id = legacy.InvoiceID;
        string numericID = id.ToString(CultureInfo.InvariantCulture);
        first.InvoiceID = id;
        second.InvoiceID = id;
        first.InvoiceItems[0].Invoice = Invoice.ParseID(id);
        first.InvoiceItems[0].ID = 10;
        first.InvoiceItems[0].Subject = "First shaped owner / line 10";
        first.InvoiceItems[0].Quantity = 3;
        first.InvoiceItems = [first.InvoiceItems[0], new()
        {
            Invoice = Invoice.ParseID(id),
            ID = 2,
            Subject = "First shaped owner / line 2",
            UnitPriceCurrency = "NZD",
            LineTotalCurrency = "NZD",
            Quantity = 1,
            UnitPriceCents = 50,
        }];
        second.InvoiceItems[0].Invoice = Invoice.ParseID(id);
        second.InvoiceItems[0].ID = 10;
        second.InvoiceItems[0].Subject = "Second shaped owner";
        second.InvoiceItems[0].Quantity = 8;

        IssueFlow issuing = host!.Services.GetRequiredService<IssueFlow>();
        await RunWithOrdinaryPlacement(InvoiceItemLayout.Legacy, () => issuing.RunAsync(legacy, null, default));
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => issuing.RunAsync(first, null, default));
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => issuing.RunAsync(second, null, default));

        TableClient parents = tableService!.GetTableClient(prefix + nameof(Invoice));
        TableClient items = tableService!.GetTableClient(prefix + nameof(BillerInvoiceItem));
        string parentKey = Invoice.BuildRowKey(id);
        string firstOwner = Invoice.BuildPartitionKey(first.BillerID);
        string partition = BillerInvoiceItem.BuildPartitionKey(first.BillerID, id);
        TableEntity parent = (await parents.GetEntityAsync<TableEntity>(firstOwner, parentKey)).Value;
        TableEntity line = (await items.GetEntityAsync<TableEntity>(partition, "10")).Value;
        InvoiceLifecycleFunctions handler = new(host.Services.GetRequiredService<InvoiceLifecycleFlow>());
        HttpRequest owner = await ItemRequestAsync(first.BillerID, first.Tenant);
        JsonResult result = (JsonResult)await handler.GetInvoiceItems(owner, firstOwner, numericID, default);
        Assert.AreEqual("no-store", owner.HttpContext.Response.Headers.CacheControl.ToString());
        using JsonDocument response = JsonDocument.Parse(JsonSerializer.Serialize(
            result.Value, (JsonSerializerOptions)result.SerializerSettings!));
        JsonElement[] rows = response.RootElement.EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new long[] { 2, 10 }, rows.Select(row => row.GetProperty("id").GetInt64()).ToArray());
        Assert.AreEqual("First shaped owner / line 10", rows[1].GetProperty("subject").GetString());
        Assert.AreEqual(first.InvoiceItems[0].UnitPriceCents * 3, rows[1].GetProperty("lineTotalCents").GetInt64());
        Assert.IsFalse(rows[1].TryGetProperty("eTag", out _) || rows[1].TryGetProperty("invoiceIdentity", out _));

        HttpRequest another = await ItemRequestAsync(second.BillerID, second.Tenant);
        JsonResult separate = (JsonResult)await handler.GetInvoiceItems(another, Invoice.BuildPartitionKey(second.BillerID), numericID, default);
        Assert.AreEqual("Second shaped owner", ((InvoiceItem[])separate.Value!).Single().Subject);
        StatusCodeResult wrongOwner = (StatusCodeResult)await handler.GetInvoiceItems(another, firstOwner, numericID, default);
        Assert.AreEqual(StatusCodes.Status403Forbidden, wrongOwner.StatusCode);
        await ExpectFlowError(await ItemRequestAsync(first.BillerID, Guid.NewGuid()), firstOwner, numericID, 403);
        await ExpectFlowError(await ItemRequestAsync(legacy.BillerID, legacy.Tenant), Invoice.BuildPartitionKey(legacy.BillerID), numericID, 409);
        await ExpectFlowError(owner, firstOwner, (id + 912345).ToString(CultureInfo.InvariantCulture), 404);

        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.GetInvoiceItems(new DefaultHttpContext().Request, firstOwner, numericID, default));
        HttpRequest syntheticMcpPrincipal = new DefaultHttpContext
        {
            User = new(new ClaimsIdentity(
                [new(ClaimTypes.Sid, firstOwner), new(ClaimTypes.GroupSid, first.Tenant.ToString("D"))],
                InvoiceMcpOAuthTokenService.AuthenticationScheme)),
        }.Request;
        Assert.IsInstanceOfType<UnauthorizedResult>(await handler.GetInvoiceItems(syntheticMcpPrincipal, firstOwner, numericID, default));
        Assert.IsInstanceOfType<BadRequestResult>(await handler.GetInvoiceItems(owner, firstOwner, "garbage", default));
        Assert.IsInstanceOfType<BadRequestResult>(await handler.GetInvoiceItems(owner, "garbage", numericID, default));
        Assert.IsInstanceOfType<BadRequestResult>(await handler.GetInvoiceItems(owner, firstOwner, "0", default));
        Assert.AreEqual(parent.ETag, (await parents.GetEntityAsync<TableEntity>(firstOwner, parentKey)).Value.ETag);
        Assert.AreEqual(line.ETag, (await items.GetEntityAsync<TableEntity>(partition, "10")).Value.ETag);
        Assert.IsEmpty(messages);

        // A physically inconsistent scoped partition cannot masquerade as committed
        // content even when the ready parent itself has not changed.
        line["Subject"] = "Unexplained synthetic edit";
        await items.UpdateEntityAsync(line, line.ETag, TableUpdateMode.Merge);
        await ExpectFlowError(owner, firstOwner, numericID, 409);
        Assert.AreEqual(parent.ETag, (await parents.GetEntityAsync<TableEntity>(firstOwner, parentKey)).Value.ETag);

        IRepository<Invoice> invoiceRepo = host.Services.GetRequiredService<IRepository<Invoice>>();
        Invoice saved = (await invoiceRepo.RetrieveAsync(firstOwner, parentKey))!;
        saved.SetPreparationStage(InvoicePreparationStage.Preparing);
        await invoiceRepo.UpdateAsync([saved], preconditionCheck: true);
        await ExpectFlowError(owner, firstOwner, numericID, 409);

        await host.Services.GetRequiredService<InvoiceLifecycleFlow>().SoftDeleteAsync(second.BillerID, id, second.Tenant,
            new() { Operation = Guid.NewGuid(), Reason = "Disposable scoped items fixture" });
        await ExpectFlowError(another, Invoice.BuildPartitionKey(second.BillerID), numericID, 404);

        async Task ExpectFlowError(HttpRequest request, string issuer, string value, int code)
        {
            ApplicationException error = await Assert.ThrowsExactlyAsync<ApplicationException>(() => handler.GetInvoiceItems(request, issuer, value, default));
            Assert.AreEqual(code, error.ErrorCode);
            Assert.AreEqual("no-store", request.HttpContext.Response.Headers.CacheControl.ToString());
        }
    }

    [TestMethod]
    public async Task Application_items_accept_committed_empty_scoped_legacy_channel_invoice()
    {
        IssueInvoiceRequest empty = await NewRequest();
        empty.InvoiceItems = [];
        IssueFlow issuing = host!.Services.GetRequiredService<IssueFlow>();
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => issuing.RunAsync(empty, null, default));

        var repo = host.Services.GetRequiredService<IRepository<Invoice>>();
        string owner = Invoice.BuildPartitionKey(empty.BillerID);
        Invoice stored = (await repo.RetrieveAsync(owner, Invoice.BuildRowKey(empty.InvoiceID)))!;
        Assert.AreEqual(InvoicePreparationStage.Ready, stored.GetPreparationStage());
        Assert.AreEqual(InvoiceItemLayout.BillerScoped, InvoiceItemStore.GetLayout(stored));
        InvoiceLifecycleFunctions handler = new(host.Services.GetRequiredService<InvoiceLifecycleFlow>());
        HttpRequest request = await ItemRequestAsync(empty.BillerID, empty.Tenant);
        JsonResult result = (JsonResult)await handler.GetInvoiceItems(request, owner,
            empty.InvoiceID.ToString(CultureInfo.InvariantCulture), default);
        Assert.IsEmpty((InvoiceItem[])result.Value!);
        Assert.AreEqual("no-store", request.HttpContext.Response.Headers.CacheControl.ToString());
        Assert.IsEmpty(messages);
    }

    private static async Task<HttpRequest> ItemRequestAsync(Guid owner, Guid group)
    {
        Claim[] claims = [new(ClaimTypes.Sid, owner.ToString("D")), new(ClaimTypes.GroupSid, group.ToString("D"))];
        ClaimsPrincipal principal = await HttpBoundaryTests.Parser().ParseAsync(HttpBoundaryTests.Token(claims));
        return new DefaultHttpContext { User = principal }.Request;
    }
}
