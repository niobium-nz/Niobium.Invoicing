using System.Globalization;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.WebUtilities;

namespace Niobium.Invoicing.Testing;

/// <summary>Read a single random, suite-owned Login. The caller cannot choose the host or address.</summary>
internal sealed class SyntheticLoginReader
{
    private const string TableHost = "https://niobiumidentitystdtest.table.core.windows.net";
    private string Partition { get; }
    // Identity alone assigns this reserved key to exact TEST fixtures. A normal
    // mailbox can share the three-letter tag but cannot contain the separator.
    private const string Synthetic = "synthetic|";
    private string Prefix { get; }
    internal string RowKey => Synthetic + Email;
    private readonly TableClient table;
    internal string Email { get; }

    internal SyntheticLoginReader(Guid application, string suite, string settings)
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
        Prefix = Synthetic + tag;
        Email = tag + Guid.NewGuid().ToString("N") + "@test.invalid";
        table = Open(application, settings);
    }

    private TableClient Open(Guid application, string settings)
    {
        // Scope each SAS to this suite's synthetic email range, one app and read-only HTTPS.
        // No CLI login, storage key or subscription-wide reader role is accepted.
        const string failure = "TEST Identity Login reader must be a scoped, read-only Table service SAS for each app.";
        try
        {
            using JsonDocument document = JsonDocument.Parse(settings,
                new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
            string raw = document.RootElement.GetProperty(application.ToString("D")).GetString()!;
            var fields = QueryHelpers.ParseQuery(raw);
            if (raw.Contains("://", StringComparison.Ordinal) || fields.Values.Any(v => v.Count != 1) || fields["sp"] != "r" || fields["spr"] != "https"
                || !String.Equals(fields["tn"], "Login", StringComparison.OrdinalIgnoreCase)
                || fields["spk"] != Partition || fields["epk"] != Partition
                || fields["srk"] != Prefix || fields["erk"] != Prefix + "~"
                || fields.ContainsKey("si") || fields.ContainsKey("ss") || fields.ContainsKey("srt")
                || !DateTimeOffset.TryParse(fields["se"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry)
                || expiry <= DateTimeOffset.UtcNow || String.IsNullOrWhiteSpace(fields["sig"]))
                throw new InvalidOperationException(failure);
            return new TableClient(new Uri(TableHost + "/Login"), new AzureSasCredential(raw.TrimStart('?')),
                new TableClientOptions { Diagnostics = { IsLoggingEnabled = false, IsDistributedTracingEnabled = false } });
        }
        catch (Exception)
        {
            throw new InvalidOperationException(failure);
        }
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
            throw new InvalidOperationException("Cannot read the generated TEST Login row. Verify reader scope and expiry.");
        }
    }
}
