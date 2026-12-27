using System.Net;
using Azure.Data.Tables;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    [TestMethod]
    public async Task Deployed_manual_email_keeps_invalid_rendering_settings_ready()
    {
        string recipient = Required("TEST_NOTIFICATION_RECIPIENT");
        Assert.IsTrue(System.Net.Mail.MailAddress.TryCreate(recipient, out _), "A valid approved TEST mailbox is required.");
        long id = await SeedInvoice(recipient: recipient, configure: (invoice, _) => invoice.Culture = "invalid/culture");
        using HttpResponseMessage issued = await Post(Request(id), Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        TableEntity before = await Read(id);
        Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(before));
        Assert.AreEqual("invalid/culture", before.GetString(nameof(Invoice.Culture)));

        using HttpRequestMessage send = new(HttpMethod.Get, $"/email/{biller}/invoices/{id}");
        send.Headers.Add("x-functions-key", await ReadExistingTestFunctionKey());
        // A failed response can follow an accepted send. Retain the fixture until rejection is proven.
        Assert.IsTrue(invoices.Remove((biller, id)));
        RememberSyntheticCleanup(biller,id,null,null,"manual-rendering-invoice",true);
        await RequireRetainedTestReleaseAsync();
        using HttpResponseMessage rejected = await http.SendAsync(send);
        Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode);
        TableEntity after = await Read(id);
        Assert.AreEqual(before.ETag, after.ETag);
        Assert.AreEqual(PreparationCheckpoint.Ready, InvoiceCheckpoint.ReadActive(after));
        Assert.IsFalse(after.ContainsKey(nameof(Invoice.Delivered)));
        Assert.IsNull(InvoiceCheckpoint.ReadEvidence(after).FrozenRecipientLink);
        invoices.Add((biller, id));
        ForgetSyntheticCleanup(biller,id,null,null,"manual-rendering-invoice");
    }

    [TestMethod]
    [DataRow(9_007_199_254_740_992L, "NZD$90,071,992,547,409.92")]
    [DataRow(9_007_199_254_740_993L, "NZD$90,071,992,547,409.93")]
    public async Task Deployed_invoice_html_preserves_adjacent_stored_cents(long cents, string expected)
    {
        long id = await SeedInvoice(recipient: string.Empty, legacyFrozen: true, configure: (invoice, lines) =>
        {
            invoice.SubtotalCents = cents;
            invoice.GrandTotalCents = cents;
            invoice.TaxCents = 0;
            invoice.TaxRatePercentile = 0;
            InvoiceItem line = lines.Single();
            line.UnitPriceCents = cents;
            line.LineTotalCents = cents;
        });
        TableEntity before = await Read(id);
        string? token = before.GetString(nameof(Invoice.Token));
        Assert.IsNotNull(token);
        using HttpResponseMessage view = await http.GetAsync($"/{biller}/invoices/{id}?token={Uri.EscapeDataString(token)}");
        Assert.AreEqual(HttpStatusCode.OK, view.StatusCode);
        string html = await view.Content.ReadAsStringAsync();
        Assert.Contains($"<td class=\"text-center\">{expected}</td>", html);
        Assert.Contains($"<td class=\"text-right\">{expected}</td>", html);
        Assert.HasCount(3, html.Split($"<span class=\"text-inverse\">{expected}</span>", StringSplitOptions.None));
        Assert.AreEqual(before.ETag, (await Read(id)).ETag);
    }
}
