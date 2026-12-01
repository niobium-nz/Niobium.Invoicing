using System.Globalization;
using Azure;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Testing;

internal enum LegacyInvoiceParentEvidence
{
    MissingParent,
    SingleParentRequiresAttribution,
    SharedParentKey,
}

internal sealed record LegacyInvoiceItemInventory(
    long ParentRows, long LineRows, long NoncanonicalParentKeys, long NoncanonicalLineKeys)
{
    internal LegacyInvoiceParentEvidence ParentEvidence => ParentRows switch
    {
        0 => LegacyInvoiceParentEvidence.MissingParent,
        1 => LegacyInvoiceParentEvidence.SingleParentRequiresAttribution,
        _ => LegacyInvoiceParentEvidence.SharedParentKey,
    };

    internal static async Task<LegacyInvoiceItemInventory> ReadAsync(TableClient invoices, TableClient lines,
        long invoiceID, CancellationToken cancellationToken)
    {
        long parentRows = 0;
        long noncanonicalParentKeys = 0;
        // A legacy partition is shared by every parent row with this exact invoice key.
        await foreach (TableEntity parent in ReadParents(invoices, invoiceID, cancellationToken))
        {
            parentRows++;
            bool hasBillerKey = Guid.TryParseExact(parent.PartitionKey, "D", out Guid biller);
            if (!hasBillerKey || biller == Guid.Empty || parent.PartitionKey != Invoice.BuildPartitionKey(biller))
                noncanonicalParentKeys++;
        }

        string linePartition = InvoiceItem.BuildPartitionKey(invoiceID);
        string lineFilter = TableClient.CreateQueryFilter($"PartitionKey eq {linePartition}");
        long lineRows = 0;
        long noncanonicalLineKeys = 0;
        await foreach (TableEntity line in lines.QueryAsync<TableEntity>(lineFilter,
            select: [nameof(TableEntity.RowKey)], cancellationToken: cancellationToken))
        {
            lineRows++;
            bool hasLineKey = long.TryParse(line.RowKey, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long lineID);
            if (!hasLineKey || line.RowKey != lineID.ToString(CultureInfo.InvariantCulture))
                noncanonicalLineKeys++;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(parentRows, lineRows, noncanonicalParentKeys, noncanonicalLineKeys);
    }

    internal static async Task RequireOnlyObservedParentAsync(TableClient invoices, Guid biller, long invoiceID,
        ETag? observedVersion, CancellationToken cancellationToken)
    {
        if (observedVersion is ETag version && (version == ETag.All || String.IsNullOrWhiteSpace(version.ToString())))
            throw new InvalidDataException("A fixture parent needs an exact observed version.");

        string owner = Invoice.BuildPartitionKey(biller);
        bool found = false;
        await foreach (TableEntity parent in ReadParents(invoices, invoiceID, cancellationToken))
        {
            if (found || parent.PartitionKey != owner || parent.ETag != observedVersion)
                throw new InvalidDataException("The fixture parent set changed or contains another owner.");
            found = true;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (found != observedVersion.HasValue)
            throw new InvalidDataException("The fixture parent set changed or contains another owner.");
    }

    private static AsyncPageable<TableEntity> ReadParents(TableClient invoices, long invoiceID, CancellationToken cancellationToken)
    {
        string invoiceKey = Invoice.BuildRowKey(invoiceID);
        string filter = TableClient.CreateQueryFilter($"RowKey eq {invoiceKey}");
        return invoices.QueryAsync<TableEntity>(filter, maxPerPage: 1,
            select: [nameof(TableEntity.PartitionKey)], cancellationToken: cancellationToken);
    }
}
