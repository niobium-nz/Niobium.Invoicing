using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Niobium.Invoicing;

public enum InvoicePreparationStage
{
    Draft = 0, Preparing = 1, Retryable = 2, Ready = 3, Frozen = 4
}
public enum InvoicePaymentHistory
{
    Unknown = 0, NoPayments = 1, PaymentOccurred = 2
}
public enum InvoiceDeliveryState
{
    Unknown = 0, NotRequested = 1, Delivering = 2, Delivered = 3, DeliveryProblem = 4
}
public enum InvoiceCancellationBlock
{
    None = 0, AlreadyCancelled = 1, PaymentOccurred = 2, PaymentHistoryUnknown = 3
}

public enum InvoiceItemLayout
{
    Legacy = 0, BillerScoped = 1
}

public sealed record InvoiceCancellation(Guid Operation, Guid Actor, string Reason, DateTimeOffset At);

public sealed record InvoiceSoftDeletion(Guid Operation, Guid Actor, string Reason, DateTimeOffset At)
{
    public bool IsValid() => Operation != Guid.Empty && Actor != Guid.Empty && At != default && At.Offset == TimeSpan.Zero
        && !String.IsNullOrWhiteSpace(Reason) && Reason.Length <= 500 && Reason == Reason.Trim();
}

public sealed record InvoicePaymentHistoryDecision(Guid Operation, Guid Actor, InvoicePaymentHistory Finding,
    string Reason, string Evidence, DateTimeOffset At);

// A stored data contract. Rich invoice domains choose transitions; the invoice
// model alone encodes this snapshot into its mapped scalar column.
public sealed record InvoiceLifecycleSnapshot
{
    public const int CurrentVersion = 7;
    private const int RecipientLinkChangeVersion = 6;
    private const int ManagedLinkVersion = 5;
    private const int SoftDeletionVersion = 4;
    private const int PaymentVersion = 3;
    private const int HistoryVersion = 2;
    private const int UnanchoredVersion = 1;
    [JsonInclude]
    public int Version
    {
        get; private init;
    }
    [JsonInclude] public string WriteID { get; private init; } = String.Empty;
    [JsonInclude]
    public Guid? HistoryRevision
    {
        get; private init;
    }
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoicePaymentPosition? Payments
    {
        get; private init;
    }
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceSoftDeletion? SoftDeletion
    {
        get; private init;
    }
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceRecipientLink? RecipientLink
    {
        get; private init;
    }
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceRecipientLinkChange? RecipientLinkChange
    {
        get; private init;
    }
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceRecipientLink? FrozenRecipientLink
    {
        get; private init;
    }
    public InvoicePreparationStage Preparation
    {
        get; init;
    }
    public InvoicePaymentHistory PaymentHistory
    {
        get; init;
    }
    public DateTimeOffset? PaymentObservedAt
    {
        get; init;
    }
    public IReadOnlyList<InvoicePaymentHistoryDecision> Reconciliations { get; init; } = [];
    public InvoiceCancellation? Cancellation
    {
        get; init;
    }
    public InvoiceDeliveryState Delivery
    {
        get; init;
    }
    public DateTimeOffset? NotificationRequestedAt
    {
        get; init;
    }
    public DateTimeOffset? QueuedAt
    {
        get; init;
    }
    public DateTimeOffset? ConfirmedDeliveredAt
    {
        get; init;
    }

    public static InvoiceLifecycleSnapshot Create(InvoicePreparationStage preparation)
        => new()
        {
            // A standalone lifecycle snapshot has no committed history reference.
            // The domain advances it only after recording immutable history.
            Version = UnanchoredVersion,
            Preparation = preparation
        };

    internal InvoiceLifecycleSnapshot CaptureWrite() => this with { WriteID = Guid.NewGuid().ToString("N") };
    internal InvoiceLifecycleSnapshot CaptureHistory(Guid revision)
        => revision == Guid.Empty ? throw new InvalidOperationException("A history revision is required.")
            : this with
            {
                Version = Version == UnanchoredVersion ? HistoryVersion : Version,
                HistoryRevision = revision
            };

