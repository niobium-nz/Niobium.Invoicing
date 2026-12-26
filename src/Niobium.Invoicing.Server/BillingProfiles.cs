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
        // The shared transport already authenticates and binds authority and
        // subject. The owning domain still validates product-specific identity
        // and profile content rather than assuming every Found is eligible.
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
        // Neither a transport failure nor an uncertain write is permission to
        // overwrite. Registration retains its authoritative re-read and group
        // reservation; a caller's exact retry re-reads the current profile.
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
        bool hasApplications = section.GetSection("Applications").GetChildren().Any();
        // Reuse the host's existing assigned workload ID and Profile resource,
        // not a second transport or additional manually maintained secret.
        // Keep unconfigured local legacy callers on their existing behavior.
        services.PostConfigure<ProfileOptions>(options =>
        {
            if (hasApplications && Guid.TryParse(configuration["AzureWebJobsStorage:clientId"], out Guid caller)
                && caller != Guid.Empty)
            {
                if (!String.IsNullOrWhiteSpace(options.WorkloadIdentityClientId)
                    && (!Guid.TryParse(options.WorkloadIdentityClientId, out Guid selected) || selected != caller))
                    throw new InvalidOperationException("Profile workload identity must match the existing assigned host identity.");
                options.WorkloadIdentityClientId = caller.ToString("D");
                options.AuthoritativeTimeout = TimeSpan.FromSeconds(20);
            }
        });
        services.AddTransient<IBillingProfiles>(provider =>
        {
            if (!hasApplications)
                return new DisabledProfiles();
            if (!Guid.TryParse(configuration["AzureWebJobsStorage:clientId"], out Guid clientId) || clientId == Guid.Empty
                || !Guid.TryParse(configuration["ProfileOptions:ProfileAppID"], out Guid resource) || resource == Guid.Empty)
                throw new InvalidOperationException("The Profile API resource and workload client ID are required.");
            return new BillingProfiles(provider.GetRequiredService<IAuthoritativeProfileService<Biller>>());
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
