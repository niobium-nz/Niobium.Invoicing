using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceMcpOAuthCompositionTests
{
    [TestMethod]
    public void The_OAuth_authority_requires_explicit_host_configuration()
    {
        ServiceCollection services = [];
        using ConfigurationManager configuration = new();
        services.AddInvoiceMcpOAuth(configuration);
        Assert.IsEmpty(services);

        configuration["InvoiceMcpOAuthOptions:Enabled"] = "true";
        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddInvoiceMcpOAuth(configuration));
    }

    [TestMethod]
    public void Host_composition_uses_registered_clients_and_the_approved_Identity_origin()
    {
        string application = Guid.NewGuid().ToString("D");
        using RSA assertionKey = RSA.Create(2048);
        using ConfigurationManager configuration = new();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InvoiceMcpOAuthOptions:Enabled"] = "true",
            ["InvoiceMcpOAuthOptions:Issuer"] = "https://invoicing.example.invalid",
            ["InvoiceMcpOAuthOptions:Resource"] = "https://invoicing.example.invalid/mcp",
            ["InvoiceMcpOAuthOptions:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["InvoiceMcpOAuthOptions:MaximumStartsPerMinute"] = "10",
            ["InvoiceMcpOAuthOptions:Clients:0:ClientId"] = "synthetic-client",
            ["InvoiceMcpOAuthOptions:Clients:0:Type"] = "Public",
            ["InvoiceMcpOAuthOptions:Clients:0:AllowedScopes"] = "invoicing.mcp.read",
            ["InvoiceMcpOAuthOptions:Clients:0:RedirectUris:0"] = "https://client.example.invalid/callback",
            ["ProfileOptions:ProfileServiceHost"] = "https://localhost",
            ["IdentityServiceOptions:IDTokenAudience"] = application,
            ["IdentityServiceOptions:IDTokenIssuer"] = "https://identity.example.invalid",
            ["IdentityServiceOptions:IDTokenPublicKey"] = assertionKey.ExportSubjectPublicKeyInfoPem(),
            ["InvoiceIdentityBindingOptions:Bindings:0:IdentityApplicationId"] = application,
            ["InvoiceIdentityBindingOptions:Bindings:0:IdentitySubjectId"] = Guid.NewGuid().ToString("D"),
            ["InvoiceIdentityBindingOptions:Bindings:0:BillerId"] = Guid.NewGuid().ToString("D"),
            ["InvoiceIdentityBindingOptions:Bindings:0:ManagementGroupId"] = Guid.NewGuid().ToString("D"),
            ["InvoiceIdentityBindingOptions:Bindings:0:MayReadMcp"] = "true",
        });
        ServiceCollection services = [];
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Mock.Of<IRepository<OAuthTransaction>>(MockBehavior.Strict));
        services.AddSingleton(Mock.Of<IAzureTableClientFactory>(MockBehavior.Strict));
        services.AddOptions<IdentityServiceOptions>().Bind(configuration.GetSection(nameof(IdentityServiceOptions)));
        services.AddOptions<InvoiceIdentityBindingOptions>().Bind(configuration.GetSection(nameof(InvoiceIdentityBindingOptions)));
        services.AddSingleton<PrincipalParser>();
        services.AddSingleton<InvoiceIdentityResolver>();
        services.AddInvoiceMcpOAuth(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();

        InvoiceMcpOAuthTokenService tokens = provider.GetRequiredService<InvoiceMcpOAuthTokenService>();
        OAuthAuthorizationCodeFlow codes = provider.GetRequiredService<OAuthAuthorizationCodeFlow>();
        Assert.AreEqual("https://invoicing.example.invalid", tokens.Issuer);
        Assert.AreEqual("https://invoicing.example.invalid/mcp", codes.Resource);
        CollectionAssert.AreEqual(new[] { "none" }, codes.TokenEndpointAuthenticationMethods.ToArray());
        Assert.IsInstanceOfType<InvoiceMcpIdentityLogin>(provider.GetRequiredService<IInvoiceMcpLogin>());
        Assert.IsNotNull(provider.GetRequiredService<InvoiceMcpOAuthMetadata>());
        Assert.IsNotNull(provider.GetRequiredService<OAuthTransactionRetention>());

        configuration["InvoiceIdentityBindingOptions:Bindings:0:MayReadMcp"] = "false";
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
        configuration["InvoiceIdentityBindingOptions:Bindings:0:MayReadMcp"] = "true";
        configuration["InvoiceMcpOAuthOptions:MaximumStartsPerMinute"] = "129";
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
    }
}