    internal InvoiceLifecycleSnapshot CapturePayments(InvoicePaymentPosition position)
        => HasHistoryRevision() && ValidPaymentPosition(position)
            ? this with
            {
                Version = LinkVersion ?? (SoftDeletion != null ? SoftDeletionVersion : PaymentVersion),
                Payments = position
            }
            : throw new InvalidOperationException("Unsupported invoice payment position.");

    internal InvoiceLifecycleSnapshot CaptureSoftDeletion(InvoiceSoftDeletion deletion)
        => this with
        {
            Version = LinkVersion ?? SoftDeletionVersion,
            SoftDeletion = deletion
        };

    internal InvoiceLifecycleSnapshot CaptureRecipientLink(InvoiceRecipientLink link, InvoiceRecipientLinkChange? change = null)
        => this with
        {
            Version = FrozenRecipientLink != null ? CurrentVersion
                : change != null ? RecipientLinkChangeVersion : ManagedLinkVersion,
            RecipientLink = link,
            RecipientLinkChange = change
        };

    internal InvoiceLifecycleSnapshot CaptureFrozenRecipientLink(InvoiceRecipientLink link)
        => this with
        {
            Version = CurrentVersion,
            RecipientLink = link,
            FrozenRecipientLink = link
        };

    internal bool HasSupportedRepresentation()
    {
        if (LinkVersion != (Version >= ManagedLinkVersion ? Version : null))
            return false;

        return Version switch
        {
            UnanchoredVersion => HistoryRevision == null && Payments == null && SoftDeletion == null,
            HistoryVersion => HasHistoryRevision() && Payments == null && SoftDeletion == null,
            PaymentVersion => HasHistoryRevision() && ValidPaymentPosition(Payments) && SoftDeletion == null,
            SoftDeletionVersion => HasHistoryRevision() && SoftDeletion?.IsValid() == true && Preparation != InvoicePreparationStage.Preparing
                && (Payments == null || ValidPaymentPosition(Payments)),
            ManagedLinkVersion or RecipientLinkChangeVersion or CurrentVersion => HasHistoryRevision() && RecipientLink?.IsValid() == true
                && Preparation == InvoicePreparationStage.Frozen && ValidFrozenRecipientLink()
                && (SoftDeletion == null || SoftDeletion.IsValid()) && (Payments == null || ValidPaymentPosition(Payments)),
            _ => false
        };
    }

    internal bool LinkChangeBelongsTo(Guid biller)
        => RecipientLinkChange == null || (RecipientLink is { } link && RecipientLinkChange.Describes(biller,
            new(link.Generation, link.IssuedAt, link.ExpiresAt, link.RevokedAt)));

    private bool ValidFrozenRecipientLink()
    {
        if (FrozenRecipientLink is not { } frozen)
            return true;
        if (RecipientLink is not { } current || !frozen.IsValid() || frozen.RevokedAt != null)
            return false;
        if (RecipientLinkChange == null)
            return current == frozen;
        if (current.Generation != frozen.Generation)
            return true;
        InvoiceRecipientLink original = current with
        {
            RevokedAt = null
        };
        return original == frozen;
    }

    private int? LinkVersion => FrozenRecipientLink != null ? CurrentVersion
        : RecipientLinkChange != null ? RecipientLinkChangeVersion
        : RecipientLink != null ? ManagedLinkVersion : null;

    private bool HasHistoryRevision() => HistoryRevision.HasValue && HistoryRevision.Value != Guid.Empty;

    private static bool ValidPaymentPosition(InvoicePaymentPosition? position)
        => position != null && !String.IsNullOrWhiteSpace(position.Head) && position.Head.Length <= 160
            && position.Head == position.Head.Trim() && position.Sequence > 0 && position.Operation != Guid.Empty
            && !String.IsNullOrWhiteSpace(position.Index) && position.Index.Length <= 160 && position.Index == position.Index.Trim()
            && position.Currency is { Length: 3 } && position.Currency.All(c => c is >= 'A' and <= 'Z');
}

public partial class Invoice
{
    private const string LifecycleCheckpoint = "lifecycle-v1";
    private const string BillerScopedLifecycleCheckpoint = "lifecycle-biller-lines-v1";
    private const int MaximumLifecycleBytes = 32 * 1024;
    private static readonly JsonSerializerOptions LifecycleJson = new() { MaxDepth = 16 };

