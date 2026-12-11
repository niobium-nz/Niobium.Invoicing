using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Platform;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server.Authentication;

public static class InvoiceOAuthRegistration
{
    public static IServiceCollection AddInvoiceOAuth(this IServiceCollection services)
    {
        services.AddOptions<InvoiceOAuthOptions>()
            .Configure<IConfiguration>((options, configuration) => options.Load(configuration[InvoiceOAuthOptions.ConfigurationKey]))
            .Validate(options => options.IsValid(), "The Invoicing OAuth registrations or business grants are invalid.")
            .ValidateOnStart();
        // /oauth/token belongs to this service. The legacy generic /token route is explicitly retired by the guard.
        services.PostConfigure<IdentityServiceOptions>(options => options.AccessTokenEndpoint = "token");
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<InvoiceOAuthPolicy>();
        services.AddTransient<InvoiceOAuthTokens>();
        services.AddTransient<OAuthTransactionDomain>();
        services.AddTransient<InvoiceTokenExchangeGuard>();
        services.AddTransient<InvoiceOAuthEndpoints>();
        services.AddHttpClient<InvoiceIdentityAuthentication>(http => http.Timeout = TimeSpan.FromSeconds(20))
            .ConfigureAutoRedirect(false)
            .ConfigurePrimaryHttpMessageHandler((handler, _) =>
            {
                if (handler is SocketsHttpHandler sockets) sockets.UseCookies = false;
                else if (handler is HttpClientHandler client) client.UseCookies = false;
                else throw new InvalidOperationException("Identity authentication requires an isolated cookie-free transport.");
            })
            .AddStandardResilienceHandler(options => options.Retry.DisableForUnsafeHttpMethods());
        return services;
    }
}
