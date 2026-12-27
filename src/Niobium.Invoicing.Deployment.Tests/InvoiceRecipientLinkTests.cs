using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    [DataRow("active", HttpStatusCode.OK)]
    [DataRow("expired", HttpStatusCode.Forbidden)]
    [DataRow("revoked", HttpStatusCode.Forbidden)]
    public async Task Deployed_public_view_enforces_committed_managed_link_state(string state, HttpStatusCode expected)
    {
        string token = "v3." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        InvoiceRecipientLink link = new(Guid.NewGuid(), 1,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token))),
            now.AddHours(-2), state == "expired" ? now.AddHours(-1) : now.AddHours(1),
            state == "revoked" ? now.AddMinutes(-1) : null);
        long id = await SeedManagedLinkFixture(link);
        string route = $"/{biller}/invoices/{id}";
        TableEntity before = await Read(id);
        Assert.AreEqual(link, InvoiceCheckpoint.ReadEvidence(before).RecipientLink);

        using HttpResponseMessage result = await http.GetAsync($"{route}?token={token}");
        Assert.AreEqual(expected, result.StatusCode);
        using HttpResponseMessage other = await http.GetAsync($"{route}?token=v3.{new string('0', 64)}");
        Assert.AreEqual(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.AreEqual(before.ETag, (await Read(id)).ETag);
        if (expected != HttpStatusCode.OK)
            return;

        Assert.IsTrue(result.Headers.CacheControl?.NoStore == true);
        Assert.IsTrue(result.Headers.TryGetValues("Referrer-Policy", out IEnumerable<string>? policy)
            && policy.Single() == "no-referrer");
        Assert.Contains(itemSubject, await result.Content.ReadAsStringAsync());

        using HttpResponseMessage cancelled = await LifecycleRequest(id, "cancel",
            new CancelInvoiceRequest { Operation = Guid.NewGuid(), Reason = "Cancel synthetic managed-link fixture" },
            Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);
        TableEntity after = await Read(id);
        Assert.AreEqual(link, InvoiceCheckpoint.ReadEvidence(after).RecipientLink);
        Assert.IsFalse(after.ContainsKey(nameof(Invoice.Token)));
        using HttpResponseMessage cancelledView = await http.GetAsync($"{route}?token={token}");
        Assert.AreEqual(HttpStatusCode.OK, cancelledView.StatusCode);
        Assert.Contains("Not payable", await cancelledView.Content.ReadAsStringAsync());
        Assert.AreEqual(after.ETag, (await Read(id)).ETag);
    }

    [TestMethod]
    public async Task Deployed_owner_can_replace_and_revoke_a_managed_link_with_audit_and_exact_retry()
    {
        string originalToken = "v3." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        InvoiceRecipientLink original = new(Guid.NewGuid(), 1,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(originalToken))),
            now.AddMinutes(-1), now.AddHours(1));
        long id = await SeedManagedLinkFixture(original);
        ChangeInvoiceRecipientLinkRequest replace = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = original.Generation, Reason = "Synthetic billee requests a replacement"
        };
        using HttpResponseMessage wrongGroup = await LifecycleRequest(id, "recipient-link/replace", replace, Token(biller, Guid.NewGuid()));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongGroup.StatusCode);
        using HttpResponseMessage applied = await LifecycleRequest(id, "recipient-link/replace", replace, Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, applied.StatusCode);
        Assert.IsTrue(applied.Headers.CacheControl?.NoStore == true);
        InvoiceRecipientLinkResult? replacement = await applied.Content.ReadFromJsonAsync<InvoiceRecipientLinkResult>();
        Assert.IsNotNull(replacement);
        Assert.AreEqual(TimeSpan.FromDays(90), replacement.Link.ExpiresAt - replacement.Link.IssuedAt);
        Uri replacementUri = await VerifiedPublicRecipientLink(replacement.Url, biller, id);
        HttpStatusCode replacementView = await ReadManagedPublicLinkStatus(replacementUri);
        Assert.AreEqual(HttpStatusCode.OK, replacementView);
        using HttpResponseMessage oldView = await http.GetAsync($"/{biller}/invoices/{id}?token={originalToken}");
        Assert.AreEqual(HttpStatusCode.Forbidden, oldView.StatusCode);

        TableEntity saved = await Read(id);
        using HttpResponseMessage retry = await LifecycleRequest(id, "recipient-link/replace", replace, Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        InvoiceRecipientLinkResult? replay = await retry.Content.ReadFromJsonAsync<InvoiceRecipientLinkResult>();
        Assert.IsTrue(replacement == replay, "Exact retry must preserve the replacement response.");
        Assert.AreEqual(saved.ETag, (await Read(id)).ETag);
        using HttpResponseMessage status = await LifecycleRequest(id, "recipient-link", null, Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, status.StatusCode);
        Assert.AreEqual(replacement.Link, await status.Content.ReadFromJsonAsync<InvoiceRecipientLinkDetails>());

        ChangeInvoiceRecipientLinkRequest revoke = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = replacement.Link.Generation, Reason = "Synthetic access removal"
        };
        using HttpResponseMessage removed = await LifecycleRequest(id, "recipient-link/revoke", revoke, Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode);
        InvoiceRecipientLinkResult? revoked = await removed.Content.ReadFromJsonAsync<InvoiceRecipientLinkResult>();
        Assert.IsNotNull(revoked);
        Assert.IsNull(revoked.Url);
        Assert.IsNotNull(revoked.Link.RevokedAt);
        HttpStatusCode revokedView = await ReadManagedPublicLinkStatus(replacementUri);
        Assert.AreEqual(HttpStatusCode.Forbidden, revokedView);
        var history = await ReadHistory(id, expectedLifecycleVersion: 6);
        Assert.AreEqual(InvoiceChangeKind.RecipientLinkRevoked, history[0].Revision.ReadChange().Kind);
        Assert.AreEqual(revoke.Operation, history[0].Snapshot.Lifecycle!.RecipientLinkChange!.Operation);
        Assert.AreEqual(InvoiceChangeKind.RecipientLinkReplaced, history[1].Revision.ReadChange().Kind);
        Assert.AreEqual(replace.Operation, history[1].Snapshot.Lifecycle!.RecipientLinkChange!.Operation);
    }

    private static async Task<Uri> VerifiedPublicRecipientLink(string? url, Guid owner, long id)
    {
        bool parsed = Uri.TryCreate(url, UriKind.Absolute, out Uri? link);
        Assert.IsTrue(parsed, "A replacement must include an absolute public URL.");
        Assert.IsNotNull(link);
        string app = await VerifiedTestFunctionApp();
        string hosts = await ReadAzureValue("resource", "show", "--resource-group", Required("AZURE_RESOURCE_GROUP"),
            "--name", app, "--resource-type", "Microsoft.Web/sites", "--api-version", "2024-11-01",
            "--query", "properties.hostNames");
        Assert.IsTrue(link.Scheme == Uri.UriSchemeHttps && link.IsDefaultPort
            && link.UserInfo.Length == 0 && link.Fragment.Length == 0
            && link.AbsolutePath == $"/{owner}/invoices/{id}"
            && hosts.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains(link.Host, StringComparer.OrdinalIgnoreCase),
            "The replacement must address the owned invoice on a verified TEST hostname.");
        return link;
    }

    private static async Task<HttpStatusCode> ReadManagedPublicLinkStatus(Uri link)
    {
        try
        {
            using HttpResponseMessage response = await http.GetAsync(link);
            return response.StatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            throw new AssertFailedException("The TEST public recipient link could not be read.");
        }
    }

    private static async Task<long> SeedManagedLinkFixture(InvoiceRecipientLink link)
    {
        // Arrange a fresh owned invoice before any HTTP mutation or use of its seed token.
        long id = await SeedInvoice(recipient: string.Empty, legacyFrozen: true);
        TableEntity observed = await Read(id);
        Assert.AreEqual(billee, observed.GetGuid(nameof(Invoice.Billee)));
        Assert.IsNull(InvoiceCheckpoint.ReadHistoryReference(observed));
        Assert.AreEqual(PreparationCheckpoint.Frozen, InvoiceCheckpoint.ReadActive(observed));
        await RequireUnsharedFixtureParent(biller, id, observed.ETag);
        IRepository<Invoice> invoiceRows = services.GetRequiredService<IRepository<Invoice>>();
        Invoice? invoice = await invoiceRows.RetrieveAsync(observed.PartitionKey, observed.RowKey);
        Assert.IsNotNull(invoice);
        Assert.AreEqual(observed.ETag.ToString(), invoice.ETag);
        InvoiceItem[] lines = await services.GetRequiredService<IRepository<InvoiceItem>>()
            .GetAsync(InvoiceItem.BuildPartitionKey(id)).ToArrayAsync();
        Assert.HasCount(1, lines);
        Assert.AreEqual(itemSubject, lines[0].Subject);

        invoice.Token = null;
        invoice.StoreLifecycle(InvoiceLifecycleSnapshot.Create(InvoicePreparationStage.Frozen) with
        {
            PaymentHistory = InvoicePaymentHistory.NoPayments,
            Delivery = InvoiceDeliveryState.NotRequested
        });
        InvoiceRevision.Prepared prepared = InvoiceRevision.Capture(invoice, lines, InvoiceLineEvidence.Verified,
            new(InvoiceChangeKind.ObservedBaseline, InvoiceChangeAuthority.UnattributedCoreCaller,
                "Synthetic TEST fixture", "Fresh managed recipient link", DateTimeOffset.UtcNow));
        InvoiceHistoryDomain history = new(new(() => services.GetRequiredService<IRepository<InvoiceRevision>>()),
            new(() => services.GetRequiredService<IRepository<InvoiceRevisionPart>>()), []);
        history.Initialize(prepared.Revision);
        await RequireRetainedTestReleaseAsync();
        await history.RecordAsync(prepared);
        invoice.ReferenceHistory(prepared.Revision.ID);
        invoice.ReferenceRecipientLink(link);
        await RequireRetainedTestReleaseAsync();
        await invoiceRows.UpdateAsync([invoice], preconditionCheck: true, mergeIfExists: false);
        return id;
    }
}
