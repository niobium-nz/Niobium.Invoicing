using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Messaging;

namespace Niobium.Invoicing;

/// <summary>
/// Registers invoice domains, flows and billing options. The host chooses
/// and registers concrete storage, profile and messaging infrastructure.
/// </summary>
public static class DependencyModule
{
    private sealed class CoreRegistration
    {
    }

    /// <summary>Registers Core once per service collection.</summary>
    public static TBuilder AddCore<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (!builder.Services.TryBeginModuleRegistration<CoreRegistration>())
            return builder;

        bool isDevelopment = builder.Configuration.IsDevelopmentEnvironment();
        builder.Services.AddMessaging(isDevelopment);
        // IdentityModel's PII toggle is process-wide, not per provider.
        // Never mutate it from Core or enable it implicitly for development.
        builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection(nameof(BillingOptions)).Bind);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton(InvoiceItemPlacementPolicy.LegacyOrdinary);
        builder.Services.TryAddTransient<InvoiceItemStore>();
        builder.Services.TryAddTransient<BilleeDisablementStore>();
        builder.Services.TryAddTransient<InvoiceIssueOperationDomain>();
        builder.Services.TryAddTransient<Func<IssueFlow>>(provider => () => provider.GetRequiredService<IssueFlow>());
        builder.Services.RegisterDomainComponents(typeof(DependencyModule));
        return builder;
    }
}
