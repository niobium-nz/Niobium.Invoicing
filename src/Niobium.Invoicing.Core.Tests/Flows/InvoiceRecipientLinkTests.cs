using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Domains;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class InvoiceRecipientLinkTests
{
    private static readonly DateTimeOffset Issued = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task Public_reader_applies_the_current_link_and_exact_utc_boundaries_without_writing()
    {
        IssuanceScenario scenario = new();
        await scenario.RunAsync();
        string token = Credential('a');
        InvoiceRecipientLink link = Managed(token);
        Invoice stored = scenario.Stored!;
        stored.SetPreparationStage(InvoicePreparationStage.Frozen);
        stored.ReferenceRecipientLink(link);
        FixedClock clock = new(Issued.AddTicks(-1));
        InvoiceDomain domain = scenario.Domain(clock);
        int before = scenario.InvoiceWrites;

        await Denied(domain, token);
        clock.Now = Issued;
        string html = await domain.BuildHTMLAsync(token, default);
        Assert.Contains("Synthetic customer", html);
        await Denied(domain, token.ToUpperInvariant());
        await Denied(domain, Credential('b'));

        clock.Now = link.ExpiresAt.AddTicks(-1);
        Assert.AreEqual(html, await domain.BuildHTMLAsync(token, default));
        clock.Now = link.ExpiresAt;
        await Denied(domain, token);

        clock.Now = Issued.AddMinutes(1);
        stored.ReferenceRecipientLink(link with { RevokedAt = clock.Now });
        await Denied(domain, token);
        string replacement = Credential('b');
        stored.ReferenceRecipientLink(Managed(replacement));
        await Denied(domain, token);
        Assert.AreEqual(html, await domain.BuildHTMLAsync(replacement, default));
        Assert.AreEqual(before, scenario.InvoiceWrites);
    }

    [TestMethod]
    public async Task Lifecycle_writes_retain_the_managed_link_and_reject_legacy_issuance()
    {
        IssuanceScenario scenario = new();
        await scenario.RunAsync();
        Invoice stored = scenario.Stored!;
        stored.SetPreparationStage(InvoicePreparationStage.Frozen);
        InvoiceLifecycleSnapshot legacy = stored.ReadLifecycle()!;
        string token = Credential('a');
        InvoiceRecipientLink link = Managed(token);
        stored.ReferenceRecipientLink(link);
        Assert.ThrowsExactly<InvalidOperationException>(() => stored.StoreLifecycle(legacy));
        InvoiceDomain domain = scenario.Domain(new FixedClock(Issued));
        int before = scenario.InvoiceWrites;
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => domain.EnsureAccessTokenAsync("synthetic-secret", default));
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => domain.FreezeAsync(scenario.Items, "synthetic-secret", default));
        Assert.AreEqual(before, scenario.InvoiceWrites);

        Guid actor = scenario.Request.BillerID, tenant = scenario.Request.Tenant;
        await domain.SoftDeleteAsync(tenant, actor, new() { Operation = Guid.NewGuid(), Reason = "Archive test invoice" }, Issued);
        await domain.RecordPaymentAsync(tenant, actor, new()
        {
            Operation = Guid.NewGuid(), AmountCents = 1000, Currency = "NZD", OccurredAt = Issued,
            Reason = "Record test receipt", Evidence = "Synthetic receipt reference"
        });

        Invoice archived = scenario.Stored!;
        InvoiceLifecycleSnapshot lifecycle = archived.ReadLifecycle()!;
        Assert.AreEqual(5, lifecycle.Version);
        Assert.AreEqual(link, lifecycle.RecipientLink);
        Assert.IsNotNull(lifecycle.SoftDeletion);
        Assert.IsNotNull(lifecycle.Payments);
        Assert.IsNull(archived.Token);
        string rendered = await domain.BuildHTMLAsync(token, default);
        Assert.Contains("Synthetic customer", rendered);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Public_reader_hides_unsupported_lifecycle_from_unverified_credentials(bool savedLegacyToken)
    {
        IssuanceScenario scenario = new();
        await scenario.RunAsync();
        Invoice stored = scenario.Stored!;
        const string saved = "synthetic-saved-legacy-token";
        stored.Token = savedLegacyToken ? saved : null;
        JsonObject unsupported = JsonNode.Parse(stored.LifecycleData!)!.AsObject();
        unsupported["Version"] = InvoiceLifecycleSnapshot.CurrentVersion + 1;
        typeof(Invoice).GetProperty(nameof(Invoice.LifecycleData))!.SetValue(stored, unsupported.ToJsonString());
        InvoiceDomain domain = scenario.Domain();

        await Denied(domain, Credential('a'));
        if (savedLegacyToken)
        {
            ApplicationException error = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
                domain.BuildHTMLAsync(saved, default));
            Assert.AreEqual(409, error.ErrorCode);
        }
    }

    private static async Task Denied(InvoiceDomain domain, string token)
    {
        ApplicationException response = await Assert.ThrowsExactlyAsync<ApplicationException>(() => domain.BuildHTMLAsync(token, default));
        Assert.AreEqual(403, response.ErrorCode);
    }

    private static string Credential(char digit) => "v3." + new string(digit, 64);

    private static InvoiceRecipientLink Managed(string token) => new(Guid.NewGuid(), 1,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token))), Issued, Issued.AddHours(1));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
