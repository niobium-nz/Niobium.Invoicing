using System.Security.Claims;
using System.Text;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Operations;
using Niobium.Invoicing.Server;
using Niobium.Platform;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    [TestMethod]
    public async Task Operator_authority_uses_actual_shared_storage_policy_and_fresh_exchange_receipt()
    {
        // This entire test runs against the class's uniquely prefixed disposable
        // loopback Azurite tables. The admin seed is a synthetic test fixture,
        // never an application bootstrap, deployment or operator procedure.
        IAzureTableClientFactory tableFactory = host!.Services.GetRequiredService<IAzureTableClientFactory>();
        using InvoiceIdentityExchangeTests.Fixture exchange = new(tableFactory, includeIncidentDescriptor: true);
        Guid group = exchange.Group, admin = exchange.SecondSubject, selected = exchange.Biller;
        TableClient roles = tableService!.GetTableClient(prefix + "Role");
        TableClient receipts = tableService.GetTableClient(prefix + "RoleProvisioningOperation");
        IRepository<BillerHome> homes = host.Services.GetRequiredService<IRepository<BillerHome>>();
        await homes.CreateAsync(BillerHome.For(new(group, admin)));
        await homes.CreateAsync(BillerHome.For(new(group, selected)));
        await roles.AddEntityAsync(new TableEntity(group.ToString("D"), admin.ToString("D"))
        {
            ["Roles"] = InvoiceOperationsRoles.Admin,
        });
        await roles.AddEntityAsync(new TableEntity(group.ToString("D"), selected.ToString("D"))
        {
            ["Roles"] = "LEGACY",
        });
        Mock<IBillingProfiles> profiles = new(MockBehavior.Strict);
        foreach (Guid subject in new[] { admin, selected })
            profiles.Setup(r => r.GetAsync(new(group,subject),It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BillingProfileResult(RegistrationStatus.Active,new BillerRegistration
                {
                    BusinessName="Synthetic",Currency="NZD",Culture="en-NZ",TimeZone="Pacific/Auckland"
                }));
        string resource = exchange.Bindings.ExchangeResource!;
        IdentityServiceOptions options = new()
        {
            AccessTokenSecret = new string('f',64),
            AccessTokenAudience = "synthetic-access",
            AccessTokenIssuer = "https://synthetic-issuer.invalid",
            TokenExchangeResource = resource,
            DefaultRole="User",
        };
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        ServiceCollection registrations = new();
        registrations.AddOptions().AddLogging().AddSingleton(wrapped)
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(exchange.Bindings))
            .AddTransient<PrincipalParser>().AddSingleton(tableFactory)
            .AddTransient(typeof(IRepository<>),typeof(CloudTableRepository<>))
            .AddTransient(typeof(Lazy<>),typeof(LazyWrapper<>))
            .AddSingleton<IBillingProfiles>(profiles.Object);
        registrations.AddInvoiceOperations(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { [InvoiceOperatorAdministrationMode.ConfigurationKey] = "true" }).Build());
        using ServiceProvider provider = registrations.BuildServiceProvider();
        IEntitlementProvisioningService service = provider.GetRequiredService<IEntitlementProvisioningService>();
        IHttpContextAccessor accessor = provider.GetRequiredService<IHttpContextAccessor>();
        var target = new EntitlementProvisioningTarget(group,selected,InvoiceOperationsRoles.Read);
        var actorContext = new DefaultHttpContext();
        accessor.HttpContext = actorContext;
        string signed = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer=options.AccessTokenIssuer,Audience=options.AccessTokenAudience,Expires=DateTime.UtcNow.AddMinutes(5),
            Subject=new ClaimsIdentity([
                new(ClaimTypes.Sid,admin.ToString("D")),new(ClaimTypes.GroupSid,group.ToString("D")),
                new(ClaimTypes.Role,InvoiceOperationsRoles.Admin),
                new(Niobium.Identity.Constants.ApplicationExchangeResourceClaim,resource)]),
            SigningCredentials=new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.AccessTokenSecret)),SecurityAlgorithms.HmacSha256)
        });
        try
        {
            // A supplied principal without the authenticated bearer is insufficient.
            actorContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role,InvoiceOperationsRoles.Admin)],"synthetic"));
            Assert.AreEqual(EntitlementProvisioningOutcome.Denied,(await service.ReadAsync(target)).Outcome);
            actorContext.Request.Headers.Authorization = "Bearer " + signed;
            DefaultHttpContext beforeToken = await exchange.Invoke(exchange.Form());
            Assert.AreEqual(200,beforeToken.Response.StatusCode);
            Assert.IsFalse(exchange.IssuedRoles!.Contains(InvoiceOperationsRoles.Read));
            EntitlementProvisioningResult observed = await service.ReadAsync(target);
            Assert.AreEqual(EntitlementProvisioningOutcome.Read,observed.Outcome);
            Assert.AreEqual(false,observed.Assigned);
            Assert.IsFalse(String.IsNullOrWhiteSpace(observed.Version));
            var grant = new EntitlementProvisioningChange(Guid.NewGuid(),target,EntitlementProvisioningAction.Grant,observed.Version);
            EntitlementProvisioningResult applied = await service.ApplyAsync(grant);
            Assert.AreEqual(EntitlementProvisioningOutcome.Applied,applied.Outcome);
            Assert.AreEqual(grant.OperationId,applied.OperationId);
            Assert.AreEqual(applied,await service.ApplyAsync(grant));
            Assert.AreEqual(applied,await service.ReconcileAsync(target,grant.OperationId));
            Assert.AreEqual(true,(await service.ReadAsync(target)).Assigned);
            Assert.AreEqual(200,(await exchange.Invoke(exchange.Form())).Response.StatusCode);
            Assert.IsTrue(exchange.IssuedRoles!.Contains(InvoiceOperationsRoles.Read));
            Assert.IsTrue(exchange.IssuedRoles.Contains("LEGACY"));
            Assert.AreEqual("READ",exchange.IssuedClaims!.Single(c=>c.Key==InvoiceOperationsEntitlementDescriptor.ClaimType(group)).Value);
            var revoke = new EntitlementProvisioningChange(Guid.NewGuid(),target,EntitlementProvisioningAction.Revoke,applied.Version);
            EntitlementProvisioningResult revoked = await service.ApplyAsync(revoke);
            Assert.AreEqual(EntitlementProvisioningOutcome.Applied,revoked.Outcome);
            Assert.AreEqual(false,(await service.ReadAsync(target)).Assigned);
            Assert.AreEqual(200,(await exchange.Invoke(exchange.Form())).Response.StatusCode);
            Assert.IsFalse(exchange.IssuedRoles!.Contains(InvoiceOperationsRoles.Read));
            Assert.IsTrue(exchange.IssuedRoles.Contains("LEGACY"));
            Assert.IsFalse(exchange.IssuedClaims!.Any(c=>c.Key==InvoiceOperationsEntitlementDescriptor.ClaimType(group)));
            // Removal of the synthetic admin row makes the same still-valid signed
            // token insufficient. It cannot cause another membership operation.
            await roles.DeleteEntityAsync(group.ToString("D"),admin.ToString("D"));
            EntitlementProvisioningResult denied = await service.ApplyAsync(
                new(Guid.NewGuid(),target,EntitlementProvisioningAction.Grant,revoked.Version));
            Assert.AreEqual(EntitlementProvisioningOutcome.Denied,denied.Outcome);
            TableEntity current = (await roles.GetEntityAsync<TableEntity>(group.ToString("D"),selected.ToString("D"))).Value;
            Assert.AreEqual("LEGACY",current.GetString("Roles"));
            TableEntity[] durable = await receipts.QueryAsync<TableEntity>(r=>r.PartitionKey==group.ToString("D")).ToArrayAsync();
            Assert.HasCount(2,durable);
            Assert.IsEmpty(messages);
            profiles.Verify(p=>p.CreateAsync(It.IsAny<BillerAccount>(),It.IsAny<BillerRegistration>(),It.IsAny<CancellationToken>()),Times.Never);
        }
        finally { accessor.HttpContext=null; }
    }
}
