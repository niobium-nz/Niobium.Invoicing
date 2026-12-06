using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class InvoiceRecipientLinkTests
{
    private static readonly DateTimeOffset Issued = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Managed_link_model_preserves_the_original_v3_credential()
    {
        const long invoiceId = 2300000000000;
        const int keyVersion = 4;
        // Fixed synthetic vector from the original v3 encoder.
        string signingSecret = Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        const string token = "v3.361ebe3dc83b709606d5354cc980d7264059bc9ac0a1e329b521a1325f0b6389";
        const string digest = "1ebdf05800ca1eabf3c7f785f383413e40e628d1a580595e9956456a23c6df11";
        Guid generation = Guid.Parse("33333333-3333-3333-3333-333333333333");
        IssuanceScenario scenario = new();
        Invoice invoice = Invoice.BuildNew(invoiceId, scenario.Biller, scenario.Billee);
        invoice.Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
        invoice.Biller = Guid.Parse("22222222-2222-2222-2222-222222222222");
        InvoiceRecipientLink committed = new(generation, keyVersion, digest, Issued, Issued.AddDays(90));

        Assert.AreEqual(committed,
            InvoiceRecipientLink.Create(invoice, generation, keyVersion, signingSecret, committed.IssuedAt, committed.ExpiresAt));
        Assert.AreEqual(token, committed.RecreateToken(invoice, signingSecret));
        Assert.IsTrue(committed.Authorizes(token, Issued));
        Assert.IsNull(committed.RecreateToken(invoice, Convert.ToBase64String(new byte[32])));
    }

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

    [TestMethod]
    public async Task Owning_biller_can_replace_for_ninety_days_and_revoke_with_an_exact_audited_replay()
    {
        IssuanceScenario scenario = new();
        await scenario.RunAsync();
        string firstToken = Credential('a');
        InvoiceRecipientLink first = Managed(firstToken);
        scenario.Stored!.SetPreparationStage(InvoicePreparationStage.Frozen);
        scenario.Stored.ReferenceRecipientLink(first);
        FixedClock clock = new(Issued.AddMinutes(1));
        InvoiceDomain domain = scenario.Domain(clock);
        Guid biller = scenario.Request.BillerID, tenant = scenario.Request.Tenant;
        ChangeInvoiceRecipientLinkRequest change = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = first.Generation, Reason = "Replacement requested"
        };
        ApplicationException foreign = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            domain.ChangeRecipientLinkAsync(Guid.NewGuid(), biller, change, InvoiceRecipientLinkAction.Replace));
        Assert.AreEqual(403, foreign.ErrorCode);
        ApplicationException missingSecret = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            domain.ChangeRecipientLinkAsync(tenant, biller, change, InvoiceRecipientLinkAction.Replace));
        Assert.AreEqual(409, missingSecret.ErrorCode);
        Assert.AreEqual(first, scenario.Stored!.ReadLifecycle()!.RecipientLink);
        scenario.Options.RecipientLinkSigningSecrets[1] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        InvoiceRecipientLinkResult replacement =
            await domain.ChangeRecipientLinkAsync(tenant, biller, change, InvoiceRecipientLinkAction.Replace);
        Assert.AreEqual(clock.Now.AddDays(90), replacement.Link.ExpiresAt);
        Assert.AreNotEqual(first.Generation, replacement.Link.Generation);
        Assert.IsNotNull(replacement.Url);
        string secondToken = new Uri(replacement.Url).Query["?token=".Length..];
        await Denied(domain, firstToken);
        Assert.Contains("Synthetic customer", await domain.BuildHTMLAsync(secondToken, default));
        Assert.AreEqual(replacement.Link, await domain.GetRecipientLinkAsync(tenant, biller));

        int writes = scenario.InvoiceWrites;
        scenario.Options.GetInvoiceEndpoint = "https://different.example.invalid";
        scenario.Options.RecipientLinkKeyVersion = 2;
        scenario.Options.RecipientLinkSigningSecrets[2] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        InvoiceRecipientLinkResult replay =
            await domain.ChangeRecipientLinkAsync(tenant, biller, change, InvoiceRecipientLinkAction.Replace);
        Assert.IsTrue(replacement == replay, "An exact replay must preserve the approved replacement.");
        Assert.AreEqual(writes, scenario.InvoiceWrites);
        InvoiceHistoryPage audited = await domain.ReadHistoryAsync(tenant, biller);
        Assert.IsNotNull(audited.Entry);
        Assert.AreEqual(InvoiceChangeKind.RecipientLinkReplaced, audited.Entry.Change.Kind);
        Assert.AreEqual(change.Operation, audited.Entry.Snapshot.Lifecycle!.RecipientLinkChange!.Operation);
        Assert.IsFalse(JsonMarshaller.Marshall(audited).Contains(secondToken, StringComparison.Ordinal));

        clock.Now = clock.Now.AddMinutes(1);
        ChangeInvoiceRecipientLinkRequest revoke = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = replacement.Link.Generation, Reason = "Access withdrawn"
        };
        InvoiceRecipientLinkResult revoked =
            await domain.ChangeRecipientLinkAsync(tenant, biller, revoke, InvoiceRecipientLinkAction.Revoke);
        Assert.IsNull(revoked.Url);
        Assert.AreEqual(clock.Now, revoked.Link.RevokedAt);
        Assert.AreEqual(revoked, await domain.ChangeRecipientLinkAsync(tenant, biller, revoke, InvoiceRecipientLinkAction.Revoke));
        await Denied(domain, secondToken);
        ApplicationException stale = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            domain.ChangeRecipientLinkAsync(tenant, biller, change, InvoiceRecipientLinkAction.Replace));
        Assert.AreEqual(409, stale.ErrorCode);
        Assert.AreEqual(6, scenario.Stored!.ReadLifecycle()!.Version);
    }

    [TestMethod]
    public async Task Archived_invoice_keeps_its_existing_link_and_allows_revocation()
    {
        IssuanceScenario scenario = new();
        await scenario.RunAsync();
        string token = Credential('a');
        InvoiceRecipientLink original = Managed(token);
        scenario.Stored!.SetPreparationStage(InvoicePreparationStage.Frozen);
        scenario.Stored.ReferenceRecipientLink(original);
        scenario.Options.RecipientLinkSigningSecrets[1] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        FixedClock clock = new(Issued.AddMinutes(1));
        InvoiceDomain domain = scenario.Domain(clock);
        Guid biller = scenario.Request.BillerID, tenant = scenario.Request.Tenant;
        InvoiceSoftDeletion archive = await domain.SoftDeleteAsync(tenant, biller,
            new() { Operation = Guid.NewGuid(), Reason = "Archive test invoice" }, clock.Now);
        Assert.Contains("Synthetic customer", await domain.BuildHTMLAsync(token, default));

        int writes = scenario.InvoiceWrites;
        ChangeInvoiceRecipientLinkRequest replace = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = original.Generation, Reason = "Request a new link after archival"
        };
        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            domain.ChangeRecipientLinkAsync(tenant, biller, replace, InvoiceRecipientLinkAction.Replace));
        Assert.AreEqual(409, rejected.ErrorCode);
        Assert.AreEqual(writes, scenario.InvoiceWrites);
        Assert.AreEqual(original, scenario.Stored!.ReadLifecycle()!.RecipientLink);

        ChangeInvoiceRecipientLinkRequest revoke = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = original.Generation, Reason = "Withdraw archived invoice access"
        };
        InvoiceRecipientLinkResult revoked = await domain.ChangeRecipientLinkAsync(tenant, biller, revoke, InvoiceRecipientLinkAction.Revoke);
        Assert.AreEqual(clock.Now, revoked.Link.RevokedAt);
        Assert.AreEqual(archive, scenario.Stored!.ReadLifecycle()!.SoftDeletion);
        await Denied(domain, token);
    }

    [TestMethod]
    public async Task Conditional_conflict_leaves_the_owning_billers_original_link_available()
    {
        IssuanceScenario scenario = new();
        await scenario.RunAsync();
        string token = Credential('a');
        InvoiceRecipientLink original = Managed(token);
        scenario.Stored!.SetPreparationStage(InvoicePreparationStage.Frozen);
        scenario.Stored.ReferenceRecipientLink(original);
        scenario.Options.RecipientLinkSigningSecrets[1] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        scenario.BeforeInvoiceUpdate = () =>
        {
            scenario.BeforeInvoiceUpdate = null;
            scenario.Stored!.ETag = "synthetic-competing-version";
        };
        InvoiceDomain domain = scenario.Domain(new FixedClock(Issued.AddMinutes(1)));
        Guid biller = scenario.Request.BillerID, tenant = scenario.Request.Tenant;
        ChangeInvoiceRecipientLinkRequest request = new()
        {
            Operation = Guid.NewGuid(), ExpectedGeneration = original.Generation, Reason = "Conditional replacement"
        };
        ApplicationException conflict = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            domain.ChangeRecipientLinkAsync(tenant, biller, request, InvoiceRecipientLinkAction.Replace));
        Assert.AreEqual(409, conflict.ErrorCode);
        Assert.AreEqual(original, scenario.Stored!.ReadLifecycle()!.RecipientLink);
        Assert.Contains("Synthetic customer", await domain.BuildHTMLAsync(token, default));
        InvoiceRecipientLinkResult retry = await domain.ChangeRecipientLinkAsync(tenant, biller, request, InvoiceRecipientLinkAction.Replace);
        Assert.AreNotEqual(original.Generation, retry.Link.Generation);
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
