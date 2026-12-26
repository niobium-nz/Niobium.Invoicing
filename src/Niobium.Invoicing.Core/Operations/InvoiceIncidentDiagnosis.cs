using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Operations;

/// <summary>Private exact owner target. Never a public workflow input or diagnostic result.</summary>
public sealed record InvoiceIncidentTarget(Guid Biller, Guid ManagementGroup, long? InvoiceId, Guid? OperationId);

public enum IncidentObservation
{
    Stable, NotFoundOrOutOfScope, ConcurrentChange, InvalidCheckpoint, ReservedWithoutParent, CompletedParentMissing
}

public enum IncidentLineEvidence
{
    Unchecked, SharedLegacyPartition, Verified, PartialOrMismatched, TooManyLines
}

public enum IncidentOperationEvidence
{
    None, Reserved, Completed
}

public enum IncidentDeliveryEvidence
{
    Unchecked, NotRequested, Unknown, QueueAcceptedWithoutReceipt, RequestedWithoutReceipt,
    ReceiptWithoutSubmissionOrDelivery, SubmittedNotDelivered, ConfirmedDelivered, DefiniteSubmissionFailure, ProviderDeliveryProblem, Unsupported
}

public enum IncidentNextAction
{
    None, RecheckReadOnly, InvestigateIntegrity, OriginalExactRequestRequired, HoldUntilWriterFenced, NotificationOwnerReview
}

/// <summary>
/// Sanitized classification, not write authority. No identifiers, counts, ETags, hashes,
/// amounts, dates, addresses, content, target URLs or tokens are returned.
/// </summary>
public sealed record InvoiceIncidentReport(IncidentObservation Observation,
    InvoicePreparationStage? Preparation, IncidentOperationEvidence Operation,
    IncidentLineEvidence Lines, IncidentDeliveryEvidence Delivery, IncidentNextAction NextAction);

