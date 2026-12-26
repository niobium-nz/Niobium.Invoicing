using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;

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
        lookup.ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.Unavailable, RepositoryWriteOutcome.NotApplicable));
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
        create.ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.Unavailable, RepositoryWriteOutcome.PossiblyCommitted));
        Assert.AreEqual(RegistrationStatus.Unavailable, await domain.RegisterAsync(account, Example, default));
        create.ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.AlreadyExists, RepositoryWriteOutcome.NotCommitted));
        Assert.AreEqual(RegistrationStatus.Unavailable, await domain.RegisterAsync(account, Example, default));
        profiles.Verify(p => p.CreateAsync(It.IsAny<BillerAccount>(), It.IsAny<BillerRegistration>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    internal sealed class Workload(Guid resource) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            CollectionAssert.AreEqual(new[] { $"api://{resource:D}/.default" }, requestContext.Scopes);
            return ValueTask.FromResult(new AccessToken("synthetic-workload", DateTimeOffset.UtcNow.AddMinutes(10)));
        }
    }

    internal sealed class ProfileHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    [TestMethod]
    [DataRow(404, false, RegistrationStatus.Unavailable)]
    [DataRow(404, true, RegistrationStatus.Missing)]
    [DataRow(403, true, RegistrationStatus.Unavailable)]
    [DataRow(503, true, RegistrationStatus.Unavailable)]
    [DataRow(302, false, RegistrationStatus.Unavailable)]
    [DataRow(200, false, RegistrationStatus.Conflict)]
    [DataRow(0, false, RegistrationStatus.Unavailable)]
    public async Task Enrollment_requires_a_confirmed_authorized_miss(int status, bool marked, RegistrationStatus expected)
    {
        using HttpClient http = new(new ProfileHandler(_ =>
        {
            if (status == 0) throw new TaskCanceledException();
            HttpResponseMessage response = new((HttpStatusCode)status) { Content = new StringContent("{}") };
            if (marked) response.Headers.Add("Niobium-Profile", "missing");
            return Task.FromResult(response);
        })) { BaseAddress = new Uri("https://identity.example.invalid/") };
        Guid resource = Guid.NewGuid();
        BillingProfiles profiles = new(http, new Workload(resource), resource);
        var result = await profiles.GetAsync(new BillerAccount(Guid.NewGuid(), Guid.NewGuid()), default);
        Assert.AreEqual(expected, result.Status);
    }

    [TestMethod]
    public async Task Profile_calls_use_the_workload_and_both_verified_keys_and_check_each_HTTP_outcome()
    {
        Guid resource = Guid.NewGuid(), user = Guid.NewGuid();
        BillerAccount account = new(Guid.NewGuid(), user);
        int putStatus = 201;
        BillerAccount expected = account;
        using HttpClient http = new(new ProfileHandler(async request =>
        {
            Assert.AreEqual("Bearer synthetic-workload", request.Headers.Authorization!.ToString());
            Assert.AreEqual($"https://identity.example.invalid/profile/{expected.ApplicationId:D}/{user:D}", request.RequestUri!.ToString());
            Assert.IsTrue(request.Headers.CacheControl!.NoStore);
            if (request.Method == HttpMethod.Put)
            {
                Assert.AreEqual("*", request.Headers.IfNoneMatch.Single().Tag);
                string json = await request.Content!.ReadAsStringAsync();
                Assert.AreEqual(Example, JsonSerializer.Deserialize<BillerRegistration>(json));
                Assert.IsFalse(json.Contains("PartitionKey") || json.Contains("RowKey"));
                return new HttpResponseMessage((HttpStatusCode)putStatus);
            }
            var content = JsonSerializer.SerializeToNode(Example)!.AsObject();
            content["PartitionKey"] = account.ApplicationId;
            content["RowKey"] = account.UserId;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(content) };
        })) { BaseAddress = new Uri("https://identity.example.invalid/") };
        BillingProfiles profiles = new(http, new Workload(resource), resource);
        Assert.AreEqual(RegistrationStatus.Created, await profiles.CreateAsync(account, Example, default));
        putStatus = 412;
        Assert.AreEqual(RegistrationStatus.Conflict, await profiles.CreateAsync(account, Example, default));
        putStatus = 403;
        Assert.AreEqual(RegistrationStatus.Unavailable, await profiles.CreateAsync(account, Example, default));
        putStatus = 200;
        Assert.AreEqual(RegistrationStatus.Unavailable, await profiles.CreateAsync(account, Example, default));
        Assert.AreEqual(new BillingProfileResult(RegistrationStatus.Active, Example), await profiles.GetAsync(account, default));
        expected = account with { ApplicationId = Guid.NewGuid() };
        Assert.AreEqual(RegistrationStatus.Conflict, (await profiles.GetAsync(expected, default)).Status);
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
