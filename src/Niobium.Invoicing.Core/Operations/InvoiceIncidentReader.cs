using System.Globalization;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Operations;

/// <summary>Use the existing server's same-tier storage identity and exact read-only incident scope.</summary>
public interface IInvoiceIncidentReader
{
    Task<InvoiceIncidentReport> InspectAsync(InvoiceIncidentTarget target, CancellationToken cancellationToken);
}

public sealed class InvoiceIncidentReader(IAzureTableClientFactory source) : IInvoiceIncidentReader
{
    public async Task<InvoiceIncidentReport> InspectAsync(InvoiceIncidentTarget target, CancellationToken cancellationToken)
    {
        // Existing shared open-generic mapper, but no logger that could echo
        // exact row keys from an Azure failure and no write-capable factory.
        using ServiceProvider repositories = BuildRepositories(new IncidentTableReadFactory(source, target));
        InvoiceIncidentDiagnosis diagnosis = new(repositories.GetRequiredService<IRepository<Invoice>>(),
            repositories.GetRequiredService<IRepository<InvoiceIssueOperation>>(),
            new(repositories.GetRequiredService<IRepository<InvoiceItem>>(), repositories.GetRequiredService<IRepository<BillerInvoiceItem>>()),
            repositories.GetRequiredService<IRepository<InvoiceNotificationDelivery>>());
        return await diagnosis.InspectAsync(target, cancellationToken);
    }

    internal static ServiceProvider BuildRepositories(IncidentTableReadFactory factory)
    {
        ServiceCollection services = new();
        services.AddSingleton<IAzureTableClientFactory>(factory);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddTransient(typeof(IRepository<>), typeof(CloudTableRepository<>));
        return services.BuildServiceProvider();
    }
}

internal sealed class IncidentTableReadFactory(IAzureTableClientFactory source, InvoiceIncidentTarget target) : IAzureTableClientFactory
{
    public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table,
        string? partition = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string owner = Invoice.BuildPartitionKey(target.Biller);
        DatabasePermissions[] requested = permissions.ToArray();
        bool inScope = table switch
        {
            nameof(Invoice) or nameof(InvoiceIssueOperation) or nameof(InvoiceNotificationDelivery) => partition == owner,
            nameof(BillerInvoiceItem) when target.InvoiceId is long exact => partition == BillerInvoiceItem.BuildPartitionKey(target.Biller, exact),
            nameof(BillerInvoiceItem) => partition != null && partition.StartsWith(owner + "_", StringComparison.Ordinal) &&
                long.TryParse(partition.AsSpan(owner.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
                id > 0 && partition == BillerInvoiceItem.BuildPartitionKey(target.Biller, id),
            _ => false
        };
        if (target.Biller == Guid.Empty || target.ManagementGroup == Guid.Empty || !inScope ||
            requested.Length != 1 || requested[0] != DatabasePermissions.Query)
            throw new InvalidOperationException("Unapproved incident table operation.");
        return source.CreateClientAsync(requested, table, partition, cancellationToken);
    }
}