/// <summary>
/// Bounded read-only diagnosis against the actual persisted invoice, selected line partition and
/// Notification receipt. The caller supplies trusted same-tier table-read authorization.
/// This service deliberately does not retry, submit, revoke, change or repair any record.
/// </summary>
public sealed class InvoiceIncidentDiagnosis(IRepository<Invoice> invoices, IRepository<InvoiceIssueOperation> operations,
    InvoiceItemStore items, IRepository<InvoiceNotificationDelivery> deliveries)
{
    private const int MaximumLines = 500;

    public async Task<InvoiceIncidentReport> InspectAsync(InvoiceIncidentTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Biller == Guid.Empty || target.ManagementGroup == Guid.Empty ||
            target.InvoiceId is <= 0 || target.OperationId == Guid.Empty ||
            (target.InvoiceId == null && target.OperationId == null))
            throw new ArgumentException("An exact invoice or issue operation and its owner context are required.", nameof(target));

        try
        {
            Guid? operationId = target.OperationId;
            InvoiceIssueOperation? operation = null;
            long? invoiceId = target.InvoiceId;
            if (operationId is Guid requestedOperation)
            {
                operation = await ReadOperationAsync(target.Biller, requestedOperation, cancellationToken);
                if (operation == null || !InOwnerScope(operation, target, requestedOperation))
                    return Unavailable();
                if (!ValidOperation(operation) || (invoiceId.HasValue && invoiceId != operation.InvoiceId))
                    return Invalid();
                invoiceId = operation.InvoiceId;
            }

            Invoice? parent = await ReadInvoiceAsync(target.Biller, invoiceId!.Value, cancellationToken);
            if (parent == null)
            {
                if (operation == null)
                    return Unavailable();
                bool operationStable = await OperationStableAsync(target.Biller, operationId!.Value, operation, cancellationToken);
                if (!operationStable)
                    return Changed();
                Invoice? appeared = await ReadInvoiceAsync(target.Biller, invoiceId.Value, cancellationToken);
                if (appeared != null)
                    return Changed();
                return new(operation.Completed ? IncidentObservation.CompletedParentMissing : IncidentObservation.ReservedWithoutParent,
                    null, OperationEvidence(operation), IncidentLineEvidence.Unchecked, IncidentDeliveryEvidence.Unchecked,
                    operation.Completed ? IncidentNextAction.InvestigateIntegrity : IncidentNextAction.OriginalExactRequestRequired);
            }

            if (parent.Biller != target.Biller || parent.Tenant != target.ManagementGroup || parent.GetID() != invoiceId)
                return Unavailable();
            if (!SafeVersion(parent.ETag))
                return Invalid();

            if (operationId == null && parent.McpIssueOperation != null)
            {
                if (!Guid.TryParseExact(parent.McpIssueOperation, "D", out Guid storedOperation) || storedOperation == Guid.Empty)
                    return Invalid();
                operationId = storedOperation;
                operation = await ReadOperationAsync(target.Biller, storedOperation, cancellationToken);
            }

            if (operationId is Guid exact &&
                (operation == null || !InOwnerScope(operation, target, exact) || !ValidOperation(operation) ||
                 operation.InvoiceId != invoiceId || !parent.OwnedByMcpOperation(target.Biller, target.ManagementGroup, invoiceId.Value, exact)))
                return Invalid();

            InvoiceLifecycleSnapshot lifecycle = InvoiceDomain.Lifecycle(parent);
            if ((lifecycle.Preparation == InvoicePreparationStage.Preparing &&
                (!Guid.TryParseExact(parent.IssuanceOperation, "N", out Guid writer) || writer == Guid.Empty ||
                 !InvoiceIssueOperation.IsReviewRevision(parent.IssuanceFingerprint))) ||
                (lifecycle.Preparation == InvoicePreparationStage.Retryable &&
                (parent.IssuanceOperation != null || !InvoiceIssueOperation.IsReviewRevision(parent.IssuanceFingerprint))))
                return Invalid();
            if (operation?.Completed == true && lifecycle.Preparation is not (InvoicePreparationStage.Ready or InvoicePreparationStage.Frozen))
                return Invalid();
            IncidentLineEvidence lineEvidence = await ReadLinesAsync(parent, cancellationToken);
            StorageKey deliveryKey = InvoiceNotificationDelivery.BuildKey(target.Biller, invoiceId.Value);
            InvoiceNotificationDelivery? receipt = await deliveries.RetrieveAsync(deliveryKey.PartitionKey, deliveryKey.RowKey,
                cancellationToken: cancellationToken);
            IncidentDeliveryEvidence deliveryEvidence = ClassifyDelivery(parent, lifecycle, receipt, deliveryKey);

            // These reads are not a cross-table transaction. Recheck immutable row versions after
            // dependent reads and never return a mixed observation as authority for recovery.
            if (operationId is Guid observed)
            {
                bool operationStable = await OperationStableAsync(target.Biller, observed, operation, cancellationToken);
                if (!operationStable)
                    return Changed();
            }
            InvoiceNotificationDelivery? receiptAfter = await deliveries.RetrieveAsync(deliveryKey.PartitionKey, deliveryKey.RowKey,
                cancellationToken: cancellationToken);
            Invoice? parentAfter = await ReadInvoiceAsync(target.Biller, invoiceId.Value, cancellationToken);
            if (!SameVersion(receipt?.ETag, receiptAfter?.ETag, receipt == null, receiptAfter == null) ||
                parentAfter == null || parentAfter.Biller != target.Biller || parentAfter.Tenant != target.ManagementGroup ||
                parentAfter.GetID() != invoiceId || !SameVersion(parent.ETag, parentAfter.ETag, false, false))
                return Changed();

            return new(IncidentObservation.Stable, lifecycle.Preparation, OperationEvidence(operation),
                lineEvidence, deliveryEvidence, Recommendation(lifecycle, operation, lineEvidence, deliveryEvidence));
        }
        catch (ApplicationException) { return Invalid(); }
        catch (InvalidOperationException) { return Invalid(); }
    }

    private Task<Invoice?> ReadInvoiceAsync(Guid biller, long invoiceId, CancellationToken cancellationToken)
        => invoices.RetrieveAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceId), cancellationToken: cancellationToken);

    private Task<InvoiceIssueOperation?> ReadOperationAsync(Guid biller, Guid operationId, CancellationToken cancellationToken)
    {
        StorageKey key = InvoiceIssueOperation.Key(biller, operationId);
        return operations.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
    }

    private async Task<bool> OperationStableAsync(Guid biller, Guid operationId, InvoiceIssueOperation? before,
        CancellationToken cancellationToken)
    {
        InvoiceIssueOperation? after = await ReadOperationAsync(biller, operationId, cancellationToken);
        return SameVersion(before?.ETag, after?.ETag, before == null, after == null);
    }

    private static bool InOwnerScope(InvoiceIssueOperation entry, InvoiceIncidentTarget target, Guid operationId)
        => entry.Biller == target.Biller && entry.ManagementGroup == target.ManagementGroup && entry.OperationId == operationId;

    private static bool ValidOperation(InvoiceIssueOperation entry)
    {
        if (entry.Actor == Guid.Empty || entry.InvoiceId <= 0 || entry.Attempt is < 0 or >= 64 ||
            !entry.SupportsLineEncoding() || !SafeVersion(entry.ETag) || !InvoiceIssueOperation.IsReviewRevision(entry.InputRevision))
            return false;
        if (entry.Completed)
            return entry.ReadReceipt().InvoiceId == entry.InvoiceId;
        _ = entry.ReadReviewedQuote();
        return true;
    }

    private async Task<IncidentLineEvidence> ReadLinesAsync(Invoice parent, CancellationToken cancellationToken)
    {
        // Legacy lines have invoice-only partition keys, so a second biller's lines could be
        // present; do not inspect them or infer that this owner's content is complete.
        if (InvoiceItemStore.GetLayout(parent) != InvoiceItemLayout.BillerScoped)
            return IncidentLineEvidence.SharedLegacyPartition;
        InvoiceItem[] lines = await items.ReadAsync(parent, cancellationToken).Take(MaximumLines + 1)
            .ToArrayAsync(cancellationToken);
        if (lines.Length > MaximumLines)
            return IncidentLineEvidence.TooManyLines;
        if (lines.Any(line => line.GetInvoiceID() != parent.GetID()) ||
            lines.Select(line => line.ID).Distinct().Count() != lines.Length ||
            !parent.MatchesIssuanceFingerprint(InvoiceContent.Fingerprint(parent, lines)))
            return IncidentLineEvidence.PartialOrMismatched;
        return IncidentLineEvidence.Verified;
    }

    private static IncidentDeliveryEvidence ClassifyDelivery(Invoice parent, InvoiceLifecycleSnapshot lifecycle,
        InvoiceNotificationDelivery? receipt, StorageKey key)
    {
        if (receipt != null)
        {
            InvoiceNotificationDeliveryDomain.VerifyStoredEvidence(receipt, key.PartitionKey, key.RowKey);
            if (!InvoiceDomain.HasFrozenNotificationContext(parent))
                return IncidentDeliveryEvidence.Unsupported;
            if (receipt.DeliveredAt != null)
                return IncidentDeliveryEvidence.ConfirmedDelivered;
            if (receipt.SubmittedAt != null)
                return receipt.LastFailureAt != null ? IncidentDeliveryEvidence.ProviderDeliveryProblem : IncidentDeliveryEvidence.SubmittedNotDelivered;
            if (receipt.SubmissionFailedAt != null)
                return IncidentDeliveryEvidence.DefiniteSubmissionFailure;
            if (receipt.LastFailureAt != null)
                return IncidentDeliveryEvidence.ProviderDeliveryProblem;
            return IncidentDeliveryEvidence.ReceiptWithoutSubmissionOrDelivery;
        }
        // The historical Delivered value is only evidence of enqueue completion.
        if (parent.Delivered != null || lifecycle.QueuedAt != null)
            return IncidentDeliveryEvidence.QueueAcceptedWithoutReceipt;
        if (lifecycle.NotificationRequestedAt != null || lifecycle.ConfirmedDeliveredAt != null || InvoiceDomain.HasFrozenNotificationContext(parent))
            return IncidentDeliveryEvidence.RequestedWithoutReceipt;
        return lifecycle.Delivery == InvoiceDeliveryState.NotRequested
            ? IncidentDeliveryEvidence.NotRequested : IncidentDeliveryEvidence.Unknown;
    }

    private static IncidentNextAction Recommendation(InvoiceLifecycleSnapshot lifecycle, InvoiceIssueOperation? operation,
        IncidentLineEvidence lines, IncidentDeliveryEvidence delivery)
    {
        if (delivery == IncidentDeliveryEvidence.Unsupported || lines == IncidentLineEvidence.TooManyLines)
            return IncidentNextAction.InvestigateIntegrity;
        if (lifecycle.Cancellation != null || lifecycle.SoftDeletion != null)
            return IncidentNextAction.None;
        if (lifecycle.Preparation == InvoicePreparationStage.Preparing)
            return IncidentNextAction.HoldUntilWriterFenced;
        if (lifecycle.Preparation == InvoicePreparationStage.Retryable)
            return IncidentNextAction.OriginalExactRequestRequired;
        if (lines == IncidentLineEvidence.SharedLegacyPartition ||
            (lifecycle.Preparation is InvoicePreparationStage.Ready or InvoicePreparationStage.Frozen &&
            lines != IncidentLineEvidence.Verified))
            return IncidentNextAction.InvestigateIntegrity;
        if (delivery is IncidentDeliveryEvidence.QueueAcceptedWithoutReceipt or IncidentDeliveryEvidence.RequestedWithoutReceipt
            or IncidentDeliveryEvidence.ReceiptWithoutSubmissionOrDelivery or IncidentDeliveryEvidence.SubmittedNotDelivered or IncidentDeliveryEvidence.DefiniteSubmissionFailure
            or IncidentDeliveryEvidence.ProviderDeliveryProblem)
            return IncidentNextAction.NotificationOwnerReview;
        if (operation is { Completed: false })
            return IncidentNextAction.OriginalExactRequestRequired;
        return IncidentNextAction.None;
    }

    private static IncidentOperationEvidence OperationEvidence(InvoiceIssueOperation? operation)
        => operation == null ? IncidentOperationEvidence.None : operation.Completed
            ? IncidentOperationEvidence.Completed : IncidentOperationEvidence.Reserved;

    private static bool SafeVersion(string? value) => !String.IsNullOrWhiteSpace(value) && value != "*";
    private static bool SameVersion(string? before, string? after, bool beforeMissing, bool afterMissing)
        => beforeMissing && afterMissing || !beforeMissing && !afterMissing && SafeVersion(before) && before == after;

    private static InvoiceIncidentReport Unavailable() => Empty(IncidentObservation.NotFoundOrOutOfScope, IncidentNextAction.None);
    private static InvoiceIncidentReport Invalid() => Empty(IncidentObservation.InvalidCheckpoint, IncidentNextAction.InvestigateIntegrity);
    private static InvoiceIncidentReport Changed() => Empty(IncidentObservation.ConcurrentChange, IncidentNextAction.RecheckReadOnly);
    private static InvoiceIncidentReport Empty(IncidentObservation observation, IncidentNextAction action)
        => new(observation, null, IncidentOperationEvidence.None, IncidentLineEvidence.Unchecked, IncidentDeliveryEvidence.Unchecked, action);
}

