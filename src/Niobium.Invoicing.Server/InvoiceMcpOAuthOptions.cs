using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;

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
        if ((long)options.Clients.Length * options.MaximumStartsPerMinute > OAuthTransactionRetention.MaximumSupportedAdmissionsPerMinute)
            throw new InvalidOperationException("The total MCP OAuth authorization limit exceeds transaction cleanup capacity.");
        IdentityProfileEnvironment.Validate(configuration);
        if (!Uri.TryCreate(configuration["ProfileOptions:ProfileServiceHost"], UriKind.Absolute, out Uri? identityOrigin)
            || identityOrigin.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("MCP OAuth requires the same-environment HTTPS Identity origin.");
        ValidateIdentity(configuration);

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
                options.AccessTokenLifetimeSeconds, TimeProvider.System));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        OAuthClientRegistration[] clients = options.Clients;
        int maximumStartsPerMinute = options.MaximumStartsPerMinute;
        services.AddSingleton<OAuthTransactionDomain>();
        services.AddSingleton(provider => new OAuthAuthorizationCodeFlow(provider.GetRequiredService<OAuthTransactionDomain>(),
            provider.GetRequiredService<InvoiceMcpOAuthTokenService>().Resource, clients, maximumStartsPerMinute));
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
        }).RedactLoggedHeaders(["Authorization", "Cookie", "Set-Cookie"]);
        return services;
    }

    private static void ValidateIdentity(IConfiguration configuration)
    {
        IdentityServiceOptions? identity = configuration.GetSection(nameof(IdentityServiceOptions)).Get<IdentityServiceOptions>();
        InvoiceIdentityBindingOptions? bindings = configuration.GetSection(nameof(InvoiceIdentityBindingOptions)).Get<InvoiceIdentityBindingOptions>();
        if (identity == null || !Guid.TryParseExact(identity.IDTokenAudience, "D", out Guid application) || application == Guid.Empty
            || String.IsNullOrWhiteSpace(identity.IDTokenIssuer) || String.IsNullOrWhiteSpace(identity.IDTokenPublicKey)
            || bindings == null || !bindings.IsValid() || !bindings.Bindings.Any(binding => binding.IdentityApplicationId == application && binding.MayReadMcp))
            throw new InvalidOperationException("MCP OAuth requires Identity assertion settings and an approved read binding for that integration.");
        using RSA verifier = RSA.Create();
        try
        {
            verifier.ImportFromPem(identity.IDTokenPublicKey);
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            throw new InvalidOperationException("MCP OAuth requires a valid Identity assertion public key.");
        }
    }
}
