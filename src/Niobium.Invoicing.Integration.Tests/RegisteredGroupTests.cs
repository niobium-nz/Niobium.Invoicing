using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Azure.Data.Tables;
using Niobium.Database.StorageTable;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;
using Niobium.Profile;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Two_registered_apps_share_one_host_and_keep_registration_preview_and_issuance_in_the_selected_partition()
    {
        using InvoiceIdentityExchangeTests.Fixture fixture = new(host!.Services.GetRequiredService<IAzureTableClientFactory>());
        fixture.Bindings.Applications = [fixture.App, fixture.OtherApp];
        HashSet<Guid> permitted = [fixture.App, fixture.OtherApp];
        Mock<IAuthoritativeProfileService<Biller>> authority = new(MockBehavior.Strict);
        authority.Setup(r => r.ReadAuthoritativeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid app, Guid user, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (!permitted.Contains(app)) return new ProfileReadResult<Biller>(ProfileOutcome.AccessDenied);
                return profiles.TryGetValue((app, user), out Biller? saved)
                    ? new ProfileReadResult<Biller>(ProfileOutcome.Found, saved)
                    : new ProfileReadResult<Biller>(ProfileOutcome.Missing);
            });
        authority.Setup(r => r.CreateIfAbsentAsync(It.IsAny<Guid>(), It.IsAny<Guid>(),
                It.IsAny<BillerRegistration>(), ProfileRegistrationFieldNames.DeclaredMemberNames, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid app, Guid user, BillerRegistration details, ProfileRegistrationFieldNames names, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Assert.AreEqual(ProfileRegistrationFieldNames.DeclaredMemberNames, names);
                if (!permitted.Contains(app)) return ProfileOutcome.AccessDenied;
                Biller profile = JsonSerializer.Deserialize<Biller>(JsonSerializer.SerializeToUtf8Bytes(details))!;
                profile.PartitionKey = app;
                profile.RowKey = user;
                return profiles.TryAdd((app,user), profile) ? ProfileOutcome.Created : ProfileOutcome.Conflict;
            });
        BillingProfiles client = new(authority.Object);
        BillerRegistrationDomain registrations = new(client, host!.Services.GetRequiredService<IRepository<BillerHome>>(),
            fixture.Bindings.Applications);
        fixture.Registration.Setup(r => r.CheckAsync(It.IsAny<BillerAccount>(), It.IsAny<CancellationToken>()))
            .Returns((BillerAccount account, CancellationToken ct) => registrations.CheckAsync(account, ct));
        BillerAccount first = new(fixture.App, fixture.Subject);
        BillerAccount second = new(fixture.OtherApp, fixture.SecondSubject);
        foreach (var (account, variant, tax) in new[] { (first, "valid", 1500), (second, "second", 1000) })
        {
            fixture.RoleReads.Clear();
            fixture.Builder.Invocations.Clear();
            string assertion = fixture.Assertion(variant);
            var form = fixture.Form();
            form["subject_token"] = assertion;
            void Select(DefaultHttpContext context)
                => context.Request.Headers[InvoiceIdentityResolver.ApplicationHeader] = account.ApplicationId.ToString("D");
            fixture.AssertDenied(await fixture.Invoke(form, configure: Select), "registration_required");
            var verified = await fixture.Resolver.AuthenticateAsync(assertion, account.ApplicationId, default);
            Assert.AreEqual(account, verified);
            BillerRegistration details = new()
            {
                BusinessName = "Synthetic " + variant, Culture = "en-NZ", Currency = "NZD",
                TimeZone = "Pacific/Auckland", TaxRatePercentile = tax,
            };
            Assert.AreEqual(RegistrationStatus.Created, await registrations.RegisterAsync(verified!, details, default));
            // Read a real, old-format Role row through the shared repository; no local role projection.
            string assignedRole = variant == "valid" ? "SYNTHETIC-FIRST" : "SYNTHETIC-SECOND";
            await tableService!.GetTableClient(prefix + "Role").AddEntityAsync(new TableEntity(
                account.ApplicationId.ToString("D"), account.UserId.ToString("D")) { ["Roles"] = assignedRole });
            Assert.AreEqual(200, (await fixture.Invoke(form, configure: Select)).Response.StatusCode);
            CollectionAssert.AreEqual(new[] { "User", assignedRole }, fixture.IssuedRoles!);
            Assert.AreEqual(account.ApplicationId, fixture.IssuedTenant);
            Assert.AreEqual(account.UserId.ToKey(), fixture.IssuedSubject);

            IssueInvoiceRequest request = await NewRequest(account);
            var preview = await host.Services.GetRequiredService<InvoiceDraftPreviewFlow>()
                .RunAsync(account.UserId, account.ApplicationId, request.BilleeID, [new(10000, 1)], null, default);
            Assert.AreEqual(10000L + tax, preview.GrandTotalCents);
            await host.Services.GetRequiredService<IssueFlow>().RunAsync(request, null, default);
            Invoice? invoice = await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
                Invoice.BuildPartitionKey(account.UserId), Invoice.BuildRowKey(request.InvoiceID));
            Assert.IsNotNull(invoice);
            Assert.AreEqual(account.ApplicationId, invoice.Tenant);
            Assert.AreEqual(account.UserId, invoice.Biller);
            Assert.AreEqual(details.BusinessName, invoice.BillerName);
            Assert.AreEqual(preview.GrandTotalCents, invoice.GrandTotalCents);
        }

        // A different profile with the same row GUID in another partition cannot confer a second biller.
        BillerAccount sameKey = first with { ApplicationId = second.ApplicationId };
        profiles[(sameKey.ApplicationId, sameKey.UserId)] = new Biller
        {
            PartitionKey = sameKey.ApplicationId, RowKey = sameKey.UserId, BusinessName = "Independent profile",
            Culture = "en-NZ", Currency = "NZD", TimeZone = "Pacific/Auckland",
        };
        Assert.AreEqual("Independent profile", (await client.GetAsync(sameKey, default)).Details!.BusinessName);
        Assert.AreEqual("Synthetic valid", (await client.GetAsync(first, default)).Details!.BusinessName);
        Assert.AreEqual(RegistrationStatus.Conflict, await registrations.CheckAsync(sameKey, default));
        Assert.AreEqual(RegistrationStatus.Unavailable,
            await registrations.CheckAsync(first with { ApplicationId = Guid.NewGuid() }, default));
        permitted.Remove(first.ApplicationId);
        Assert.AreEqual(RegistrationStatus.Unavailable, await registrations.CheckAsync(first, default));
        Assert.AreEqual(RegistrationStatus.Active, await registrations.CheckAsync(second, default));

        // The shared framework's signed authoritative transport has its own
        // wire/authority/freshness tests. Here the fake shared authority exercises
        // the real product adapter, Table repository, token exchange, preview and issuance.

    }

    [TestMethod]
    public async Task A_website_can_issue_via_the_trusted_queue_with_only_a_manually_provisioned_billing_profile()
    {
        IssueInvoiceRequest website = await NewRequest();
        Guid id = website.BillerID;
        string prefix = id.ToString("D")[..8];
        var homes = host!.Services.GetRequiredService<IRepository<BillerHome>>();
        Assert.IsNull(await homes.RetrieveAsync(prefix, id.ToString("D")));
        profiles[(website.Tenant, id)].BusinessName = "Synthetic website";
        var billee = await host.Services.GetRequiredService<IRepository<Billee>>().RetrieveAsync(
            Billee.BuildPartitionKey(id), Billee.BuildRowKey(website.BilleeID));
        Assert.IsNotNull(billee);
        IssueInvoiceCommand command = new()
        {
            BillerID = id, Tenant = website.Tenant, Billee = billee, BilleeID = website.BilleeID,
            InvoiceID = website.InvoiceID, InvoiceItems = website.InvoiceItems,
        };
        using ServiceProvider services = new ServiceCollection().AddInvoiceQueueTelemetry(new ConfigurationBuilder().Build()).BuildServiceProvider();
        IssueInvoiceCommandConsumer consumer = new(host.Services.GetRequiredService<IssueFlow>(),
            NullLogger<IssueInvoiceCommandConsumer>.Instance, services.GetRequiredService<InvoiceQueueTelemetry>());
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(JsonMarshaller.Marshall(command)),
            contentType: "application/json", messageId: "synthetic-website");
        await consumer.Run(message, default);
        Invoice? saved = await host.Services.GetRequiredService<IRepository<Invoice>>().RetrieveAsync(
            Invoice.BuildPartitionKey(id), Invoice.BuildRowKey(website.InvoiceID));
        Assert.IsNotNull(saved);
        Assert.AreEqual("Synthetic website", saved.BillerName);
        Assert.AreEqual(id, saved.Biller);
        Assert.AreEqual(website.Tenant, saved.Tenant);
        Assert.IsNull(await homes.RetrieveAsync(prefix, id.ToString("D")));
        Assert.HasCount(0, messages);
    }
}
