using System.Security.Cryptography;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Domains;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class ManagedRecipientNotificationTests
{
    [TestMethod]
    public async Task Managed_freeze_issues_for_ninety_days_and_replays_only_the_original_eligible_link()
    {
        MutableClock clock = new(DateTimeOffset.UtcNow);
        IssuanceScenario scenario = ManagedScenario(clock);
        await scenario.RunAsync();
        Invoice invoice = scenario.Stored!;
        InvoiceLifecycleSnapshot lifecycle = invoice.ReadLifecycle()!;
        InvoiceRecipientLink frozen = lifecycle.FrozenRecipientLink!;
        Assert.IsNotNull(frozen);
        Assert.AreEqual(7, lifecycle.Version);
        Assert.AreEqual(frozen, lifecycle.RecipientLink);
        Assert.AreEqual(clock.Now.AddDays(90), frozen.ExpiresAt);
        Assert.IsNull(invoice.Token);
        Assert.IsNotNull(invoice.Delivered);
        string originalToken = LinkToken(scenario);
        string originalMessage = JsonMarshaller.Marshall(scenario.Messages.Single().Value);
        int writes = scenario.InvoiceWrites;

        clock.Now = clock.Now.AddHours(1);
        await scenario.RunAsync();
        Assert.HasCount(2, scenario.Messages);
        Assert.IsTrue(originalMessage == JsonMarshaller.Marshall(scenario.Messages[1].Value),
            "An eligible replay must preserve the frozen notification payload.");
        Assert.AreEqual(writes, scenario.InvoiceWrites);

        clock.Now = frozen.ExpiresAt;
        await scenario.RunAsync();
        Assert.HasCount(2, scenario.Messages);
        Assert.AreEqual(writes, scenario.InvoiceWrites);
        InvoiceDomain owner = scenario.Domain();
        InvoiceRecipientLinkResult replacement = await owner.ChangeRecipientLinkAsync(scenario.Request.Tenant, scenario.Request.BillerID,
            new() { Operation = Guid.NewGuid(), ExpectedGeneration = frozen.Generation, Reason = "Synthetic replacement" },
            InvoiceRecipientLinkAction.Replace);
        Assert.IsNotNull(replacement.Url);
        InvoiceLifecycleSnapshot replacedState = scenario.Stored!.ReadLifecycle()!;
        Assert.AreEqual(7, replacedState.Version);
        Assert.AreEqual(frozen, replacedState.FrozenRecipientLink);
        await scenario.RunAsync();
        Assert.HasCount(2, scenario.Messages);
        Assert.Contains("Synthetic customer", await owner.BuildHTMLAsync(new Uri(replacement.Url).Query["?token=".Length..], default));
        ApplicationException error = await Assert.ThrowsExactlyAsync<ApplicationException>(() => owner.BuildHTMLAsync(originalToken, default));
        Assert.AreEqual(403, error.ErrorCode);
    }

    [TestMethod]
    public async Task Acknowledgement_uses_the_original_link_even_when_the_owning_biller_revokes_it_during_enqueue()
    {
        MutableClock clock = new(DateTimeOffset.UtcNow);
        IssuanceScenario scenario = ManagedScenario(clock);
        Guid operation = Guid.NewGuid();
        scenario.AfterEnqueue = async () =>
        {
            InvoiceRecipientLink frozen = scenario.Stored!.ReadLifecycle()!.FrozenRecipientLink!;
            await scenario.Domain().ChangeRecipientLinkAsync(scenario.Request.Tenant, scenario.Request.BillerID,
                new() { Operation = operation, ExpectedGeneration = frozen.Generation, Reason = "Synthetic revocation" },
                InvoiceRecipientLinkAction.Revoke);
        };
        await scenario.RunAsync();

        Invoice invoice = scenario.Stored!;
        InvoiceLifecycleSnapshot state = invoice.ReadLifecycle()!;
        Assert.AreEqual(operation, state.RecipientLinkChange!.Operation);
        Assert.IsNotNull(state.RecipientLink!.RevokedAt);
        Assert.IsNull(state.FrozenRecipientLink!.RevokedAt);
        Assert.IsNotNull(state.QueuedAt);
        Assert.IsNotNull(invoice.Delivered);
        await scenario.RunAsync();
        Assert.HasCount(1, scenario.Messages);
    }

    [TestMethod]
    public async Task Enabling_managed_issuance_preserves_the_saved_legacy_notification()
    {
        IssuanceScenario scenario = new();
        scenario.Request.NotifyBillee = true;
        await scenario.RunAsync();
        string token = LinkToken(scenario);

        scenario.Options.ManagedRecipientLinksEnabled = true;
        await scenario.RunAsync();
        Assert.HasCount(2, scenario.Messages);
        Assert.IsTrue(token == LinkToken(scenario), "The replay must preserve the saved link.");
        Assert.IsNull(scenario.Stored!.ReadLifecycle()!.RecipientLink);
    }

    private static IssuanceScenario ManagedScenario(MutableClock clock)
    {
        IssuanceScenario scenario = new() { Clock = clock };
        scenario.Request.NotifyBillee = true;
        scenario.Options.ManagedRecipientLinksEnabled = true;
        scenario.Options.ManagedRecipientLinkBillerAllowlist = [scenario.Request.BillerID];
        scenario.Options.RecipientLinkSigningSecrets[1] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return scenario;
    }

    private static string LinkToken(IssuanceScenario scenario)
        => new Uri(scenario.Messages.Last().Value.Parameters["INVOICE_URL"].ToString()!).Query["?token=".Length..];

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
