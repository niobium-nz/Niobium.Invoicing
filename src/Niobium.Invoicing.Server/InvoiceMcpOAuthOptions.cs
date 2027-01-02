using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Channel.Identity;
using Niobium.Platform.Identity;
using IdentityServiceOptions = Niobium.Platform.Identity.IdentityServiceOptions;

namespace Niobium.Invoicing.Server;

/// <summary>Configuration for an explicitly enabled Invoicing OAuth authority.</summary>
public sealed class InvoiceMcpOAuthOptions
{
    public bool Enabled { get; set; }
    public bool CleanupEnabled { get; set; }
    public string Issuer { get; set; } = String.Empty;
    public string Resource { get; set; } = String.Empty;
    public string SigningKey { get; set; } = String.Empty;
    public int MaximumStartsPerMinute { get; set; }
    public int AccessTokenLifetimeSeconds { get; set; } = 300;
    public OAuthClientRegistration[] Clients { get; set; } = [];
}

public static class InvoiceMcpOAuthComposition
{
    public static IServiceCollection AddInvoiceMcpOAuth(this IServiceCollection services, IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection(nameof(InvoiceMcpOAuthOptions));
        bool enabled = section.GetValue<bool>(nameof(InvoiceMcpOAuthOptions.Enabled));
        if (enabled || section.GetValue<bool>(nameof(InvoiceMcpOAuthOptions.CleanupEnabled)))
        {
            services.AddSingleton<IOAuthTransactionExpiryStore, OAuthTransactionTableStore>();
            services.AddSingleton<OAuthTransactionRetention>();
        }
        if (!enabled)
            return services;

        InvoiceMcpOAuthOptions options = section.Get<InvoiceMcpOAuthOptions>() ?? throw new InvalidOperationException("MCP OAuth settings are required.");
        if (options.Clients is not { Length: > 0 } || options.MaximumStartsPerMinute <= 0 || options.AccessTokenLifetimeSeconds is < 1 or > 3600)
            throw new InvalidOperationException("MCP OAuth requires registered clients, a positive authorization limit and an access-token lifetime of up to one hour.");
        bool signedClient = options.Clients.Any(client => client.Type == OAuthClientType.ChatGptClientMetadataDocument);
        if ((long)options.Clients.Length * options.MaximumStartsPerMinute
            + (signedClient ? OAuthChatGptSignedClient.MaximumAssertionsPerMinute : 0)
            > OAuthTransactionRetention.MaximumSupportedAdmissionsPerMinute)
            throw new InvalidOperationException("The combined MCP OAuth authorization and assertion limit exceeds transaction cleanup capacity.");
        IdentityProfileEnvironment.Validate(configuration);
        if (signedClient && (options.Issuer != OAuthChatGptSignedClient.TestIssuer
            || options.Resource != OAuthChatGptSignedClient.TestIssuer + "/mcp"
            || configuration["INVOICING_DEPLOYMENT_ENVIRONMENT"] != "test"
            || configuration["WEBSITE_SITE_NAME"] is { } site
                && !String.Equals(site, "niobiuminvoicing-func-test", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The signed ChatGPT client is restricted to the verified TEST deployment authority.");
        if (!Uri.TryCreate(configuration["ProfileOptions:ProfileServiceHost"], UriKind.Absolute, out Uri? identityOrigin)
            || identityOrigin.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("MCP OAuth requires the same-environment HTTPS Identity origin.");
        Guid[] applications = ValidateIdentity(configuration);

        byte[] key;
        try
        {
            key = Convert.FromBase64String(options.SigningKey);
        }
        catch (Exception error) when (error is FormatException or ArgumentNullException)
        {
            throw new InvalidOperationException("MCP OAuth requires a Base64 signing key.");
        }
        try
        {
            services.AddSingleton(new InvoiceMcpOAuthTokenService(options.Issuer, options.Resource, key,
                options.AccessTokenLifetimeSeconds, TimeProvider.System, applications));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        OAuthClientRegistration[] clients = options.Clients;
        int maximumStartsPerMinute = options.MaximumStartsPerMinute;
        services.AddSingleton<OAuthTransactionDomain>();
        if (signedClient)
        {
            string issuer = options.Issuer;
            services.AddSingleton(provider => new OAuthChatGptSignedClient(issuer,
                provider.GetRequiredService<OAuthTransactionDomain>(), provider.GetRequiredService<TimeProvider>()));
        }
        services.AddSingleton(provider => new OAuthAuthorizationCodeFlow(provider.GetRequiredService<OAuthTransactionDomain>(),
            provider.GetRequiredService<InvoiceMcpOAuthTokenService>().Resource, clients, maximumStartsPerMinute,
            signedClient ? provider.GetRequiredService<OAuthChatGptSignedClient>() : null));
        services.AddSingleton<InvoiceMcpOAuthMetadata>();
        services.AddHttpClient<IInvoiceMcpLogin, InvoiceMcpIdentityLogin>(client =>
        {
            client.BaseAddress = identityOrigin;
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxResponseHeadersLength = 16,
        }).RedactLoggedHeaders(["Authorization", "Cookie", "Set-Cookie"])
            .ConfigureAppLoginTransport();
        return services;
    }

    private static Guid[] ValidateIdentity(IConfiguration configuration)
    {
        IdentityServiceOptions? identity = configuration.GetSection(nameof(IdentityServiceOptions)).Get<IdentityServiceOptions>();
        InvoiceIdentityOptions? apps = configuration.GetSection(nameof(InvoiceIdentityOptions)).Get<InvoiceIdentityOptions>();
        if (identity == null || String.IsNullOrWhiteSpace(identity.IDTokenIssuer) || String.IsNullOrWhiteSpace(identity.IDTokenPublicKey)
            || apps == null || !apps.IsValid() || apps.Applications.Length == 0)
            throw new InvalidOperationException("MCP OAuth requires Identity assertion settings and registered applications.");
        using RSA verifier = RSA.Create();
        try
        {
            verifier.ImportFromPem(identity.IDTokenPublicKey);
            return apps.Applications;
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            throw new InvalidOperationException("MCP OAuth requires a valid Identity assertion public key.");
        }
    }
}
