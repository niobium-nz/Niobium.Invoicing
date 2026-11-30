namespace Niobium.Invoicing.Delivery;

/// <summary>Definitive submission evidence for the original frozen invoice notification.</summary>
public sealed record InvoiceSubmissionFailure
{
    internal const int CurrentVersion = 1;

    [EntityKey(EntityKeyKind.PartitionKey)]
    public string Biller { get; private init; } = String.Empty;

    [EntityKey(EntityKeyKind.RowKey)]
    public string InvoiceID { get; private init; } = String.Empty;

    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get; init;
    }

    public int Version
    {
        get; private init;
    }
    public string SubmissionID { get; private init; } = String.Empty;
    public string EventID { get; private init; } = String.Empty;
    public DateTimeOffset OccurredAt
    {
        get; private init;
    }
    public int FailureCode
    {
        get; private init;
    }

    internal static InvoiceSubmissionFailure Create(StorageKey key, string submissionID, string eventID,
        DateTimeOffset occurredAt, InvoiceNotificationFailure failure) => new()
        {
            Biller = key.PartitionKey,
            InvoiceID = key.RowKey,
            Version = CurrentVersion,
            SubmissionID = submissionID,
            EventID = eventID,
            OccurredAt = occurredAt.ToUniversalTime(),
            FailureCode = (int)failure,
        };
}
