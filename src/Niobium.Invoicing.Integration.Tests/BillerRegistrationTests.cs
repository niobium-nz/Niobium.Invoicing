using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Profile;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class OAuthTransactionStorageTests
{
    private static BillerRegistration Example => new()
    {
        BusinessName = "Example", Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland",
        TaxKind = 2, TaxRatePercentile = 1500, Country = "NZ", Email = "office@example.invalid",
        ContactName = "Test owner", AddressLine1 = "Example address", PaymentInstructions = "Test instructions",
    };

    [TestMethod]
    public async Task Concurrent_first_writes_converge_on_one_profile_and_cannot_change_the_management_group()
    {
        var service = LocalStore();
        string table = "BillerHome" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            BillerAccount owner = new(Guid.NewGuid(), Guid.NewGuid());
            Guid otherApplication = Guid.NewGuid();
            Mock<IBillingProfiles> profiles = new(MockBehavior.Strict);
            BillerRegistration? winner = null;
            profiles.Setup(p => p.GetAsync(It.IsAny<BillerAccount>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((BillerAccount a, CancellationToken _) =>
                    a == owner && winner != null ? new BillingProfileResult(RegistrationStatus.Active, winner)
                        : new BillingProfileResult(RegistrationStatus.Missing));
            profiles.Setup(p => p.CreateAsync(owner, It.IsAny<BillerRegistration>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((BillerAccount _, BillerRegistration value, CancellationToken _) =>
                    Interlocked.CompareExchange(ref winner, value, null) == null ? RegistrationStatus.Created : RegistrationStatus.Conflict);
            BillerRegistrationDomain Domain() => new(profiles.Object, new CloudTableRepository<BillerHome>(new Factory(service),
                NullLogger<CloudTableRepository<BillerHome>>.Instance) { TableName = table }, [owner.ApplicationId, otherApplication]);

            Assert.AreEqual(RegistrationStatus.Missing, await Domain().CheckAsync(owner, default));
            var invalid = Example with { BusinessName = " ", TaxRatePercentile = -1, TaxKind = 999, Country = "US",
                Email = "invalid", Culture = "zz-XX", TimeZone = "bad/zone", Currency = "USD", ContactName = "bad\rname" };
            Assert.HasCount(9, invalid.Validate());
            Assert.AreEqual(RegistrationStatus.Invalid, await Domain().RegisterAsync(owner, invalid, default));
            var results = await Task.WhenAll(Domain().RegisterAsync(owner, Example, default),
                Domain().RegisterAsync(owner, Example with { BusinessName = "Different" }, default));
            CollectionAssert.AreEquivalent(new[] { RegistrationStatus.Created, RegistrationStatus.Conflict }, results);
            Assert.IsNotNull(winner);
            Assert.AreEqual(RegistrationStatus.Active, await Domain().RegisterAsync(owner, winner, default));
            Assert.AreEqual(RegistrationStatus.Active, await Domain().CheckAsync(owner, default));
            Assert.AreEqual(RegistrationStatus.Conflict, await Domain().RegisterAsync(owner with { ApplicationId = otherApplication }, winner, default));
            Assert.AreEqual(RegistrationStatus.Conflict, await Domain().RegisterAsync(owner, winner with { Phone = "1234" }, default));
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }

    [TestMethod]
    public async Task First_use_in_another_group_cannot_claim_a_preexisting_billing_profile()
    {
        var service = LocalStore();
        string table = "BillerHome" + Guid.NewGuid().ToString("N");
        await service.CreateTableAsync(table);
        try
        {
            BillerAccount original = new(Guid.NewGuid(), Guid.NewGuid());
            BillerAccount other = original with { ApplicationId = Guid.NewGuid() };
            var homes = new CloudTableRepository<BillerHome>(new Factory(service),
                NullLogger<CloudTableRepository<BillerHome>>.Instance) { TableName = table };
            Mock<IBillingProfiles> profiles = new(MockBehavior.Strict);
            BillerRegistrationDomain domain = new(profiles.Object, homes, [other.ApplicationId, original.ApplicationId]);
            var originalRead = profiles.Setup(p => p.GetAsync(original, It.IsAny<CancellationToken>()));
            var otherRead = profiles.Setup(p => p.GetAsync(other, It.IsAny<CancellationToken>()));
            originalRead.ReturnsAsync(new BillingProfileResult(RegistrationStatus.Active, Example));
            otherRead.ReturnsAsync(new BillingProfileResult(RegistrationStatus.Missing));
            string id = original.UserId.ToString("D");
            Assert.AreEqual(RegistrationStatus.Conflict, await domain.CheckAsync(other, default));
            Assert.AreEqual(RegistrationStatus.Conflict, await domain.RegisterAsync(other, Example, default));
            Assert.IsNull(await homes.RetrieveAsync(id[..8], id));

            // A service failure, or two existing rows, must not select a winner either.
            originalRead.ReturnsAsync(new BillingProfileResult(RegistrationStatus.Unavailable));
            Assert.AreEqual(RegistrationStatus.Unavailable, await domain.RegisterAsync(other, Example, default));
            originalRead.ReturnsAsync(new BillingProfileResult(RegistrationStatus.Active, Example));
            otherRead.ReturnsAsync(new BillingProfileResult(RegistrationStatus.Active, Example));
            Assert.AreEqual(RegistrationStatus.Conflict, await domain.CheckAsync(original, default));
            Assert.AreEqual(RegistrationStatus.Conflict, await domain.RegisterAsync(other, Example, default));
            Assert.IsNull(await homes.RetrieveAsync(id[..8], id));

            otherRead.ReturnsAsync(new BillingProfileResult(RegistrationStatus.Missing));
            Assert.AreEqual(RegistrationStatus.Active, await domain.CheckAsync(original, default));
            var home = await homes.RetrieveAsync(id[..8], id);
            Assert.AreEqual(original.ApplicationId, home?.ManagementGroupId);
            Assert.AreEqual(RegistrationStatus.Conflict, await domain.RegisterAsync(other, Example, default));
            profiles.Verify(p => p.CreateAsync(It.IsAny<BillerAccount>(), It.IsAny<BillerRegistration>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            await service.DeleteTableAsync(table);
        }
    }

    [TestMethod]
    public async Task A_failed_group_lookup_or_unconfirmed_reservation_never_writes_a_profile_or_authorizes_a_user()
    {
        BillerAccount account = new(Guid.NewGuid(), Guid.NewGuid());
        Mock<IBillingProfiles> profiles = new(MockBehavior.Strict);
        Mock<IRepository<BillerHome>> homes = new(MockBehavior.Strict);
        BillerRegistrationDomain domain = new(profiles.Object, homes.Object, [account.ApplicationId]);
        string userId = account.UserId.ToString("D");
        string prefix = userId[..8];
        var lookup = homes.Setup(r => r.RetrieveAsync(prefix, userId,
            null, It.IsAny<CancellationToken>()));
        profiles.Setup(p => p.GetAsync(account, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BillingProfileResult(RegistrationStatus.Active, Example));
        lookup.ThrowsAsync(new Azure.RequestFailedException(503, "synthetic"));
        Assert.AreEqual(RegistrationStatus.Unavailable, await domain.CheckAsync(account, default));
        lookup.ThrowsAsync(new TaskCanceledException());
        Assert.AreEqual(RegistrationStatus.Unavailable, await domain.CheckAsync(account, default));
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => domain.CheckAsync(account, canceled.Token));

        profiles.Setup(p => p.GetAsync(account, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BillingProfileResult(RegistrationStatus.Missing));
        lookup.ReturnsAsync((BillerHome?)null);
        var create = homes.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<BillerHome>>(), false, null, It.IsAny<CancellationToken>()));
        create.ThrowsAsync(new HttpRequestException());
        Assert.AreEqual(RegistrationStatus.Unavailable, await domain.RegisterAsync(account, Example, default));
        create.ThrowsAsync(new Azure.RequestFailedException(409, "synthetic"));
        Assert.AreEqual(RegistrationStatus.Unavailable, await domain.RegisterAsync(account, Example, default));
        profiles.Verify(p => p.CreateAsync(It.IsAny<BillerAccount>(), It.IsAny<BillerRegistration>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [DataRow(ProfileOutcome.Missing, RegistrationStatus.Missing)]
    [DataRow(ProfileOutcome.AccessDenied, RegistrationStatus.Unavailable)]
    [DataRow(ProfileOutcome.Unavailable, RegistrationStatus.Unavailable)]
    [DataRow(ProfileOutcome.InvalidResponse, RegistrationStatus.Conflict)]
    [DataRow(ProfileOutcome.Conflict, RegistrationStatus.Conflict)]
    [DataRow(ProfileOutcome.Rejected, RegistrationStatus.Unavailable)]
    [DataRow(ProfileOutcome.Uncertain, RegistrationStatus.Unavailable)]
    [DataRow(ProfileOutcome.Found, RegistrationStatus.Conflict)]
    public async Task Enrollment_requires_confirmed_authoritative_missing(ProfileOutcome outcome, RegistrationStatus expected)
    {
        BillerAccount account = new(Guid.NewGuid(), Guid.NewGuid());
        Mock<IAuthoritativeProfileService<Biller>> service = new(MockBehavior.Strict);
        service.Setup(r => r.ReadAuthoritativeAsync(account.ApplicationId, account.UserId, default))
            .ReturnsAsync(new ProfileReadResult<Biller>(outcome));
        BillingProfiles profiles = new(service.Object);
        Assert.AreEqual(expected, (await profiles.GetAsync(account, default)).Status);
        service.VerifyAll();
    }

    [TestMethod]
    public async Task A_found_profile_must_match_both_keys_and_pass_billing_validation()
    {
        BillerAccount account = new(Guid.NewGuid(), Guid.NewGuid());
        Biller biller = new()
        {
            PartitionKey = account.ApplicationId, RowKey = account.UserId, BusinessName = "Example",
            Culture = "en-NZ", Currency = "NZD", TimeZone = "Pacific/Auckland",
        };
        Mock<IAuthoritativeProfileService<Biller>> service = new(MockBehavior.Strict);
        service.Setup(r => r.ReadAuthoritativeAsync(account.ApplicationId, account.UserId, default))
            .ReturnsAsync(new ProfileReadResult<Biller>(ProfileOutcome.Found, biller));
        BillingProfiles profiles = new(service.Object);
        Assert.AreEqual(RegistrationStatus.Active, (await profiles.GetAsync(account, default)).Status);
        biller.PartitionKey = Guid.NewGuid();
        Assert.AreEqual(RegistrationStatus.Conflict, (await profiles.GetAsync(account, default)).Status);
        biller.PartitionKey = account.ApplicationId;
        biller.RowKey = Guid.NewGuid();
        Assert.AreEqual(RegistrationStatus.Conflict, (await profiles.GetAsync(account, default)).Status);
        biller.RowKey = account.UserId;
        biller.BusinessName = " ";
        Assert.AreEqual(RegistrationStatus.Conflict, (await profiles.GetAsync(account, default)).Status);
    }

    [TestMethod]
    [DataRow(ProfileOutcome.Created, RegistrationStatus.Created)]
    [DataRow(ProfileOutcome.Conflict, RegistrationStatus.Active)]
    [DataRow(ProfileOutcome.Uncertain, RegistrationStatus.Unavailable)]
    [DataRow(ProfileOutcome.AccessDenied, RegistrationStatus.Unavailable)]
    public async Task Registration_reconciles_the_exact_profile_without_repeating_a_conditional_write(
        ProfileOutcome write, RegistrationStatus expected)
    {
        BillerAccount account = new(Guid.NewGuid(), Guid.NewGuid());
        BillerHome home = BillerHome.For(account);
        using CancellationTokenSource source = new();
        CancellationToken ct = source.Token;
        Mock<IRepository<BillerHome>> homes = new(MockBehavior.Strict);
        homes.Setup(r => r.RetrieveAsync(home.UserPrefix, BillerHome.BuildRowKey(account.UserId), null, ct))
            .ReturnsAsync(home);
        Biller saved = JsonSerializer.Deserialize<Biller>(JsonSerializer.SerializeToUtf8Bytes(Example))!;
        saved.PartitionKey = account.ApplicationId;
        saved.RowKey = account.UserId;
        Mock<IAuthoritativeProfileService<Biller>> service = new(MockBehavior.Strict);
        service.SetupSequence(r => r.ReadAuthoritativeAsync(account.ApplicationId, account.UserId, ct))
            .ReturnsAsync(new ProfileReadResult<Biller>(ProfileOutcome.Missing))
            .ReturnsAsync(new ProfileReadResult<Biller>(ProfileOutcome.Found, saved));
        service.Setup(r => r.CreateIfAbsentAsync(account.ApplicationId, account.UserId, Example,
                ProfileRegistrationFieldNames.DeclaredMemberNames, ct))
            .ReturnsAsync(write);
        BillerRegistrationDomain domain = new(new BillingProfiles(service.Object), homes.Object, [account.ApplicationId]);

        Assert.AreEqual(expected, await domain.RegisterAsync(account, Example, ct));
        // Simulate a write that reached the authority but lost its acknowledgement.
        if (expected == RegistrationStatus.Unavailable)
            Assert.AreEqual(RegistrationStatus.Active, await domain.RegisterAsync(account, Example, ct));
        service.Verify(r => r.ReadAuthoritativeAsync(account.ApplicationId, account.UserId, ct), Times.Exactly(2));
        service.Verify(r => r.CreateIfAbsentAsync(account.ApplicationId, account.UserId, Example,
            ProfileRegistrationFieldNames.DeclaredMemberNames, ct), Times.Once);
    }

    [TestMethod]
    public void Registration_composition_reuses_existing_exact_workload_and_shared_profile_capability()
    {
        Guid caller = Guid.NewGuid(), api = Guid.NewGuid();
        ServiceProvider Compose(string? workload, string? resource, string? selected = null)
        {
            HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Configuration["ProfileOptions:ProfileServiceHost"] = "https://localhost";
            builder.Configuration["ProfileOptions:ProfileAppID"] = resource;
            builder.Configuration["ProfileOptions:WorkloadIdentityClientId"] = selected;
            builder.Configuration["AzureWebJobsStorage:clientId"] = workload;
            builder.Configuration["InvoiceIdentityOptions:Applications:0"] = Guid.NewGuid().ToString("D");
            Niobium.Platform.Profile.DependencyModule.AddProfile(builder, useServicePrincipalAuthentication: true);
            builder.Services.AddBillerRegistration(builder.Configuration);
            return builder.Services.BuildServiceProvider();
        }

        // Resolve the actual shared clients without requesting credentials or sending a request.
        using ServiceProvider provider = Compose(caller.ToString("D"), api.ToString("D"));
        ProfileOptions options = provider.GetRequiredService<IOptions<ProfileOptions>>().Value;
        Assert.AreEqual(caller.ToString("D"), options.WorkloadIdentityClientId);
        Assert.AreEqual(TimeSpan.FromSeconds(20), options.AuthoritativeTimeout);
        Assert.AreEqual(api.ToString("D"), options.ProfileAppID);
        Assert.IsInstanceOfType<BillingProfiles>(provider.GetRequiredService<IBillingProfiles>());
        Assert.IsNotNull(provider.GetRequiredService<IProfileService<Biller>>());

        using ServiceProvider conflicting = Compose(caller.ToString("D"), api.ToString("D"), Guid.NewGuid().ToString("D"));
        using ServiceProvider noCaller = Compose(null, api.ToString("D"));
        using ServiceProvider noResource = Compose(caller.ToString("D"), null);
        foreach (ServiceProvider invalid in new[] { conflicting, noCaller, noResource })
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = invalid.GetRequiredService<IOptions<ProfileOptions>>().Value);
    }
}

public sealed partial class InvoiceIdentityExchangeTests
{
    [TestMethod]
    public async Task Registration_API_accepts_a_verified_unregistered_subject_but_never_caller_supplied_keys()
    {
        using Fixture fixture = new();
        var user = new BillerAccount(fixture.App, fixture.SecondSubject);
        BillerRegistration details = new() { BusinessName = "Example", Currency = "AUD", Culture = "en-AU", TimeZone = "Australia/Sydney" };
        string valid = JsonSerializer.Serialize(details);
        RegistrationStatus status = RegistrationStatus.Created;
        fixture.Registration.Setup(r => r.RegisterAsync(user, details, It.IsAny<CancellationToken>())).ReturnsAsync(() => status);
        BillerRegistrationApi api = new(fixture.Resolver, fixture.Registration.Object);
        async Task<int?> Register(string body, string? variant = "subject", string? target = null)
        {
            DefaultHttpContext context = new();
            var request = context.Request;
            request.ContentType = "application/json";
            request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            if (variant != null)
                request.Headers.Authorization = "Bearer " + fixture.Assertion(variant);
            if (target != null)
                request.Headers[InvoiceIdentityResolver.ApplicationHeader] = target;
            IActionResult response = await api.RegisterBiller(request, default);
            Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
            return ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)response).StatusCode;
        }

        foreach (string? variant in new[] { null, "issuer", "application", "signature", "expired" })
            Assert.AreEqual(401, await Register(valid, variant));
        Assert.AreEqual(401, await Register(valid, target: Guid.NewGuid().ToString()));
        foreach (string invalid in new[] { "{}", "{", "null", new string('x', 17000), valid.Insert(1, "\"BillerID\":\"spoof\","),
            valid.Insert(1, "\"PartitionKey\":\"A2\","), valid.Insert(1, "\"Currency\":\"AUD\",") })
            Assert.AreEqual(400, await Register(invalid));
        fixture.Registration.VerifyNoOtherCalls();
        Assert.AreEqual(201, await Register(valid));
        status = RegistrationStatus.Active;
        Assert.AreEqual(200, await Register(valid));
        status = RegistrationStatus.Conflict;
        Assert.AreEqual(409, await Register(valid));
        status = RegistrationStatus.Unavailable;
        Assert.AreEqual(503, await Register(valid));
    }
}
