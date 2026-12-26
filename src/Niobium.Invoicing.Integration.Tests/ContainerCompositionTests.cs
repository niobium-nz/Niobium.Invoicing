using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Logging;
using ModelContextProtocol.Server;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Invoicing.Server;
using Niobium.Identity;
using Niobium.Messaging;
using Niobium.Notification;
using Niobium.Platform;
using Niobium.Profile;
using Niobium.Database.StorageTable;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class ContainerCompositionTests
{
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task Independent_development_and_production_like_containers_register_each_module_once(bool developmentFirst, bool firstCoreFirst)
    {
        // No host is started and no external provider is called. Each graph
        // uses separate fictional service coordinates and its own options.
        bool sensitiveLoggingBefore = IdentityModelEventSource.ShowPII;
        HostApplicationBuilder first = Builder(developmentFirst, "first");
        HostApplicationBuilder second = Builder(!developmentFirst, "second");
        await using ServiceProvider firstProvider = await Compose(first, developmentFirst, "first", firstCoreFirst);
        await using ServiceProvider secondProvider = await Compose(second, !developmentFirst, "second", !firstCoreFirst);

        Assert.AreNotSame(firstProvider.GetRequiredService<IOptions<BillingOptions>>().Value,
            secondProvider.GetRequiredService<IOptions<BillingOptions>>().Value);
        Assert.AreNotSame(firstProvider.GetRequiredService<InvoiceItemPlacementPolicy>(),
            secondProvider.GetRequiredService<InvoiceItemPlacementPolicy>());
        Assert.AreNotSame(firstProvider.GetRequiredService<InvoiceQueueTelemetry>(),
            secondProvider.GetRequiredService<InvoiceQueueTelemetry>());
        Assert.AreNotSame(firstProvider.GetRequiredService<InvoiceMcpEndpoint>(),
            secondProvider.GetRequiredService<InvoiceMcpEndpoint>());
        Assert.AreEqual(sensitiveLoggingBefore, IdentityModelEventSource.ShowPII,
            "Host composition must not change process-wide IdentityModel logging policy.");
    }

    [TestMethod]
    public async Task Core_before_server_preserves_an_explicit_caller_placement_policy()
    {
        HostApplicationBuilder builder = Builder(true, "explicit");
        var policy = new InvoiceItemPlacementPolicy(() => false);
        builder.Services.AddSingleton(policy);
        builder.AddCore();
        builder.AddInvoicing();
        await using ServiceProvider provider = builder.Services.BuildServiceProvider();
        Assert.AreSame(policy, provider.GetRequiredService<InvoiceItemPlacementPolicy>());
        Assert.AreEqual(InvoiceItemLayout.Legacy,
            provider.GetRequiredService<InvoiceItemStore>().LayoutForNewInvoice(InvoiceItemCreationIntent.Ordinary));
    }

    private static HostApplicationBuilder Builder(bool development, string label)
    {
        string environment = development ? Environments.Development : Environments.Production;
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = environment
        });
        builder.Configuration["SERVICE_ENVIRONMENT"] = environment;
        builder.Configuration["ASPNETCORE_ENVIRONMENT"] = environment;
        builder.Configuration["BillingOptions:InvoiceTokenSecretSalt"] = "synthetic-" + label;
        builder.Configuration["BillingOptions:GetInvoiceEndpoint"] = $"https://{label}.example.invalid/invoice";
        builder.Configuration["BillingOptions:UseBillerScopedItemsForNewInvoices"] = development ? "true" : "false";
        builder.Configuration["ProfileOptions:ProfileServiceHost"] = $"https://{label}.example.invalid";
        builder.Configuration["ProfileOptions:ProfileServiceEndpoint"] = "/profile";
        builder.Configuration["ProfileOptions:ProfileAppID"] = Guid.NewGuid().ToString("D");
        builder.Configuration["StorageTableOptions:FullyQualifiedDomainName"] = $"{label}.table.core.windows.net";
        builder.Configuration["ServiceBusOptions:FullyQualifiedNamespace"] = $"{label}.servicebus.windows.net";
        builder.Configuration["NotificationQueueOptions:FullyQualifiedNamespace"] = $"{label}-notify.servicebus.windows.net";
        return builder;
    }

    private static async Task<ServiceProvider> Compose(HostApplicationBuilder builder, bool development, string label, bool coreFirst)
    {
        if (coreFirst)
            builder.AddCore();
        builder.AddInvoicing();
        int count = builder.Services.Count;
        builder.AddInvoicing();
        builder.AddCore();
        builder.Services.AddInvoiceMcp();
        builder.Services.AddInvoiceQueueTelemetry(builder.Configuration);
        builder.Services.AddInvoiceOperations();
        Assert.AreEqual(count, builder.Services.Count, "Repeating the same composition must not add registrations.");
        Assert.AreEqual(1, builder.Services.Count(item => item.ServiceType == typeof(InvoiceMcpEndpoint)));
        Assert.AreEqual(1, builder.Services.Count(item => item.ServiceType == typeof(InvoiceQueueTelemetry)));
        Assert.AreEqual(1, builder.Services.Count(item => item.ServiceType == typeof(IEntitlementDescriptor)
            && item.ImplementationType == typeof(InvoiceOperationsEntitlementDescriptor)));
        Assert.AreEqual(development ? 0 : 1, builder.Services.Count(item => item.ServiceType == typeof(IMessagingBroker<NotifyCommand>)),
            "The host's specific notification-broker registration is not duplicated.");
        ServiceProvider provider = builder.Services.BuildServiceProvider();
        try
        {
            BillingOptions billing = provider.GetRequiredService<IOptions<BillingOptions>>().Value;
            Assert.AreEqual("synthetic-" + label, billing.InvoiceTokenSecretSalt);
            Assert.AreEqual(development, billing.UseBillerScopedItemsForNewInvoices);
            Assert.AreEqual($"https://{label}.example.invalid", provider.GetRequiredService<IOptions<ProfileOptions>>().Value.ProfileServiceHost);
            Assert.AreEqual($"{label}.table.core.windows.net", provider.GetRequiredService<IOptions<StorageTableOptions>>().Value.FullyQualifiedDomainName);
            InvoiceItemStore itemStore = provider.GetRequiredService<InvoiceItemStore>();
            Assert.AreEqual(InvoiceItemLayout.Legacy, itemStore.LayoutForNewInvoice(InvoiceItemCreationIntent.Ordinary));
            // Exercise the placement gate independently of the development-broker composition.
            // Setting the Functions environment before composition would select a different
            // messaging mode. No host or provider operation is started here.
            builder.Configuration["AZURE_FUNCTIONS_ENVIRONMENT"] = development ? "test" : "prod";
            Assert.AreEqual(development ? InvoiceItemLayout.BillerScoped : InvoiceItemLayout.Legacy,
                itemStore.LayoutForNewInvoice(InvoiceItemCreationIntent.Ordinary));
            builder.Configuration["AZURE_FUNCTIONS_ENVIRONMENT"] = null;
            Assert.AreEqual(InvoiceItemLayout.BillerScoped,
                itemStore.LayoutForNewInvoice(InvoiceItemCreationIntent.ReviewedOperation));
            Assert.IsNotNull(provider.GetRequiredService<TimeProvider>());
            Assert.IsNotNull(provider.GetRequiredService<IRepository<Invoice>>());
            Assert.IsNotNull(provider.GetRequiredService<IProfileService<Biller>>());
            string broker = provider.GetRequiredService<IMessagingBroker<NotifyCommand>>().GetType().Name;
            StringAssert.StartsWith(broker, development ? "DevelopmentMessagingBroker" : "ServiceBusQueueBroker");
            IResourceControl[] controls = provider.GetServices<IResourceControl>().ToArray();
            Assert.IsTrue(controls.Length >= 2);
            Assert.IsInstanceOfType<InvoiceItemAccessControl>(controls[0]);
            Assert.AreEqual(1, controls.Count(item => item is InvoiceItemAccessControl));
            Assert.AreEqual(1, controls.Count(item => item.GetType().Name == "DefaultTableControl"));
            CollectionAssert.AreEquivalent(InvoiceMcpToolPermissions.ClassifiedNames.ToArray(),
                provider.GetServices<McpServerTool>().Select(tool => tool.ProtocolTool.Name).ToArray());
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }
}
