using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using Niobium.Invoicing.Authentication;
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
        /// <summary>
        /// Process-wide guard preventing repeated registration by this module.
        /// </summary>
        private static volatile bool loaded;

        /// <summary>
        /// Registers Functions, identity, profile, messaging, table support and Core services.
        /// </summary>
        /// <typeparam name="TBuilder">Host builder type supporting the required registrations.</typeparam>
        /// <param name="builder">Host builder receiving the service registrations.</param>
        /// <returns>The supplied host builder.</returns>
        public static TBuilder AddInvoicing<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
        {
            Platform.Functions.DependencyModule.AddPlatform(builder);
            builder.AddIdentity();
            builder.AddProfile(useServicePrincipalAuthentication: true);
            builder.AddMessaging();
            builder.AddDatabase();
            builder.AddDatabaseResourceTokenSupport();
            builder.AddCore();
            builder.Services.AddInvoiceMcp();
            builder.Services.AddInvoiceQueueTelemetry(builder.Configuration);
            builder.AddInvoicing(builder.Configuration.GetSection(nameof(BillingOptions)).Bind);
            return builder;
        }

        /// <summary>Registers the authenticated, stateless MCP endpoint and its tools.</summary>
        public static IServiceCollection AddInvoiceMcp(this IServiceCollection services)
        {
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
                    ListToolsResult result = await next(context, cancellationToken);
                    result.Tools = [.. result.Tools.Where(tool => MissingPermission(tool.Name, context.User) == null)];
                    return result;
                });
                options.Filters.Request.CallToolFilters.Add(next => (context, cancellationToken) =>
                {
                    string? error = MissingPermission(context.Params?.Name, context.User);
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

        private static string? MissingPermission(string? tool, ClaimsPrincipal? principal)
        {
            (string? Role, string? Message) requirement = tool switch
            {
                InvoiceMcpTools.CreateDraftTool => (InvoiceMcpScopePolicy.Draft, "The signed-in biller needs permission to create drafts."),
                "list_billees" or "get_billee" or "list_invoices" or "get_invoice" or "preview_invoice_issue"
                    => (InvoiceMcpScopePolicy.Directory, "The signed-in biller needs permission to browse billee and invoice details."),
                "create_billee" or "update_billee" or "disable_billee"
                    => (InvoiceMcpScopePolicy.Billees, "The signed-in biller needs permission to manage billees."),
                "issue_invoice" => (InvoiceMcpScopePolicy.Issue, "The signed-in biller needs permission to issue invoices."),
                _ => default,
            };
            return requirement.Role != null && principal?.IsInRole(requirement.Role) != true ? requirement.Message : null;
        }

        /// <summary>
        /// Adds application measurements to the platform's existing telemetry pipeline.
        /// Preserves explicit service identity after the Functions resource detector runs.
        /// Exporters remain owned by the installed Niobium platform.
        /// </summary>
        public static IServiceCollection AddInvoiceQueueTelemetry(this IServiceCollection services, IConfiguration configuration)
        {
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

        /// <summary>
        /// Registers resource ownership controls, default table grants and the notification broker once per
        /// process.
        /// </summary>
        /// <typeparam name="TBuilder">Host builder type supporting the required registrations.</typeparam>
        /// <param name="builder">Host builder receiving the service registrations.</param>
        /// <param name="options">Accepted binding callback; not invoked by this overload.</param>
        /// <returns>The supplied builder.</returns>
        /// <remarks>
        /// The static guard is shared across builders. Billing options are configured by Core; this overload
        /// does not invoke its options callback.
        /// </remarks>
        private static TBuilder AddInvoicing<TBuilder>(this TBuilder builder, Action<BillingOptions>? options) where TBuilder : IHostApplicationBuilder
        {
            if (loaded)
            {
                return builder;
            }

            loaded = true;

            bool isDevelopment = builder.Configuration.IsDevelopmentEnvironment();
            // SignatureService stops at the first grant. Check the invoice layout before generic table entitlements.
            builder.Services.Insert(0, ServiceDescriptor.Transient<IResourceControl, InvoiceItemAccessControl>());
            builder.Services.GrantDatabasePersonalizedEntitlementTo(nameof(Invoice));
            builder.Services.GrantDatabasePersonalizedEntitlementTo(nameof(Billable),
                DatabasePermissions.Query | DatabasePermissions.Add | DatabasePermissions.Delete);
            builder.Services.GrantDatabasePersonalizedEntitlementTo(nameof(Billee),
                DatabasePermissions.Query | DatabasePermissions.Add | DatabasePermissions.Delete | DatabasePermissions.Update);
            builder.Services.AddMessagingBroker<NotifyCommand>(isDevelopment, builder.Configuration.GetSection(nameof(NotificationQueueOptions)).Bind);

            return builder;
        }
    }
}