    // JsonIgnore preserves historical invoice JSON and v1 content fingerprints.
    // The Table mapper persists public scalar properties, including this private setter.
    [JsonIgnore]
    public string? LifecycleData
    {
        get; private set;
    }

    public InvoiceLifecycleSnapshot? ReadLifecycle()
    {
        bool billerScoped = IssuanceState == BillerScopedLifecycleCheckpoint;
        if (IssuanceState != LifecycleCheckpoint && !billerScoped)
        {
            if (LifecycleData != null)
                throw InvalidLifecycle();
            return null;
        }
        if (String.IsNullOrWhiteSpace(LifecycleData) || Encoding.UTF8.GetByteCount(LifecycleData) > MaximumLifecycleBytes)
            throw InvalidLifecycle();
        try
        {
            InvoiceLifecycleSnapshot? snapshot = JsonSerializer.Deserialize<InvoiceLifecycleSnapshot>(LifecycleData, LifecycleJson);
            if (snapshot == null || !snapshot.HasSupportedRepresentation()
                || (billerScoped && snapshot.HistoryRevision == null)
                || (snapshot.SoftDeletion is { } deletion && deletion.Actor != Biller)
                || (snapshot.RecipientLink != null && Token != null)
                || !snapshot.LinkChangeBelongsTo(Biller)
                || !Enum.IsDefined(snapshot.Preparation)
                || !Guid.TryParseExact(snapshot.WriteID, "N", out Guid write) || write == Guid.Empty)
                throw InvalidLifecycle();
            return snapshot;
        }
        catch (JsonException) { throw InvalidLifecycle(); }
    }

    public InvoicePreparationStage GetPreparationStage()
    {
        InvoiceLifecycleSnapshot? snapshot = ReadLifecycle();
        if (snapshot != null)
            return snapshot.Preparation;
        // Existing checkpoints remain readable. No old key, token or content is rewritten on read.
        return IssuanceState switch
        {
            null => InvoicePreparationStage.Draft,
            "preparing-v1" => InvoicePreparationStage.Preparing,
            "retryable-v1" => InvoicePreparationStage.Retryable,
            "ready-v1" => InvoicePreparationStage.Ready,
            "frozen-v1" => InvoicePreparationStage.Frozen,
            _ => throw InvalidLifecycle(),
        };
    }

    /// <summary>Returns the line layout selected by the persisted invoice checkpoint.</summary>
    public InvoiceItemLayout GetItemLayout()
    {
        _ = GetPreparationStage();
        return IssuanceState == BillerScopedLifecycleCheckpoint
            ? InvoiceItemLayout.BillerScoped : InvoiceItemLayout.Legacy;
    }

    /// <summary>Selects biller-scoped lines for a first preparation with a recorded history proposal.</summary>
    public void SelectInitialBillerScopedItems()
    {
        if (IssuanceState != LifecycleCheckpoint || !String.IsNullOrWhiteSpace(ETag) || Timestamp != null
            || String.IsNullOrWhiteSpace(IssuanceOperation)
            || ReadLifecycle() is not { Preparation: InvoicePreparationStage.Preparing, HistoryRevision: not null })
            throw InvalidLifecycle();
        IssuanceState = BillerScopedLifecycleCheckpoint;
    }

