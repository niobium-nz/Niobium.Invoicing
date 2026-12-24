using System.Text.Json;
using System.Text.Json.Serialization;

namespace Niobium.Invoicing.Drafts;

public sealed record InvoiceDraftItem(string Subject, string? Description, long UnitPriceCents, int Quantity);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceDraftContent(Guid BilleeId, IReadOnlyList<InvoiceDraftItem> Lines, DateTimeOffset? DueBy);

public sealed record SavedInvoiceDraft(Guid DraftId, DateTimeOffset CreatedAt, InvoiceDraftContent Content);

/// <summary>Stores a biller-owned draft independently of issued invoice identities and line partitions.</summary>
public sealed class InvoiceDraft
{
    private const int CurrentVersion = 1;
    private const int MaximumSerializedCharacters = 16 * 1024;
    private static readonly JsonSerializerOptions Codec = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };

    [EntityKey(EntityKeyKind.PartitionKey)]
    public Guid Biller
    {
        get;
        private init;
    }

    [EntityKey(EntityKeyKind.RowKey)]
    public Guid DraftId
    {
        get;
        private init;
    }

    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get;
        private init;
    }

    public Guid ManagementGroup
    {
        get;
        private init;
    }

    public Guid CreatedBy
    {
        get;
        private init;
    }

    public DateTimeOffset CreatedAt
    {
        get;
        private init;
    }

    public int Version
    {
        get;
        private init;
    }

    public string DraftData
    {
        get;
        private init;
    } = String.Empty;

    public static StorageKey Key(Guid biller, Guid draftId) => new(biller.ToString("D"), draftId.ToString("D"));

    internal static InvoiceDraft Capture(Guid biller, Guid group, Guid draftId, Guid actor,
        InvoiceDraftContent content, DateTimeOffset at)
    {
        string data = JsonSerializer.Serialize(LegacyInvoicePersistence.Draft.From(content), Codec);
        if (data.Length > MaximumSerializedCharacters)
            throw new ApplicationException(InternalError.BadRequest, "The draft exceeds the supported content size.");
        return new InvoiceDraft
        {
            Biller = biller,
            ManagementGroup = group,
            DraftId = draftId,
            CreatedBy = actor,
            CreatedAt = at,
            Version = CurrentVersion,
            DraftData = data,
        };
    }

    internal bool Matches(InvoiceDraft proposed) => Version == proposed.Version && DraftData == proposed.DraftData;

    internal SavedInvoiceDraft Read()
    {
        if (Version != CurrentVersion || String.IsNullOrEmpty(DraftData) || DraftData.Length > MaximumSerializedCharacters
            || CreatedAt == default || CreatedBy == Guid.Empty)
            throw InvalidDraft();
        try
        {
            LegacyInvoicePersistence.Draft persisted = JsonSerializer.Deserialize<LegacyInvoicePersistence.Draft>(DraftData, Codec)
                ?? throw InvalidDraft();
            if (persisted.CustomerId == Guid.Empty || persisted.Lines == null
                || persisted.Lines.Count is < 1 or > Niobium.Invoicing.Flows.InvoiceDraftPreviewFlow.MaximumLines
                || persisted.Lines.Any(line => line?.Subject == null))
                throw InvalidDraft();
            return new SavedInvoiceDraft(DraftId, CreatedAt, persisted.ToContent());
        }
        catch (JsonException)
        {
            throw InvalidDraft();
        }
    }

    private static ApplicationException InvalidDraft() =>
        new(InternalError.Conflict, "The stored draft representation is not supported.");
}
