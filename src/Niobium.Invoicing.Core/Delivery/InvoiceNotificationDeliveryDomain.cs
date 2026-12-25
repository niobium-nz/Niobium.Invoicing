using Niobium.Notification;

namespace Niobium.Invoicing.Delivery;

/// <summary>Correlates delivery facts and projects progress without writing the invoice.</summary>
public sealed class InvoiceNotificationDeliveryDomain(
    Lazy<IRepository<InvoiceNotificationDelivery>> repository,
    IEnumerable<IDomainEventHandler<IDomain<InvoiceNotificationDelivery>>> handlers)
    : GenericDomain<InvoiceNotificationDelivery>(repository, handlers)
{
    internal static (Guid Biller, long InvoiceID) VerifyReference(NotificationDeliveryEvent receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!Invoice.TryParseFullID(receipt.NotificationID, out Guid biller, out long invoice)
            || biller != receipt.Tenant || receipt.Channel != Constants.InvoiceNotificationChannel
            || !Enum.IsDefined(receipt.Kind) || receipt.OccurredAt == default
            || !ValidValue(receipt.ID, 128) || !ValidValue(receipt.SubmissionID, 128)
            || !ValidValue(receipt.Provider, 50) || !ValidValue(receipt.ProviderEventID, 128)
            || !ValidValue(receipt.ProviderMessageID, 128))
            throw new ApplicationException(InternalError.BadRequest, "Invalid invoice notification receipt.");
        return (biller, invoice);
    }

    internal async Task RecordAsync(NotificationDeliveryEvent receipt, Guid biller, long invoice,
        CancellationToken cancellationToken)
    {
        StorageKey key = InvoiceNotificationDelivery.BuildKey(biller, invoice);
        InvoiceNotificationDelivery? existing = await LoadEvidenceAsync(key, receipt.SubmissionID, cancellationToken);
        if (existing?.Provider is { Length: > 0 } provider
            && (provider != receipt.Provider || existing.ProviderMessageID != receipt.ProviderMessageID))
            throw Conflict("The receipt belongs to another provider message.");

        InvoiceNotificationDelivery current = existing ?? InvoiceNotificationDelivery.Create(key,
            receipt.SubmissionID, receipt.Provider, receipt.ProviderMessageID);
        InvoiceNotificationDelivery next = Observe(current, receipt).WithProvider(receipt.Provider, receipt.ProviderMessageID);
        if (next != current)
            await SaveAsync([next], cancellationToken: cancellationToken);
    }

    internal static (Guid Biller, long InvoiceID) VerifyReference(NotificationSubmissionFailureEvent failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (!Invoice.TryParseFullID(failure.NotificationID, out Guid biller, out long invoice)
            || biller != failure.Tenant || failure.Channel != Constants.InvoiceNotificationChannel
            || failure.OccurredAt == default || !Enum.IsDefined(failure.Kind)
            || !ValidValue(failure.ID, 128) || !ValidValue(failure.SubmissionID, 128))
            throw new ApplicationException(InternalError.BadRequest, "Invalid invoice notification submission failure.");
        return (biller, invoice);
    }

    internal async Task RecordFailureAsync(NotificationSubmissionFailureEvent failure, StorageKey key,
        CancellationToken cancellationToken)
    {
        InvoiceNotificationFailure kind = failure.Kind switch
        {
            NotificationSubmissionFailureKind.TemplateMissing => InvoiceNotificationFailure.TemplateMissing,
            NotificationSubmissionFailureKind.ProviderRejected => InvoiceNotificationFailure.ProviderRejected,
            _ => throw Conflict("Unsupported invoice notification submission failure."),
        };
        InvoiceNotificationDelivery? existing = await LoadEvidenceAsync(key, failure.SubmissionID, cancellationToken);
        InvoiceNotificationDelivery current = existing ?? InvoiceNotificationDelivery.Create(key, failure.SubmissionID);
        InvoiceNotificationDelivery next = current.WithSubmissionFailure(failure.ID, failure.OccurredAt, kind);
        if (next == current)
            return;
        if (current.SubmissionFailureEventID != null)
            throw Conflict("The invoice already has different submission failure evidence.");
        await SaveAsync([next], cancellationToken: cancellationToken);
    }

    private async Task<InvoiceNotificationDelivery?> LoadEvidenceAsync(StorageKey key, string submissionID, CancellationToken cancellationToken)
    {
        if (key.PartitionKey != PartitionKey || key.RowKey != RowKey)
            throw Conflict("The notification evidence belongs to another invoice.");
        InvoiceNotificationDelivery? existing = await TryGetEntityAsync(cancellationToken);
        if (existing != null)
        {
            VerifyStoredEvidence(existing);
            if (existing.SubmissionID != submissionID)
                throw Conflict("The evidence belongs to another notification submission.");
        }
        return existing;
    }

    internal async Task<InvoiceLifecycleStatus> ProjectAsync(InvoiceLifecycleStatus status, CancellationToken cancellationToken)
    {
        InvoiceNotificationDelivery? evidence = await TryGetEntityAsync(cancellationToken);
        if (evidence == null)
            return status;

        VerifyStoredEvidence(evidence);
        DateTimeOffset? delivered = status.ConfirmedDeliveredAt;
        if (evidence.DeliveredAt is DateTimeOffset observed && (delivered == null || observed < delivered))
            delivered = observed;

        InvoiceDeliveryState delivery = delivered.HasValue ? InvoiceDeliveryState.Delivered
            : evidence.SubmittedAt.HasValue ? InvoiceDeliveryState.Delivering : status.Delivery;
        bool useSubmissionFailure = evidence.SubmissionFailedAt is DateTimeOffset failedAt
            && (evidence.LastFailureAt is not DateTimeOffset receiptFailure || failedAt > receiptFailure);
        return status with
        {
            Delivery = delivery,
            ConfirmedDeliveredAt = delivered,
            Notification = new(evidence.SubmittedAt, evidence.LastDelayedAt,
                useSubmissionFailure ? evidence.SubmissionFailedAt : evidence.LastFailureAt,
                (InvoiceNotificationFailure?)(useSubmissionFailure ? evidence.SubmissionFailureCode : evidence.LastFailureCode)),
        };
    }

    private static InvoiceNotificationDelivery Observe(InvoiceNotificationDelivery current, NotificationDeliveryEvent receipt)
    {
        DateTimeOffset at = receipt.OccurredAt.ToUniversalTime();
        string id = receipt.ID;
        switch (receipt.Kind)
        {
            case NotificationDeliveryKind.Submitted:
                if (!Earlier(at, current.SubmittedAt, id, current.SubmittedEventID))
                    return current;
                return current with
                {
                    SubmittedEventID = id,
                    SubmittedAt = at,
                };
            case NotificationDeliveryKind.Delivered:
                if (!Earlier(at, current.DeliveredAt, id, current.DeliveredEventID))
                    return current;
                return current with
                {
                    DeliveredEventID = id,
                    DeliveredAt = at,
                };
            case NotificationDeliveryKind.Delayed:
                if (!Later(at, current.LastDelayedAt, id, current.DelayEventID))
                    return current;
                return current with
                {
                    DelayEventID = id,
                    LastDelayedAt = at,
                };
            default:
                InvoiceNotificationFailure failure = Failure(receipt.Kind);
                if (!Later(at, current.LastFailureAt, id, current.FailureEventID))
                    return current;
                return current with
                {
                    FailureEventID = id,
                    LastFailureAt = at,
                    LastFailureCode = (int)failure,
                };
        }
    }

    private static InvoiceNotificationFailure Failure(NotificationDeliveryKind kind) => kind switch
    {
        NotificationDeliveryKind.Bounced => InvoiceNotificationFailure.Bounced,
        NotificationDeliveryKind.Failed => InvoiceNotificationFailure.Failed,
        NotificationDeliveryKind.Suppressed => InvoiceNotificationFailure.Suppressed,
        NotificationDeliveryKind.Complained => InvoiceNotificationFailure.Complained,
        _ => throw Conflict("Unsupported notification delivery event."),
    };

    private void VerifyStoredEvidence(InvoiceNotificationDelivery evidence)
        => VerifyStoredEvidence(evidence, PartitionKey, RowKey);

    internal static void VerifyStoredEvidence(InvoiceNotificationDelivery evidence, string? partitionKey, string? rowKey)
    {
        bool validSubmissionFailure = evidence.Version switch
        {
            InvoiceNotificationDelivery.ReceiptVersion => evidence.SubmissionFailureEventID == null
                && evidence.SubmissionFailedAt == null && evidence.SubmissionFailureCode == null,
            InvoiceNotificationDelivery.SubmissionFailureVersion => evidence.SubmissionFailedAt.HasValue
                && ValidObservation(evidence.SubmissionFailedAt, evidence.SubmissionFailureEventID)
                && evidence.SubmissionFailureCode is (int)InvoiceNotificationFailure.TemplateMissing or (int)InvoiceNotificationFailure.ProviderRejected,
            _ => false,
        };
        bool knownProvider = ValidValue(evidence.Provider, 50) && ValidValue(evidence.ProviderMessageID, 128);
        bool submissionOnly = evidence.Version == InvoiceNotificationDelivery.SubmissionFailureVersion
            && String.IsNullOrEmpty(evidence.Provider) && String.IsNullOrEmpty(evidence.ProviderMessageID)
            && evidence.SubmittedAt == null && evidence.DeliveredAt == null
            && evidence.LastDelayedAt == null && evidence.LastFailureAt == null;

        if (String.IsNullOrWhiteSpace(partitionKey) || String.IsNullOrWhiteSpace(rowKey)
            || evidence.Biller != partitionKey || evidence.InvoiceID != rowKey
            || String.IsNullOrWhiteSpace(evidence.ETag) || evidence.ETag == "*"
            || !ValidValue(evidence.SubmissionID, 128) || !(knownProvider || submissionOnly)
            || !validSubmissionFailure
            || !ValidObservation(evidence.SubmittedAt, evidence.SubmittedEventID)
            || !ValidObservation(evidence.DeliveredAt, evidence.DeliveredEventID)
            || !ValidObservation(evidence.LastDelayedAt, evidence.DelayEventID)
            || !ValidObservation(evidence.LastFailureAt, evidence.FailureEventID)
            || (evidence.LastFailureAt == null) != (evidence.LastFailureCode == null)
            || (evidence.LastFailureCode is int code && (code < (int)InvoiceNotificationFailure.Bounced
                || code > (int)InvoiceNotificationFailure.Complained)))
            throw Conflict("Invoice notification evidence is not supported.");
    }

    private static bool ValidObservation(DateTimeOffset? at, string? id)
        => at == null ? id == null : at != default(DateTimeOffset) && ValidValue(id, 128);

    private static bool ValidValue(string? value, int max)
        => value is { Length: > 0 } && value.Length <= max && value == value.Trim() && !value.Any(Char.IsControl);

    private static bool Earlier(DateTimeOffset at, DateTimeOffset? storedAt, string id, string? storedID)
        => storedAt == null || at < storedAt
            || (at == storedAt && StringComparer.Ordinal.Compare(id, storedID) < 0);

    private static bool Later(DateTimeOffset at, DateTimeOffset? storedAt, string id, string? storedID)
        => storedAt == null || at > storedAt
            || (at == storedAt && StringComparer.Ordinal.Compare(id, storedID) > 0);

    private static ApplicationException Conflict(string message) => new(InternalError.Conflict, message);
}
