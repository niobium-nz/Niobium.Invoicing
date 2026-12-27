using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Profile;

namespace Niobium.Invoicing.Server;

/// <summary>Maps the shared authoritative Profile capability to invoice registration's product rules.</summary>
public sealed class BillingProfiles(IAuthoritativeProfileService<Biller> profiles) : IBillingProfiles
{
    public async Task<BillingProfileResult> GetAsync(BillerAccount account, CancellationToken cancellationToken)
    {
        ProfileReadResult<Biller> result = await profiles.ReadAuthoritativeAsync(
            account.ApplicationId, account.UserId, cancellationToken);
        if (result.Outcome == ProfileOutcome.Missing)
            return new(RegistrationStatus.Missing);
        if (result.Outcome is ProfileOutcome.InvalidResponse or ProfileOutcome.Conflict)
            return new(RegistrationStatus.Conflict);
        if (result.Outcome != ProfileOutcome.Found)
            return new(RegistrationStatus.Unavailable);

        Biller? biller = result.Profile;
        // Only a valid billing profile for this exact account establishes eligibility.
        if (biller == null || biller.PartitionKey != account.ApplicationId || biller.RowKey != account.UserId)
            return new(RegistrationStatus.Conflict);
        BillerRegistration details = BillerRegistration.From(biller);
        return details.Validate().Count == 0 ? new(RegistrationStatus.Active, details) : new(RegistrationStatus.Conflict);
    }

    public async Task<RegistrationStatus> CreateAsync(BillerAccount account, BillerRegistration details, CancellationToken cancellationToken)
    {
        ProfileOutcome outcome = await profiles.CreateIfAbsentAsync(
            account.ApplicationId, account.UserId, details,
            ProfileRegistrationFieldNames.DeclaredMemberNames, cancellationToken);
        // On an uncertain write the domain keeps the reservation and reads again on retry.
        return outcome switch
        {
            ProfileOutcome.Created => RegistrationStatus.Created,
            ProfileOutcome.Conflict => RegistrationStatus.Conflict,
            _ => RegistrationStatus.Unavailable,
        };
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

        if (!section.GetSection(nameof(InvoiceIdentityOptions.Applications)).GetChildren().Any())
        {
            services.AddSingleton<IBillingProfiles>(new DisabledProfiles());
            return services;
        }

        // Both shared Profile clients use the host's assigned identity and the same API resource.
        services.PostConfigure<ProfileOptions>(options =>
        {
            if (!Guid.TryParse(configuration["AzureWebJobsStorage:clientId"], out Guid caller) || caller == Guid.Empty
                || !Guid.TryParse(options.ProfileAppID, out Guid resource) || resource == Guid.Empty)
                throw new InvalidOperationException("The Profile API resource and workload client ID are required.");
            if (!String.IsNullOrWhiteSpace(options.WorkloadIdentityClientId)
                && (!Guid.TryParse(options.WorkloadIdentityClientId, out Guid selected) || selected != caller))
                throw new InvalidOperationException("Profile workload identity must match the existing assigned host identity.");

            options.WorkloadIdentityClientId = caller.ToString("D");
            options.ProfileAppID = resource.ToString("D");
            options.AuthoritativeTimeout = TimeSpan.FromSeconds(20);
        });
        services.AddTransient<IBillingProfiles, BillingProfiles>();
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
