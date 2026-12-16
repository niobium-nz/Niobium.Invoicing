using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Retains HTTP outcomes lost by the SDK's cached read and unconditional merge helper.</summary>
public sealed class BillingProfiles(HttpClient client, TokenCredential workload, Guid resource) : IBillingProfiles
{
    public async Task<BillingProfileResult> GetAsync(BillerAccount account, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await SendAsync(account, null, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound
                && response.Headers.TryGetValues("Niobium-Profile", out var markers)
                && markers.SequenceEqual(["missing"], StringComparer.Ordinal))
                return new(RegistrationStatus.Missing);
            if (response.StatusCode != HttpStatusCode.OK)
                return new(RegistrationStatus.Unavailable);

            Biller? biller = await response.Content.ReadFromJsonAsync<Biller>(cancellationToken);
            if (biller == null || biller.PartitionKey != account.ApplicationId || biller.RowKey != account.UserId)
                return new(RegistrationStatus.Conflict);
            BillerRegistration details = BillerRegistration.From(biller);
            return details.Validate().Count == 0 ? new(RegistrationStatus.Active, details) : new(RegistrationStatus.Conflict);
        }
        catch (JsonException)
        {
            return new(RegistrationStatus.Conflict);
        }
        catch (Exception error) when (IsServiceFailure(error, cancellationToken))
        {
            return new(RegistrationStatus.Unavailable);
        }
    }

    public async Task<RegistrationStatus> CreateAsync(BillerAccount account, BillerRegistration details, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await SendAsync(account, details, cancellationToken);
            return response.StatusCode switch
            {
                HttpStatusCode.Created => RegistrationStatus.Created,
                HttpStatusCode.PreconditionFailed => RegistrationStatus.Conflict,
                _ => RegistrationStatus.Unavailable,
            };
        }
        catch (Exception error) when (IsServiceFailure(error, cancellationToken))
        {
            return RegistrationStatus.Unavailable;
        }
    }

    private static bool IsServiceFailure(Exception error, CancellationToken cancellationToken)
        => error is HttpRequestException or IOException or AuthenticationFailedException or Azure.RequestFailedException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private async Task<HttpResponseMessage> SendAsync(BillerAccount account, BillerRegistration? details, CancellationToken cancellationToken)
    {
        if (resource == Guid.Empty || account.UserId == Guid.Empty || account.ApplicationId == Guid.Empty
            || client.BaseAddress is not { Scheme: "https", AbsolutePath: "/", UserInfo: "", Query: "", Fragment: "" })
            throw new InvalidOperationException("An authorized Profile resource and account are required.");

        AccessToken token = await workload.GetTokenAsync(new TokenRequestContext([$"api://{resource:D}/.default"]), cancellationToken);
        using HttpRequestMessage request = new(details == null ? HttpMethod.Get : HttpMethod.Put,
            $"/profile/{account.ApplicationId:D}/{account.UserId:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        if (details != null)
        {
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            request.Content = JsonContent.Create(details, options: JsonSerializerOptions.Default);
        }
        return await client.SendAsync(request, cancellationToken);
    }
}

public static class BillerRegistrationComposition
{
    public static IServiceCollection AddBillerRegistration(this IServiceCollection services, IConfiguration configuration)
    {
        IdentityProfileEnvironment.Validate(configuration);
        IConfigurationSection section = configuration.GetSection(nameof(InvoiceIdentityOptions));
        services.AddOptions<InvoiceIdentityOptions>().Bind(section)
            .Validate(options => options.IsValid(), "Invalid Identity application registrations.").ValidateOnStart();
        services.AddSingleton<InvoiceIdentityResolver>();
        services.AddTransient<IBillerRegistration>(provider => new BillerRegistrationDomain(
            provider.GetRequiredService<IBillingProfiles>(), provider.GetRequiredService<IRepository<BillerHome>>(),
            provider.GetRequiredService<IOptions<InvoiceIdentityOptions>>().Value.Applications));
        services.AddHttpClient("BillingProfiles", client =>
        {
            client.BaseAddress = new Uri(configuration["ProfileOptions:ProfileServiceHost"]!);
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 16,
        }).RedactLoggedHeaders(["Authorization", "Cookie", "Set-Cookie"]);
        // Resolve the cloud credential only for a configured application, never for local mocks.
        services.AddSingleton<IBillingProfiles>(provider =>
        {
            if (section.GetSection("Applications").GetChildren().Any())
            {
                string? caller = configuration["AzureWebJobsStorage:clientId"];
                string? resource = configuration["ProfileOptions:ProfileAppID"];
                if (!Guid.TryParse(caller, out Guid clientId) || clientId == Guid.Empty
                    || !Guid.TryParse(resource, out Guid api) || api == Guid.Empty)
                    throw new InvalidOperationException("The Profile API resource and workload client ID are required.");
                var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId.ToString("D")));
                return new BillingProfiles(provider.GetRequiredService<IHttpClientFactory>().CreateClient("BillingProfiles"), credential, api);
            }
            return new DisabledProfiles();
        });
        return services;
    }

    private sealed class DisabledProfiles : IBillingProfiles
    {
        public Task<BillingProfileResult> GetAsync(BillerAccount account, CancellationToken cancellationToken)
            => Task.FromResult(new BillingProfileResult(RegistrationStatus.Unavailable));
        public Task<RegistrationStatus> CreateAsync(BillerAccount account, BillerRegistration details, CancellationToken cancellationToken)
            => Task.FromResult(RegistrationStatus.Unavailable);
    }
}
