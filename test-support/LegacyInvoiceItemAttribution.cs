using Azure;
using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Testing;

internal sealed class LegacyInvoiceItemAttribution(IRepository<Invoice> invoices, IRepository<InvoiceItem> items,
    IRepository<InvoiceRevision> revisions, IRepository<InvoiceRevisionPart> parts)
{
    private const int MaximumLines = 256;
    private const int MaximumRevisions = 16;
    private const int MaximumRevisionParts = 32;

    internal async Task<bool> MatchesCommittedPreparationAsync(Guid biller, long invoiceID, ETag parentVersion,
        long lineRows, CancellationToken cancellationToken)
    {
        if (lineRows is < 1 or > MaximumLines)
            return false;
        try
        {
            return await MatchesReadablePreparationAsync(biller, invoiceID, parentVersion, lineRows, cancellationToken);
        }
        catch (RepositoryFailureException error) when (error.WriteOutcome == RepositoryWriteOutcome.NotApplicable
            && (error.InnerException is ArgumentException or FormatException or InvalidCastException or OverflowException))
        {
            // This read-only diagnostic may inspect the exact mapper failure
            // category, not provider status or row contents. Keep raw counts
            // unattributed; genuine availability/permission errors still propagate.
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            // The pinned adapter maps raw keys and scalar fields before returning a typed row.
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task<bool> MatchesReadablePreparationAsync(Guid biller, long invoiceID, ETag parentVersion,
        long lineRows, CancellationToken cancellationToken)
    {
        Invoice? invoice = await invoices.RetrieveAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceID),
            cancellationToken: cancellationToken);
        if (invoice == null || invoice.Biller != biller || invoice.GetID() != invoiceID || invoice.Tenant == Guid.Empty
            || invoice.ETag != parentVersion.ToString())
            return false;
        Guid? revisionID;
        try
        {
            if (invoice.GetItemLayout() != InvoiceItemLayout.Legacy)
                return false;
            revisionID = invoice.ReadLifecycle()?.HistoryRevision;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        if (!revisionID.HasValue)
            return false;
        InvoiceItem[] current = await items.GetAsync(InvoiceItem.BuildPartitionKey(invoiceID), cancellationToken: cancellationToken)
            .Take((int)lineRows + 1).ToArrayAsync(cancellationToken);
        if (current.Length != lineRows)
            return false;

        int remainingParts = MaximumRevisionParts;
        bool needsProposal = false;
        for (int index = 0; index < MaximumRevisions && revisionID.HasValue; index++)
        {
            StorageKey key = InvoiceRevision.Key(biller, revisionID.Value);
            InvoiceHistoryDomain domain = new(new(() => revisions), new(() => parts), []);
            domain.Initialize(key.PartitionKey, key.RowKey);
            InvoiceRevision? revision = await domain.TryGetEntityAsync(cancellationToken);
            if (revision == null || revision.ID != revisionID || revision.PartCount > remainingParts)
                return false;
            remainingParts -= revision.PartCount;
            InvoiceRevisionSnapshot snapshot;
            try
            {
                if (!revision.Describes(biller, invoice.Created))
                    return false;
                snapshot = await domain.ReadSnapshotAsync(cancellationToken);
            }
            catch (InvalidOperationException) { return false; }
            catch (ApplicationException error) when (error.ErrorCode == (int)InternalError.Conflict) { return false; }
            if (snapshot.Invoice.Tenant != invoice.Tenant
                || (index == 0 && !InvoiceRevision.MatchesInvoice(snapshot, invoice))
                || !InvoiceRevision.MatchesLines(snapshot.Lines, current))
                return false;
            InvoiceChange change = revision.ReadChange();
            if (needsProposal)
                return change.Kind == InvoiceChangeKind.PreparationStarted && snapshot.LineEvidence == InvoiceLineEvidence.Proposed
                    && IsBillerChange(change, biller);
            if (change.Kind == InvoiceChangeKind.ObservedBaseline || snapshot.LineEvidence != InvoiceLineEvidence.Verified)
                return false;
            if (change.Kind == InvoiceChangeKind.PreparationCompleted)
            {
                if (!IsBillerChange(change, biller))
                    return false;
                needsProposal = true;
            }
            revisionID = revision.Previous;
        }
        return false;
    }

    private static bool IsBillerChange(InvoiceChange change, Guid biller)
        => change.Authority == InvoiceChangeAuthority.AuthenticatedBiller
            && Guid.TryParse(change.Actor, out Guid actor) && actor == biller;
}
