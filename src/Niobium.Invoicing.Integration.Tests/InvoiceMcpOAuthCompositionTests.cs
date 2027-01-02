using System.Net;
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
    public async Task Host_composition_uses_registered_clients_and_the_approved_Identity_origin()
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
            ["IdentityServiceOptions:IDTokenIssuer"] = "https://identity.example.invalid",
            ["IdentityServiceOptions:IDTokenPublicKey"] = assertionKey.ExportSubjectPublicKeyInfoPem(),
            ["InvoiceIdentityOptions:Applications:0"] = application,
        });
        ServiceCollection services = [];
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Mock.Of<IRepository<OAuthTransaction>>(MockBehavior.Strict));
        services.AddSingleton(Mock.Of<IAzureTableClientFactory>(MockBehavior.Strict));
        services.AddOptions<IdentityServiceOptions>().Bind(configuration.GetSection(nameof(IdentityServiceOptions)));
        services.AddOptions<InvoiceIdentityOptions>().Bind(configuration.GetSection(nameof(InvoiceIdentityOptions)));
        services.AddSingleton<PrincipalParser>();
        services.AddSingleton<InvoiceIdentityResolver>();
        services.AddInvoiceMcpOAuth(configuration);
        var probe = new UnavailableCredentialProbe();
        // Intercept below the actual credential resilience policy. No request
        // is passed to the primary handler or a remote service.
        services.AddHttpClient(nameof(IInvoiceMcpLogin)).AddHttpMessageHandler(() => probe);
        using ServiceProvider provider = services.BuildServiceProvider();

        InvoiceMcpOAuthTokenService tokens = provider.GetRequiredService<InvoiceMcpOAuthTokenService>();
        OAuthAuthorizationCodeFlow codes = provider.GetRequiredService<OAuthAuthorizationCodeFlow>();
        Assert.AreEqual("https://invoicing.example.invalid", tokens.Issuer);
        Assert.AreEqual("https://invoicing.example.invalid/mcp", codes.Resource);
        CollectionAssert.AreEqual(new[] { "none" }, codes.TokenEndpointAuthenticationMethods.ToArray());
        IInvoiceMcpLogin login = provider.GetRequiredService<IInvoiceMcpLogin>();
        Assert.IsInstanceOfType<InvoiceMcpIdentityLogin>(login);
        EmailRequest result = await login.RequestEmailAsync(Guid.Parse(application),"synthetic@example.invalid",default);
        Assert.IsFalse(result.DeliveryAccepted);
        Assert.AreEqual(1,probe.Calls);
        Assert.IsNotNull(provider.GetRequiredService<InvoiceMcpOAuthMetadata>());
        Assert.IsNotNull(provider.GetRequiredService<OAuthTransactionRetention>());

        configuration["InvoiceIdentityOptions:Applications:0"] = Guid.Empty.ToString();
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
        configuration["InvoiceIdentityOptions:Applications:0"] = application;
        configuration["InvoiceMcpOAuthOptions:MaximumStartsPerMinute"] = "129";
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
    }

    private sealed class UnavailableCredentialProbe : DelegatingHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Calls++;
            Assert.AreEqual(HttpMethod.Post,request.Method);
            Assert.IsTrue(request.RequestUri!.IsLoopback);
            Assert.IsNull(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [TestMethod]
    public void Signed_client_registration_is_opt_in_TEST_only_and_shares_existing_cleanup_budget()
    {
        using RSA assertionKey = RSA.Create(2048);
        using ConfigurationManager configuration = new();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "test",
            ["WEBSITE_SITE_NAME"] = "niobiuminvoicing-func-test",
            ["InvoiceMcpOAuthOptions:Enabled"] = "true",
            ["InvoiceMcpOAuthOptions:Issuer"] = OAuthChatGptSignedClient.TestIssuer,
            ["InvoiceMcpOAuthOptions:Resource"] = OAuthChatGptSignedClient.TestIssuer + "/mcp",
            ["InvoiceMcpOAuthOptions:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["InvoiceMcpOAuthOptions:MaximumStartsPerMinute"] = "10",
            ["InvoiceMcpOAuthOptions:Clients:0:ClientId"] = OAuthChatGptSignedClient.ClientId,
            ["InvoiceMcpOAuthOptions:Clients:0:Type"] = "ChatGptClientMetadataDocument",
            ["InvoiceMcpOAuthOptions:Clients:0:AllowedScopes"] = "invoicing.mcp.read",
            ["InvoiceMcpOAuthOptions:Clients:0:RedirectUris:0"] = OAuthChatGptSignedClient.RedirectUri,
            ["InvoiceMcpOAuthOptions:Clients:1:ClientId"] = "existing-static-test-client",
            ["InvoiceMcpOAuthOptions:Clients:1:Type"] = "Confidential",
            ["InvoiceMcpOAuthOptions:Clients:1:AllowedScopes"] = "invoicing.mcp.read",
            ["InvoiceMcpOAuthOptions:Clients:1:RedirectUris:0"] = "https://synthetic.example.invalid/callback",
            ["InvoiceMcpOAuthOptions:Clients:1:ClientSecretSha256"] = new string('a', 64),
            ["ProfileOptions:ProfileServiceHost"] = "https://test.api.identity.niobium.co.nz",
            ["IdentityServiceOptions:IDTokenIssuer"] = "https://identity.example.invalid",
            ["IdentityServiceOptions:IDTokenPublicKey"] = assertionKey.ExportSubjectPublicKeyInfoPem(),
            ["InvoiceIdentityOptions:Applications:0"] = Guid.NewGuid().ToString("D"),
        });
        ServiceCollection services = [];
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Mock.Of<IRepository<OAuthTransaction>>(MockBehavior.Strict));
        services.AddSingleton(Mock.Of<IAzureTableClientFactory>(MockBehavior.Strict));
        services.AddInvoiceMcpOAuth(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();
        OAuthAuthorizationCodeFlow codes = provider.GetRequiredService<OAuthAuthorizationCodeFlow>();
        Assert.IsTrue(codes.SupportsClientIdMetadataDocument);
        Assert.IsTrue(codes.SupportsRefresh);
        CollectionAssert.AreEquivalent(new[] { "private_key_jwt", "client_secret_post", "client_secret_basic" },
            codes.TokenEndpointAuthenticationMethods.ToArray());

        configuration["InvoiceMcpOAuthOptions:MaximumStartsPerMinute"] = "33";
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
        configuration["InvoiceMcpOAuthOptions:MaximumStartsPerMinute"] = "10";
        configuration["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "prod";
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
        configuration["INVOICING_DEPLOYMENT_ENVIRONMENT"] = "test";
        configuration["WEBSITE_SITE_NAME"] = "niobiuminvoicing-func-prod";
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceMcpOAuth(configuration));
    }
}
