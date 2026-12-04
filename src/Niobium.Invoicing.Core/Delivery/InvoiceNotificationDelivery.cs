namespace Niobium.Invoicing.Delivery;

/// <summary>Persisted evidence for the original frozen invoice notification.</summary>
public sealed record InvoiceNotificationDelivery
{
    internal const int ReceiptVersion = 1;
    internal const int SubmissionFailureVersion = 2;

    public int Version
    {
        get;
        private init;
    }
    [EntityKey(EntityKeyKind.PartitionKey)]
    public string Biller
    {
        get;
        private init;
    } = String.Empty;
    [EntityKey(EntityKeyKind.RowKey)]
    public string InvoiceID
    {
        get;
        private init;
    } = String.Empty;
    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get;
        init;
    }
    [EntityKey(EntityKeyKind.Timestamp)]
    public DateTimeOffset? Timestamp
    {
        get;
        init;
    }
    public string SubmissionID
    {
        get;
        private init;
    } = String.Empty;
    public string Provider
    {
        get;
        private init;
    } = String.Empty;
    public string ProviderMessageID
    {
        get;
        private init;
    } = String.Empty;
    public string? SubmittedEventID
    {
        get;
        init;
    }
    public DateTimeOffset? SubmittedAt
    {
        get;
        init;
    }
    public string? DeliveredEventID
    {
        get;
        init;
    }
    public DateTimeOffset? DeliveredAt
    {
        get;
        init;
    }
    public string? DelayEventID
    {
        get;
        init;
    }
    public DateTimeOffset? LastDelayedAt
    {
        get;
        init;
    }
    public string? FailureEventID
    {
        get;
        init;
    }
    public DateTimeOffset? LastFailureAt
    {
        get;
        init;
    }
    public int? LastFailureCode
    {
        get;
        init;
    }
    public string? SubmissionFailureEventID
    {
        get;
        private init;
    }
    public DateTimeOffset? SubmissionFailedAt
    {
        get;
        private init;
    }
    public int? SubmissionFailureCode
    {
        get;
        private init;
    }

    internal static StorageKey BuildKey(Guid biller, long invoice)
        => new(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoice));

    internal static InvoiceNotificationDelivery Create(StorageKey key, string submissionID,
        string provider = "", string providerMessageID = "")
        => new()
        {
            Version = ReceiptVersion,
            Biller = key.PartitionKey,
            InvoiceID = key.RowKey,
            SubmissionID = submissionID,
            Provider = provider,
            ProviderMessageID = providerMessageID,
        };

    internal InvoiceNotificationDelivery WithProvider(string provider, string providerMessageID) => this with
    {
        Provider = provider,
        ProviderMessageID = providerMessageID,
    };

    internal InvoiceNotificationDelivery WithSubmissionFailure(string eventID, DateTimeOffset at, InvoiceNotificationFailure kind) => this with
    {
        Version = SubmissionFailureVersion,
        SubmissionFailureEventID = eventID,
        SubmissionFailedAt = at.ToUniversalTime(),
        SubmissionFailureCode = (int)kind,
    };
}
