using Azure;
using Azure.Data.Tables;
using Azure.Identity;

namespace Niobium.Invoicing.Testing;

/// <summary>Read a single random, suite-owned Login. The caller cannot choose the host or address.</summary>
internal sealed class SyntheticLoginReader
{
    private const string TableHost = "https://niobiumidentitystdtest.table.core.windows.net";
    internal string Partition { get; }
    // Identity alone assigns this reserved key to exact TEST fixtures. A normal
    // mailbox can share the three-letter tag but cannot contain the separator.
    private const string Synthetic = "synthetic|";
    internal string RowKey => Synthetic + Email;
    private readonly TableClient table;
    internal string Email { get; }

    internal SyntheticLoginReader(Guid application, string suite)
    {
        if (application == Guid.Empty)
            throw new InvalidOperationException("A registered TEST application is required.");
        string tag = suite switch
        {
            "discovery" => "ivc-",
            "interactive" => "ivt-",
            _ => throw new InvalidOperationException("Unknown TEST runner."),
        };
        Partition = $"60|{application:D}";
        Email = tag + Guid.NewGuid().ToString("N") + "@test.invalid";
        // Reuse the OIDC session established by azure/login in this job. No
        // developer credential chain, account keys, or caller-supplied endpoints.
        table = new TableClient(new Uri(TableHost), "Login", new AzureCliCredential(),
            new TableClientOptions { Diagnostics = { IsLoggingEnabled = false, IsDistributedTracingEnabled = false } });
    }

    internal async Task<TableEntity?> ReadOwnRowAsync()
    {
        try
        {
            NullableResponse<TableEntity> row = await table.GetEntityIfExistsAsync<TableEntity>(Partition, RowKey,
                select: ["Challenge", "TestEmailCode", "SentAt", "User", "RegistrationPending"]);
            return row.HasValue ? row.Value : null;
        }
        catch (Exception)
        {
            throw new InvalidOperationException("Cannot read the generated TEST Login row. Verify the Azure login and TEST Login table reader assignment.");
        }
    }
}