    public void StoreLifecycle(InvoiceLifecycleSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.HasSupportedRepresentation() || !Enum.IsDefined(snapshot.Preparation)
            || (snapshot.SoftDeletion is { } deletion && deletion.Actor != Biller)
            || (snapshot.RecipientLink != null && Token != null) || !snapshot.LinkChangeBelongsTo(Biller))
            throw InvalidLifecycle();
        InvoiceLifecycleSnapshot? current = ReadLifecycle();
        if ((current?.HistoryRevision != null && snapshot.HistoryRevision == null)
            || (current?.Payments != null && snapshot.Payments == null)
            || (current?.RecipientLink != null && snapshot.RecipientLink == null)
            || (current?.RecipientLinkChange != null && snapshot.RecipientLinkChange == null)
            || (current?.FrozenRecipientLink is { } frozen && snapshot.FrozenRecipientLink != frozen)
            || (current?.SoftDeletion is { } prior && snapshot.SoftDeletion != prior))
            throw InvalidLifecycle();
        string serialized = JsonSerializer.Serialize(snapshot.CaptureWrite(), LifecycleJson);
        if (Encoding.UTF8.GetByteCount(serialized) > MaximumLifecycleBytes)
            throw InvalidLifecycle();
        LifecycleData = serialized;
        // Prior workers reject this checkpoint before their replace-mode write can
        // erase the new lifecycle column. Never downgrade this row for rollback.
        if (IssuanceState != BillerScopedLifecycleCheckpoint)
            IssuanceState = LifecycleCheckpoint;
    }

    public void SetPreparationStage(InvoicePreparationStage stage)
    {
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? InvoiceLifecycleSnapshot.Create(GetPreparationStage());
        StoreLifecycle(snapshot with
        {
            Preparation = stage
        });
    }

    public void ReferenceHistory(Guid revision)
    {
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? InvoiceLifecycleSnapshot.Create(GetPreparationStage());
        StoreLifecycle(snapshot.CaptureHistory(revision));
    }

    public void ReferencePayments(InvoicePaymentPosition position)
    {
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? InvoiceLifecycleSnapshot.Create(GetPreparationStage());
        StoreLifecycle(snapshot.CapturePayments(position));
    }

    public void ReferenceSoftDeletion(InvoiceSoftDeletion deletion)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? throw InvalidLifecycle();
        StoreLifecycle(snapshot.CaptureSoftDeletion(deletion));
    }

    public void ReferenceRecipientLink(InvoiceRecipientLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? throw InvalidLifecycle();
        StoreLifecycle(snapshot.CaptureRecipientLink(link));
    }

    public void ReferenceFrozenRecipientLink(InvoiceRecipientLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? throw InvalidLifecycle();
        if (snapshot.RecipientLink != null)
            throw InvalidLifecycle();
        StoreLifecycle(snapshot.CaptureFrozenRecipientLink(link));
    }

    public void ReferenceRecipientLinkChange(InvoiceRecipientLink link, InvoiceRecipientLinkChange change)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(change);
        InvoiceLifecycleSnapshot snapshot = ReadLifecycle() ?? throw InvalidLifecycle();
        if (snapshot.RecipientLink?.Generation != change.ExpectedGeneration)
            throw InvalidLifecycle();
        StoreLifecycle(snapshot.CaptureRecipientLink(link, change));
    }

    private static InvalidOperationException InvalidLifecycle() => new("Unsupported invoice lifecycle representation.");
}

public sealed class SoftDeleteInvoiceRequest
{
    public Guid Operation
    {
        get; set;
    }
    public string Reason
    {
        get; set;
    } = String.Empty;
}

public sealed class CancelInvoiceRequest
{
    public Guid Operation
    {
        get; set;
    }
    public string Reason { get; set; } = String.Empty;
}

public sealed class ReconcileInvoicePaymentHistoryRequest
{
    public Guid Operation
    {
        get; set;
    }
    public InvoicePaymentHistory Finding
    {
        get; set;
    }
    public string Reason { get; set; } = String.Empty;
    public string Evidence { get; set; } = String.Empty;
}

public enum InvoiceNotificationFailure
{
    Bounced = 1, Failed = 2, Suppressed = 3, Complained = 4, TemplateMissing = 5, ProviderRejected = 6
}

public sealed record InvoiceNotificationProgress(DateTimeOffset? SubmittedAt, DateTimeOffset? LastDelayedAt,
    DateTimeOffset? LastFailureAt, InvoiceNotificationFailure? LastFailure);

public sealed record InvoiceLifecycleStatus(InvoicePreparationStage Preparation, InvoiceDeliveryState Delivery,
    InvoicePaymentHistory PaymentHistory, bool Cancelled, DateTimeOffset? CancelledAt,
    DateTimeOffset? QueuedAt, DateTimeOffset? ConfirmedDeliveredAt, InvoiceCancellationBlock CancellationBlock)
{
    public bool CanCancel => CancellationBlock == InvoiceCancellationBlock.None;

    /// <summary>Additional progress when Notification recorded authenticated delivery or failure evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceNotificationProgress? Notification
    {
        get;
        init;
    }
}
