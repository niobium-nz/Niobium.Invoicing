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

internal sealed record LegacyInvoiceItemBillerSample(
    int MaximumInvoiceRows, int SampledInvoiceRows, bool HasMoreInvoiceRows,
    int NoncanonicalInvoiceKeys, int UnverifiedParents, int MissingParents,
    int SingleParentsRequiringAttribution, int SharedParentKeys, int EmptyLinePartitions,
    long LineRows, long NoncanonicalParentKeys, long NoncanonicalLineKeys)
{
    public int? MatchingCommittedPreparations { get; init; }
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

    internal static async Task<LegacyInvoiceItemBillerSample> ReadBillerSampleAsync(TableClient invoices,
        TableClient lines, Guid biller, int maximumInvoiceRows, CancellationToken cancellationToken,
        LegacyInvoiceItemAttribution? attribution = null)
    {
        if (biller == Guid.Empty)
            throw new ArgumentException("The biller must be identified.", nameof(biller));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumInvoiceRows);

        string owner = Invoice.BuildPartitionKey(biller);
        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {owner}");
        string[] keys = [nameof(TableEntity.PartitionKey), nameof(TableEntity.RowKey)];
        List<TableEntity> sampled = [];
        bool hasMore = false;
        await foreach (TableEntity invoice in invoices.QueryAsync<TableEntity>(filter,
            maxPerPage: Math.Min(maximumInvoiceRows, 1000), select: keys, cancellationToken: cancellationToken))
        {
            if (sampled.Count == maximumInvoiceRows)
            {
                hasMore = true;
                break;
            }
            sampled.Add(invoice);
        }

        int noncanonicalInvoiceKeys = 0;
        int unverifiedParents = 0;
        int matchingCommittedPreparations = 0;
        List<LegacyInvoiceItemInventory> observed = [];
        foreach (TableEntity invoice in sampled)
        {
            if (!long.TryParse(invoice.RowKey, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long invoiceID)
                || invoice.RowKey != Invoice.BuildRowKey(invoiceID))
            {
                noncanonicalInvoiceKeys++;
                continue;
            }

            // The same legacy line partition may appear under another biller's parent.
            LegacyInvoiceItemInventory inventory = await ReadAsync(invoices, lines, invoiceID, cancellationToken);
            bool hasObservedVersion = invoice.ETag != ETag.All && !String.IsNullOrWhiteSpace(invoice.ETag.ToString());
            bool matchesPreparation = false;
            if (attribution != null && hasObservedVersion && inventory.ParentEvidence == LegacyInvoiceParentEvidence.SingleParentRequiresAttribution
                && inventory.NoncanonicalParentKeys == 0 && inventory.NoncanonicalLineKeys == 0)
                matchesPreparation = await attribution.MatchesCommittedPreparationAsync(biller, invoiceID, invoice.ETag,
                    inventory.LineRows, cancellationToken);
            NullableResponse<TableEntity> current = await invoices.GetEntityIfExistsAsync<TableEntity>(owner, invoice.RowKey,
                select: keys, cancellationToken: cancellationToken);
            if (!hasObservedVersion || !current.HasValue || current.Value is not { } parent || parent.ETag != invoice.ETag)
            {
                unverifiedParents++;
                continue;
            }
            if (matchesPreparation)
                matchingCommittedPreparations++;
            observed.Add(inventory);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(maximumInvoiceRows, sampled.Count, hasMore, noncanonicalInvoiceKeys, unverifiedParents,
            observed.Count(i => i.ParentEvidence == LegacyInvoiceParentEvidence.MissingParent),
            observed.Count(i => i.ParentEvidence == LegacyInvoiceParentEvidence.SingleParentRequiresAttribution),
            observed.Count(i => i.ParentEvidence == LegacyInvoiceParentEvidence.SharedParentKey),
            observed.Count(i => i.LineRows == 0), observed.Sum(i => i.LineRows),
            observed.Sum(i => i.NoncanonicalParentKeys), observed.Sum(i => i.NoncanonicalLineKeys))
        {
            MatchingCommittedPreparations = attribution != null ? matchingCommittedPreparations : null
        };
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
