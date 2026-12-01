using System.Net;
using System.Text.Json;
using Azure.Data.Tables;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_soft_delete_is_owner_only_replay_safe_and_preserves_a_legacy_saved_link()
    {
        long id = await SeedInvoice(recipient: String.Empty, legacyFrozen: true);
        TableEntity before = await Read(id);
        string token = before.GetString(nameof(Invoice.Token))!;
        SoftDeleteInvoiceRequest command = new()
        {
            Operation = Guid.NewGuid(),
            Reason = "Archive an owned synthetic invoice"
        };
        string credential = Token(biller, tenant);
        using (HttpResponseMessage anonymous = await LifecycleRequest(id, "soft-delete", command, null))
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (HttpResponseMessage wrongGroup = await LifecycleRequest(id, "soft-delete", command, Token(biller, Guid.NewGuid())))
            Assert.AreEqual(HttpStatusCode.Forbidden, wrongGroup.StatusCode);
        using (HttpResponseMessage wrongBiller = await LifecycleRequest(id, "soft-delete", command, Token(Guid.NewGuid(), tenant)))
            Assert.AreEqual(HttpStatusCode.Forbidden, wrongBiller.StatusCode);
        Assert.AreEqual(before.ETag, (await Read(id)).ETag);

        InvoiceSoftDeletion deletion = await SoftDelete(id, command, credential);
        Assert.AreEqual(command.Operation, deletion.Operation);
        Assert.AreEqual(biller, deletion.Actor);
        Assert.AreEqual(command.Reason, deletion.Reason);
        TableEntity archived = await Read(id);
        Assert.IsTrue(archived.GetString(nameof(Invoice.Token)) == token, "The legacy link token must be preserved.");
        Assert.AreEqual(deletion, InvoiceCheckpoint.ReadEvidence(archived).SoftDeletion);
        Assert.AreEqual(deletion, await SoftDelete(id, command, credential));
        Assert.AreEqual(archived.ETag, (await Read(id)).ETag);

        using (HttpResponseMessage status = await LifecycleRequest(id, "status", null, credential))
            Assert.AreEqual(HttpStatusCode.NotFound, status.StatusCode);
        using (HttpResponseMessage edit = await Post(Request(id), credential))
            Assert.AreEqual(HttpStatusCode.Conflict, edit.StatusCode);
        using (HttpResponseMessage view = await http.GetAsync($"/{biller}/invoices/{id}?token={Uri.EscapeDataString(token)}"))
            Assert.AreEqual(HttpStatusCode.OK, view.StatusCode);
        using (HttpResponseMessage denied = await LifecycleRequest(id, "history", null, Token(biller, Guid.NewGuid())))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        InvoiceHistoryPage latest = await HistoryPage(id);
        Assert.AreEqual(InvoiceChangeKind.SoftDeleted, latest.Entry!.Change.Kind);
        Assert.AreEqual(deletion, latest.Entry.Snapshot.Lifecycle!.SoftDeletion);
        Assert.IsNull(latest.Entry.Snapshot.Invoice.Token);
        Assert.HasCount(1, latest.Entry.Snapshot.Lines);
        Assert.IsNotNull(latest.Continuation);
        InvoiceHistoryPage prior = await HistoryPage(id, latest.Continuation);
        Assert.AreEqual(InvoiceChangeKind.ObservedBaseline, prior.Entry!.Change.Kind);
        Assert.AreEqual(latest.Entry.Snapshot.Invoice.GrandTotalCents, prior.Entry.Snapshot.Invoice.GrandTotalCents);
        Assert.AreEqual(archived.ETag, (await Read(id)).ETag);
    }

    private static async Task<InvoiceSoftDeletion> SoftDelete(long id, SoftDeleteInvoiceRequest command, string credential)
    {
        using HttpResponseMessage response = await LifecycleRequest(id, "soft-delete", command, credential);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        return JsonSerializer.Deserialize<InvoiceSoftDeletion>(await response.Content.ReadAsStringAsync(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("Soft-deletion evidence was missing.");
    }
}
