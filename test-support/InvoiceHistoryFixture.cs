using Azure;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Testing;

// Independent raw fixture cleanup can be installed before the application schema.
// Validate first; the awaited callback must conditionally delete the observed
// owning invoice before any history child is removed.
internal static class InvoiceHistoryFixture
{
    internal const string RevisionsTable = "InvoiceRevision";
    internal const string PartsTable = "InvoiceRevisionPart";
    private static readonly string[] IdentityFields = ["PartitionKey", "RowKey", "Version", "InvoiceCreated", "Revision"];

    internal static async Task RemoveAsync(TableClient revisions, TableClient parts, TableEntity owned,
        Guid biller, long invoice, Guid billee, Func<Task> deleteOwnedInvoice, CancellationToken cancellationToken = default, Func<Task>? verifyRelease = null)
    {
        if (biller == Guid.Empty || billee == Guid.Empty || owned.PartitionKey != Invoice.BuildPartitionKey(biller)
            || owned.RowKey != Invoice.BuildRowKey(invoice) || owned.GetGuid(nameof(Invoice.Billee)) != billee
            || !Conditional(owned))
            throw Invalid();
        ArgumentNullException.ThrowIfNull(deleteOwnedInvoice);
        Guid? referenced = InvoiceCheckpoint.ReadHistoryReference(owned, out bool softDeleted, out int lifecycleVersion);
        bool expected = referenced.HasValue;
        DateTimeOffset created = Invoice.ParseID(invoice);
        List<TableEntity> revisionRows = await ReadAsync(revisions, owned.PartitionKey, created, false, expected, cancellationToken);
        List<TableEntity> partRows = await ReadAsync(parts, owned.PartitionKey, created, true, expected || revisionRows.Count > 0, cancellationToken);

        Dictionary<Guid, int?> selected = revisionRows.ToDictionary(row => Guid.ParseExact(row.RowKey, "D"), row => row.GetInt32("Version"));
        // A frozen-link history candidate may be written before its parent commits lifecycle schema 7.
        if ((referenced.HasValue && (!selected.TryGetValue(referenced.Value, out int? version)
                || (version is 3 or 5 or 7) != softDeleted || (version is 4 or 5) != (lifecycleVersion == 6)
                || (version is 6 or 7) != (lifecycleVersion == 7)))
            || (lifecycleVersion < 5 && selected.Values.Any(version => version is 4 or 5))
            || (lifecycleVersion < 7 && selected.Values.Contains(7))
            || partRows.Any(row => !selected.ContainsKey(row.GetGuid("Revision")!.Value)))
            throw Invalid();

        // The caller deletes its owned lines and observed parent with conditional
        // versions. A failed or uncertain callback leaves every history row intact.
        if (verifyRelease is not null) await verifyRelease();
        await deleteOwnedInvoice();

        // Validate the complete selected set before removing any child. No key
        // reconstruction, broad partition deletion, wildcard ETag or body logging.
        foreach (TableEntity part in partRows)
        {
            if (verifyRelease is not null) await verifyRelease();
            await parts.DeleteEntityAsync(part.PartitionKey, part.RowKey, part.ETag, cancellationToken);
        }
        foreach (TableEntity revision in revisionRows)
        {
            if (verifyRelease is not null) await verifyRelease();
            await revisions.DeleteEntityAsync(revision.PartitionKey, revision.RowKey, revision.ETag, cancellationToken);
        }
    }

    private static async Task<List<TableEntity>> ReadAsync(TableClient table, string biller, DateTimeOffset invoice,
        bool part, bool required, CancellationToken cancellationToken)
    {
        List<TableEntity> result = [];
        try
        {
            string filter = TableClient.CreateQueryFilter($"PartitionKey eq {biller} and InvoiceCreated eq {invoice}");
            await foreach (TableEntity row in table.QueryAsync<TableEntity>(filter, maxPerPage: 100, select: IdentityFields,
                cancellationToken: cancellationToken))
            {
                if (result.Count >= 10000 || row.PartitionKey != biller || row.GetDateTimeOffset("InvoiceCreated") != invoice
                    || (part ? row.GetInt32("Version") != 1 : row.GetInt32("Version") is not (1 or 2 or 3 or 4 or 5 or 6 or 7))
                    || !Conditional(row) || String.IsNullOrWhiteSpace(row.RowKey))
                    throw Invalid();
                if (part)
                {
                    if (!row.TryGetValue("Revision", out object? value) || value is not Guid revision || revision == Guid.Empty)
                        throw Invalid();
                }
                else if (!Guid.TryParseExact(row.RowKey, "D", out Guid revision) || revision == Guid.Empty)
                    throw Invalid();
                result.Add(row);
            }
        }
        catch (RequestFailedException error) when (!required && error.Status == 404 && error.ErrorCode == "TableNotFound")
        {
            return [];
        }
        return result;
    }

    private static bool Conditional(TableEntity row) => !String.IsNullOrWhiteSpace(row.ETag.ToString()) && row.ETag != ETag.All;
    private static InvalidOperationException Invalid() => new("Invoice history fixture ownership or representation could not be verified.");
}
