using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Messaging.ServiceBus;
using Niobium.Notification;
using Niobium.Platform;
using Niobium.Platform.Identity;
using Niobium.Platform.Profile;
using Niobium.Platform.ServiceBus;
using Niobium.Platform.StorageTable;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Niobium.Invoicing.Server
{
    /// <summary>
    /// Composes Functions infrastructure, identity, table entitlements and notification transport.
    /// </summary>
    public static class DependencyModule
    {
        private sealed class InvoicingRegistration
        {
        }
        private sealed class McpRegistration
        {
        }
        private sealed class QueueTelemetryRegistration
        {
        }

        /// <summary>
        /// Registers Functions, identity, profile, messaging, table support and Core services.
        /// </summary>
        /// <typeparam name="TBuilder">Host builder type supporting the required registrations.</typeparam>
        /// <param name="builder">Host builder receiving the service registrations.</param>
        /// <returns>The supplied host builder.</returns>
        public static TBuilder AddInvoicing<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
        {
            if (!builder.Services.TryBeginModuleRegistration<InvoicingRegistration>())
                return builder;

            Platform.Functions.DependencyModule.AddPlatform(builder);
            builder.AddIdentity();
            builder.AddProfile(useServicePrincipalAuthentication: true);
            builder.AddMessaging();
            builder.AddDatabase();
            builder.AddDatabaseResourceTokenSupport();
            // Preserve current rollout: ordinary scoped placement is an explicitly enabled TEST
            // pilot only. Reviewed operations always choose scoped placement in Core.
            builder.Services.TryAddSingleton(provider =>
            {
                IOptions<BillingOptions> billing = provider.GetRequiredService<IOptions<BillingOptions>>();
                IConfiguration configuration = provider.GetRequiredService<IConfiguration>();
                return new InvoiceItemPlacementPolicy(() => billing.Value.UseBillerScopedItemsForNewInvoices
                    && String.Equals(configuration["AZURE_FUNCTIONS_ENVIRONMENT"], "test", StringComparison.OrdinalIgnoreCase));
            });
            builder.AddCore();
            builder.Services.AddInvoiceMcp();
            builder.Services.AddInvoiceQueueTelemetry(builder.Configuration);
            builder.Services.AddInvoiceOperations(builder.Configuration);
            RegisterResourceAuthorityAndNotification(builder);
            return builder;
        }

        /// <summary>Registers the authenticated, stateless MCP endpoint and its tools.</summary>
        public static IServiceCollection AddInvoiceMcp(this IServiceCollection services)
        {
            if (!services.TryBeginModuleRegistration<McpRegistration>())
                return services;

            InvoiceMcpToolPermissions.ValidateRegistration();
            services.TryAddSingleton<IInvoiceVisualLinkStore, InvoiceVisualLinkTableStore>();
            services.TryAddTransient<InvoiceVisualLinkService>();
            services.AddSingleton<InvoiceMcpEndpoint>();
            services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "Niobium.Invoicing",
                    Version = "1.0.0",
                };
                options.Filters.Request.ListToolsFilters.Add(next => async (context, cancellationToken) =>
                {
                    if (!InvoiceMcpToolPermissions.MatchesRegistry(context.Server))
                        throw new McpException("Invoice tool registration is unavailable.");
                    ListToolsResult result = await next(context, cancellationToken);
                    if (result.NextCursor != null || !InvoiceMcpToolPermissions.MatchesInventory(result.Tools.Select(tool => tool.Name)))
                        throw new McpException("Invoice tool registration is unavailable.");
                    result.Tools = [.. result.Tools.Where(tool => InvoiceMcpToolPermissions.MissingPermission(tool.Name, context.User) == null)];
                    return result;
                });
                options.Filters.Request.CallToolFilters.Add(next => (context, cancellationToken) =>
                {
                    string? name = context.Params?.Name;
                    bool registryValid = InvoiceMcpToolPermissions.MatchesRegistry(context.Server);
                    if (registryValid
                        && context.MatchedPrimitive == null && InvoiceMcpToolPermissions.Requirement(name).Role == null)
                        return next(context, cancellationToken); // Preserve the SDK's genuinely unknown-tool error.
                    string? error = !registryValid
                        || context.MatchedPrimitive is not McpServerTool tool
                        || !InvoiceMcpToolPermissions.MatchesPrimitive(name, tool)
                        ? "Invoice tool registration is unavailable."
                        : InvoiceMcpToolPermissions.MissingPermission(name, context.User);
                    // The SDK discards unknown top-level arguments. In particular,
                    // a retired optional customerId would silently widen list_invoices
                    // to an unfiltered owned listing. Do not accept either spelling as
                    // a compatibility alias, including alongside a canonical value.
                    if (error == null && context.Params?.Arguments?.Keys.Any(name =>
                        name.Equals("customerId", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("customerName", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("customers", StringComparison.OrdinalIgnoreCase)) == true)
                        error = "Use the current Billee tool schema; retired customer arguments are not supported.";
                    return error == null ? next(context, cancellationToken) : ValueTask.FromResult(new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = error }],
                    });
                });
            })
                .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
                .WithTools<InvoiceMcpTools>();
            return services;
        }

        /// <summary>
        /// Adds application measurements to the platform's existing telemetry pipeline.
        /// Preserves explicit service identity after the Functions resource detector runs.
        /// Exporters remain owned by the installed Niobium platform.
        /// </summary>
        public static IServiceCollection AddInvoiceQueueTelemetry(this IServiceCollection services, IConfiguration configuration)
        {
            if (!services.TryBeginModuleRegistration<QueueTelemetryRegistration>())
                return services;

            services.AddMetrics();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<InvoiceQueueTelemetry>();
            services.AddOpenTelemetry().ConfigureResource(resource =>
            {
                // Functions 1.2.0 adds its detector after Platform's resource attributes. Keep
                // explicitly configured service identity while retaining the detector's metadata.
                List<KeyValuePair<string, object>> attributes = [];
                string? name = configuration["SERVICE_NAME"];
                string? version = configuration["SERVICE_VERSION"];
                if (!string.IsNullOrWhiteSpace(name))
                    attributes.Add(new("service.name", name));
                if (!string.IsNullOrWhiteSpace(version))
                    attributes.Add(new("service.version", version));
                resource.AddAttributes(attributes);
            }).WithMetrics(metrics => metrics.AddMeter(InvoiceQueueTelemetry.MeterName));
            return services;
        }

        /// <summary>Registers resource authority and broker within the single host composition.</summary>
        private static void RegisterResourceAuthorityAndNotification(IHostApplicationBuilder builder)
        {
            bool isDevelopment = builder.Configuration.IsDevelopmentEnvironment();
            // SignatureService stops at the first grant. Check the invoice layout before generic table entitlements.
            builder.Services.Insert(0, ServiceDescriptor.Transient<IResourceControl, InvoiceItemAccessControl>());
            builder.Services.GrantDatabasePersonalizedEntitlementTo(nameof(Invoice));
            builder.Services.GrantDatabasePersonalizedEntitlementTo(nameof(Billable),
                DatabasePermissions.Query | DatabasePermissions.Add | DatabasePermissions.Delete);
            builder.Services.GrantDatabasePersonalizedEntitlementTo(nameof(Billee),
                DatabasePermissions.Query | DatabasePermissions.Add | DatabasePermissions.Delete | DatabasePermissions.Update);
            builder.Services.AddMessagingBroker<NotifyCommand>(isDevelopment, builder.Configuration.GetSection(nameof(NotificationQueueOptions)).Bind);
        }
    }
}
