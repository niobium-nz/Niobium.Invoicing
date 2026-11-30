using Niobium.Notification;

namespace Niobium.Invoicing.Delivery;

public sealed class InvoiceSubmissionFailureDomain(
    Lazy<IRepository<InvoiceSubmissionFailure>> repository,
    IEnumerable<IDomainEventHandler<IDomain<InvoiceSubmissionFailure>>> handlers)
    : GenericDomain<InvoiceSubmissionFailure>(repository, handlers)
{
    internal static (Guid Biller, long InvoiceID) VerifyReference(NotificationSubmissionFailureEvent failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (!Invoice.TryParseFullID(failure.NotificationID, out Guid biller, out long invoice)
            || biller != failure.Tenant || failure.Channel != Constants.InvoiceNotificationChannel
            || failure.OccurredAt == default || !Enum.IsDefined(failure.Kind)
            || !ValidId(failure.ID) || !ValidId(failure.SubmissionID))
            throw new ApplicationException(InternalError.BadRequest, "Invalid invoice notification submission failure.");
        return (biller, invoice);
    }

    internal async Task RecordAsync(NotificationSubmissionFailureEvent failure, StorageKey key, CancellationToken cancellationToken)
    {
        if (key.PartitionKey != PartitionKey || key.RowKey != RowKey)
            throw Conflict("The submission failure belongs to another invoice.");
        InvoiceNotificationFailure kind = failure.Kind switch
        {
            NotificationSubmissionFailureKind.TemplateMissing => InvoiceNotificationFailure.TemplateMissing,
            NotificationSubmissionFailureKind.ProviderRejected => InvoiceNotificationFailure.ProviderRejected,
            _ => throw Conflict("Unsupported invoice notification submission failure."),
        };
        InvoiceSubmissionFailure candidate = InvoiceSubmissionFailure.Create(key,
            failure.SubmissionID, failure.ID, failure.OccurredAt, kind);
        InvoiceSubmissionFailure? stored = await TryGetEntityAsync(cancellationToken);
        if (stored == null)
        {
            await SaveAsync([candidate], cancellationToken: cancellationToken);
            return;
        }
        VerifyStoredEvidence(stored);
        if (candidate != stored with
        {
            ETag = null
        })
            throw Conflict("The invoice already has different submission failure evidence.");
    }

    internal async Task<InvoiceLifecycleStatus> ProjectAsync(InvoiceLifecycleStatus status, CancellationToken cancellationToken)
    {
        InvoiceSubmissionFailure? stored = await TryGetEntityAsync(cancellationToken);
        if (stored == null)
            return status;
        VerifyStoredEvidence(stored);

        InvoiceNotificationProgress progress = status.Notification ?? new(null, null, null, null);
        if (progress.LastFailureAt >= stored.OccurredAt)
            return status;
        return status with
        {
            Notification = progress with
            {
                LastFailureAt = stored.OccurredAt,
                LastFailure = (InvoiceNotificationFailure)stored.FailureCode,
            },
        };
    }

    private void VerifyStoredEvidence(InvoiceSubmissionFailure evidence)
    {
        if (evidence.Version != InvoiceSubmissionFailure.CurrentVersion
            || evidence.Biller != PartitionKey || evidence.InvoiceID != RowKey
            || String.IsNullOrWhiteSpace(evidence.ETag) || evidence.ETag == "*"
            || !ValidId(evidence.SubmissionID) || !ValidId(evidence.EventID) || evidence.OccurredAt == default
            || evidence.FailureCode is not ((int)InvoiceNotificationFailure.TemplateMissing or (int)InvoiceNotificationFailure.ProviderRejected))
            throw Conflict("Invoice notification submission failure evidence is not supported.");
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 }
        && value == value.Trim() && !value.Any(Char.IsControl);

    private static ApplicationException Conflict(string message) => new(InternalError.Conflict, message);
}
