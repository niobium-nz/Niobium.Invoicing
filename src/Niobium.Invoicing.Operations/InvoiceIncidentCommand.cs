using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Operations;

/// <summary>
/// Internal read-only hosted command. Exact business identifiers arrive on stdin
/// from a separately authorized private workflow, not public GitHub inputs.
/// </summary>
internal static class InvoiceIncidentCommand
{
    public static async Task<int> RunAsync()
    {
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(2));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        string status;
        try
        {
            IncidentPolicy policy = await Program.ReadInputAsync<IncidentPolicy>(stop.Token);
            policy.Validate();
            await Program.RequireDeployedRevision(policy.Origin, policy.ExpectedCommit, stop.Token);
            TableClientOptions options = new();
            options.Diagnostics.IsLoggingContentEnabled = false;
            options.Retry.MaxRetries = 1;
            TableServiceClient service = new(policy.TableEndpoint,
                new AzureCliCredential(new AzureCliCredentialOptions { TenantId = policy.TenantId.ToString("D") }), options);
            ReadOnlyFactory factory = new(service, policy.Target);
            using ServiceProvider repositories = BuildReadOnlyRepositories(factory);
            InvoiceIncidentDiagnosis diagnosis = new(repositories.GetRequiredService<IRepository<Invoice>>(),
                repositories.GetRequiredService<IRepository<InvoiceIssueOperation>>(),
                new(repositories.GetRequiredService<IRepository<InvoiceItem>>(), repositories.GetRequiredService<IRepository<BillerInvoiceItem>>()),
                repositories.GetRequiredService<IRepository<InvoiceNotificationDelivery>>());
            InvoiceIncidentReport report = await diagnosis.InspectAsync(policy.Target, stop.Token);
            // Do not publish a mixed-tier/revision observation if a deployment changed while reading.
            await Program.RequireDeployedRevision(policy.Origin, policy.ExpectedCommit, stop.Token);
            bool complete = report.Observation != IncidentObservation.ConcurrentChange;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = complete ? "classified" : "inconclusive",
                report
            }, Program.Json));
            return complete ? 0 : 1;
        }
        catch (OperationCanceledException) { status = "interrupted"; }
        catch (AuthenticationFailedException) { status = "azure_login_unavailable"; }
        catch (RequestFailedException e) { status = e.Status is 401 or 403 ? "storage_permission_denied" : "storage_unavailable"; }
        catch (HttpRequestException e)
        {
            status = e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                ? "access_denied" : "read_or_release_unavailable";
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or FormatException or
            IOException or InvalidOperationException or KeyNotFoundException or NullReferenceException)
        {
            status = "policy_or_release_unverified";
        }
        // Exceptions contain table keys and response details. Never print them.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            status
        }, Program.Json));
        return 1;
    }

    internal static ServiceProvider BuildReadOnlyRepositories(ReadOnlyFactory factory)
    {
        // Same installed open-generic table repository as the app, with an
        // intentionally private factory and no logging of row keys or bodies.
        ServiceCollection services = new();
        services.AddSingleton<IAzureTableClientFactory>(factory);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddTransient(typeof(IRepository<>), typeof(CloudTableRepository<>));
        return services.BuildServiceProvider();
    }

    internal sealed class IncidentPolicy
    {
        public required string Stage
        {
            get; init;
        }
        public required string ExpectedCommit
        {
            get; init;
        }
        public required Guid TenantId
        {
            get; init;
        }
        public required Guid Biller
        {
            get; init;
        }
        public required Guid ManagementGroup
        {
            get; init;
        }
        public long? InvoiceId
        {
            get; init;
        }
        public Guid? OperationId
        {
            get; init;
        }

        internal string Origin => Stage switch
        {
            "test" => "https://test.api.invoicing.niobium.co.nz",
            "prod" => "https://api.invoicing.niobium.co.nz",
            _ => throw new InvalidDataException("Unknown environment.")
        };
        internal Uri TableEndpoint => new($"https://niobiuminvoicingstd{Stage}.table.core.windows.net");
        internal InvoiceIncidentTarget Target => new(Biller, ManagementGroup, InvoiceId, OperationId);

        public void Validate()
        {
            _ = Origin;
            if (!Regex.IsMatch(ExpectedCommit, "^[0-9a-f]{40}$", RegexOptions.CultureInvariant) ||
                TenantId == Guid.Empty || Biller == Guid.Empty || ManagementGroup == Guid.Empty ||
                InvoiceId is <= 0 || OperationId == Guid.Empty || (InvoiceId == null && OperationId == null))
                throw new InvalidDataException("Invalid incident policy.");
        }
    }

    internal sealed class ReadOnlyFactory(TableServiceClient service, InvoiceIncidentTarget target) : IAzureTableClientFactory
    {
        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table,
            string? partition = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DatabasePermissions[] requested = permissions.ToArray();
            string owner = Invoice.BuildPartitionKey(target.Biller);
            bool inScope = table switch
            {
                nameof(Invoice) or nameof(InvoiceIssueOperation) or nameof(InvoiceNotificationDelivery) => partition == owner,
                nameof(BillerInvoiceItem) when target.InvoiceId is long exact => partition == BillerInvoiceItem.BuildPartitionKey(target.Biller, exact),
                nameof(BillerInvoiceItem) => partition != null && partition.StartsWith(owner + "_", StringComparison.Ordinal) &&
                    long.TryParse(partition.AsSpan(owner.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
                    id > 0 && partition == BillerInvoiceItem.BuildPartitionKey(target.Biller, id),
                _ => false
            };
            if (!inScope || requested.Length != 1 || requested[0] != DatabasePermissions.Query)
                throw new InvalidOperationException("Unapproved incident table operation.");
            return Task.FromResult(service);
        }
    }
}

