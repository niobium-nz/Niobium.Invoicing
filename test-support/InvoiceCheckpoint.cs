using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Testing;

// This independent verifier deliberately does not call the candidate's model codec.
// It validates reviewed preparation and item-layout checkpoints and lifecycle schemas 1 through 7.
internal enum PreparationCheckpoint
{
    Draft = 0, Preparing = 1, Retryable = 2, Ready = 3, Frozen = 4
}

internal static class InvoiceCheckpoint
{
    private const string LifecycleColumn = "LifecycleData";
    private const string LifecycleCheckpoint = "lifecycle-v1";
    internal const string BillerScopedCheckpoint = "lifecycle-biller-lines-v1";

    private static bool HasLifecycle(TableEntity invoice)
        => invoice.GetString(nameof(Invoice.IssuanceState)) is LifecycleCheckpoint or BillerScopedCheckpoint;

    internal static bool HasBillerScopedItems(TableEntity invoice)
    {
        if (invoice.GetString(nameof(Invoice.IssuanceState)) != BillerScopedCheckpoint)
            return false;
        _ = ReadLifecycle(invoice);
        return true;
    }

    internal static void SelectBillerScopedFixtureItems(TableEntity invoice)
    {
        if (invoice.GetString(nameof(Invoice.IssuanceState)) != LifecycleCheckpoint
            || !ReadHistoryReference(invoice).HasValue || ReadActive(invoice) != PreparationCheckpoint.Ready)
            throw Invalid();
        invoice[nameof(Invoice.IssuanceState)] = BillerScopedCheckpoint;
    }

    // Read-only DTO materialization follows independent representation validation;
    // never invoke a candidate model's codec or use this DTO to rewrite storage.
    internal static InvoiceLifecycleSnapshot ReadEvidence(TableEntity invoice)
        => JsonSerializer.Deserialize<InvoiceLifecycleSnapshot>(ReadLifecycle(invoice).ToJsonString()) ?? throw Invalid();

    internal static PreparationCheckpoint ReadActive(TableEntity invoice) => ReadPreparation(invoice, true);

    internal static Guid? ReadHistoryReference(TableEntity invoice) => ReadHistoryReference(invoice, out _);

    internal static Guid? ReadHistoryReference(TableEntity invoice, out bool softDeleted)
        => ReadHistoryReference(invoice, out softDeleted, out _);

    internal static Guid? ReadHistoryReference(TableEntity invoice, out bool softDeleted, out int lifecycleVersion)
    {
        softDeleted = false;
        lifecycleVersion = 0;
        if (!HasLifecycle(invoice))
        {
            _ = ReadPreparation(invoice, false);
            return null;
        }
        JsonObject lifecycle = ReadLifecycle(invoice);
        lifecycleVersion = lifecycle["Version"]!.GetValue<int>();
        softDeleted = lifecycle["SoftDeletion"] != null;
        return lifecycleVersion >= 2
            ? Guid.ParseExact(lifecycle["HistoryRevision"]!.GetValue<string>(), "D") : null;
    }

    internal sealed record PaymentPosition(string Head, long Sequence, Guid Operation, string Currency,
        long OpeningSettledCents, long SettledCents, string Index);

    internal static PaymentPosition? ReadPaymentPosition(TableEntity invoice)
    {
        _ = ReadHistoryReference(invoice);
        if (!HasLifecycle(invoice))
            return null;
        JsonObject lifecycle = ReadLifecycle(invoice);
        return lifecycle["Payments"] != null ? ReadPaymentPosition(invoice, lifecycle) : null;
    }

    private static PaymentPosition ReadPaymentPosition(TableEntity invoice, JsonObject lifecycle)
    {
        if (lifecycle["Payments"] is not JsonObject payments || lifecycle["PaymentHistory"]?.GetValue<int>() != 2
            || lifecycle["PaymentObservedAt"] is not JsonValue observed || !observed.TryGetValue<DateTimeOffset>(out DateTimeOffset at)
            || at == default || payments["Head"] is not JsonValue headValue || !headValue.TryGetValue<string>(out string? head)
            || !InvoicePaymentFixture.ValidID(head)
            || payments["Index"] is not JsonValue indexValue || !indexValue.TryGetValue<string>(out string? index)
            || !InvoicePaymentFixture.ValidID(index)
            || payments["Sequence"] is not JsonValue sequenceValue || !sequenceValue.TryGetValue<long>(out long sequence) || sequence <= 0
            || !Guid.TryParseExact(payments["Operation"]?.GetValue<string>(), "D", out Guid operation) || operation == Guid.Empty
            || payments["Currency"] is not JsonValue currencyValue || !currencyValue.TryGetValue<string>(out string? currency)
            || currency is not ("NZD" or "AUD") || currency != invoice.GetString(nameof(Invoice.GrandTotalCurrency))
            || payments["OpeningSettledCents"] is not JsonValue openingValue || !openingValue.TryGetValue<long>(out long opening)
            || opening < 0 || opening != invoice.GetInt64(nameof(Invoice.SettledCents))
            || payments["SettledCents"] is not JsonValue settledValue || !settledValue.TryGetValue<long>(out long settled) || settled < opening)
            throw Invalid();
        return new(head!, sequence, operation, currency!, opening, settled, index!);
    }

    private static PreparationCheckpoint ReadPreparation(TableEntity invoice, bool requireActive)
    {
        string? checkpoint = invoice.GetString(nameof(Invoice.IssuanceState));
        if (checkpoint is LifecycleCheckpoint or BillerScopedCheckpoint)
        {
            JsonObject lifecycle = ReadLifecycle(invoice);
            if (requireActive && (lifecycle["Cancellation"] != null || lifecycle["SoftDeletion"] != null))
                throw Invalid();
            return (PreparationCheckpoint)lifecycle["Preparation"]!.GetValue<int>();
        }
        if (invoice.ContainsKey(LifecycleColumn))
            throw Invalid();
        return checkpoint switch
        {
            null => PreparationCheckpoint.Draft,
            "preparing-v1" => PreparationCheckpoint.Preparing,
            "retryable-v1" => PreparationCheckpoint.Retryable,
            "ready-v1" => PreparationCheckpoint.Ready,
            "frozen-v1" => PreparationCheckpoint.Frozen,
            _ => throw Invalid(),
        };
    }

    // Only unanchored synthetic legacy fixtures can be arranged without a history
    // transition. Never alter a schema-2 row or detach its committed revision.
    internal static void FreezeOwnedFixture(TableEntity invoice, string token)
    {
        Guid? history = ReadHistoryReference(invoice);
        if (history.HasValue || ReadActive(invoice) != PreparationCheckpoint.Ready || String.IsNullOrWhiteSpace(token))
            throw Invalid();
        if (invoice.GetString(nameof(Invoice.IssuanceState)) == LifecycleCheckpoint)
        {
            JsonObject lifecycle = ReadLifecycle(invoice);
            lifecycle["Preparation"] = (int)PreparationCheckpoint.Frozen;
            lifecycle["WriteID"] = Guid.NewGuid().ToString("N");
            invoice[LifecycleColumn] = lifecycle.ToJsonString();
        }
        else
            invoice[nameof(Invoice.IssuanceState)] = "frozen-v1";
        invoice[nameof(Invoice.Token)] = token;
    }

    private static JsonObject ReadLifecycle(TableEntity invoice)
    {
        if (!HasLifecycle(invoice))
            throw Invalid();
        string? raw = invoice.GetString(LifecycleColumn);
        if (String.IsNullOrWhiteSpace(raw) || Encoding.UTF8.GetByteCount(raw) > 32 * 1024)
            throw Invalid();
        try
        {
            JsonObject? lifecycle = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as JsonObject;
            if (lifecycle == null || lifecycle["Version"] is not JsonValue schema || !schema.TryGetValue<int>(out int version)
                || version is < 1 or > 7
                || lifecycle["Preparation"] is not JsonValue stage || !stage.TryGetValue<int>(out int preparation)
                || !Enum.IsDefined((PreparationCheckpoint)preparation)
                || !Guid.TryParseExact(lifecycle["WriteID"]?.GetValue<string>(), "N", out Guid write) || write == Guid.Empty)
                throw Invalid();
            if (version == 1 && (lifecycle["HistoryRevision"] != null
                || invoice.GetString(nameof(Invoice.IssuanceState)) == BillerScopedCheckpoint))
                throw Invalid();
            if (version >= 2 && (!Guid.TryParseExact(lifecycle["HistoryRevision"]?.GetValue<string>(), "D", out Guid revision)
                || revision == Guid.Empty))
                throw Invalid();
            if (version < 3 && lifecycle["Payments"] != null)
                throw Invalid();
            if (version == 3 || lifecycle["Payments"] != null)
                _ = ReadPaymentPosition(invoice, lifecycle);
            if (version == 4 || lifecycle["SoftDeletion"] != null)
            {
                if (version < 4 || preparation == (int)PreparationCheckpoint.Preparing
                    || !ValidSoftDeletion(invoice, lifecycle["SoftDeletion"]))
                    throw Invalid();
            }
            if (version >= 5)
            {
                if (preparation != (int)PreparationCheckpoint.Frozen || invoice.ContainsKey(nameof(Invoice.Token))
                    || !ValidRecipientLink(lifecycle["RecipientLink"]))
                    throw Invalid();
            }
            else if (lifecycle["RecipientLink"] != null)
                throw Invalid();
            JsonNode? change = lifecycle["RecipientLinkChange"];
            JsonNode? frozenLink = lifecycle["FrozenRecipientLink"];
            if (version >= 6)
            {
                JsonObject current = lifecycle["RecipientLink"]!.AsObject();
                if ((version == 6 && (change == null || frozenLink != null))
                    || (version == 7 && !ValidFrozenRecipientLink(current, frozenLink, change != null))
                    || (change != null && !ValidRecipientLinkChange(invoice, current, change)))
                    throw Invalid();
            }
            else if (change != null || frozenLink != null)
                throw Invalid();
            return lifecycle;
        }
        catch (JsonException) { throw Invalid(); }
        catch (InvalidOperationException) { throw Invalid(); }
        catch (FormatException) { throw Invalid(); }
    }

    private static bool ValidRecipientLink(JsonNode? value)
        => value is JsonObject link
            && Guid.TryParseExact(link["Generation"]?.GetValue<string>(), "D", out Guid generation) && generation != Guid.Empty
            && link["KeyVersion"] is JsonValue key && key.TryGetValue<int>(out int version) && version > 0
            && link["TokenDigest"] is JsonValue hash && hash.TryGetValue<string>(out string? digest)
            && digest is { Length: 64 } && digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            && ReadUtc(link["IssuedAt"], out DateTimeOffset issued) && issued != default
            && ReadUtc(link["ExpiresAt"], out DateTimeOffset expires) && expires > issued
            && (link["RevokedAt"] == null || (ReadUtc(link["RevokedAt"], out DateTimeOffset revoked) && revoked >= issued));

    private static bool ValidFrozenRecipientLink(JsonObject current, JsonNode? frozenValue, bool hasChange)
    {
        if (frozenValue is not JsonObject frozen || !ValidRecipientLink(frozen) || frozen["RevokedAt"] != null)
            return false;
        if (!hasChange)
            return JsonNode.DeepEquals(current, frozen);
        if (frozen["Generation"]!.GetValue<string>() != current["Generation"]!.GetValue<string>())
            return true;

        JsonObject original = frozen.DeepClone().AsObject();
        JsonObject active = current.DeepClone().AsObject();
        original["RevokedAt"] = null;
        active["RevokedAt"] = null;
        return JsonNode.DeepEquals(original, active);
    }

    private static bool ValidRecipientLinkChange(TableEntity invoice, JsonObject link, JsonNode? value)
    {
        if (value is not JsonObject change
            || !Guid.TryParseExact(change["Operation"]?.GetValue<string>(), "D", out Guid operation) || operation == Guid.Empty
            || !Guid.TryParseExact(change["ExpectedGeneration"]?.GetValue<string>(), "D", out Guid expected) || expected == Guid.Empty
            || change["Actor"]?.GetValue<string>() != invoice.PartitionKey
            || change["Reason"] is not JsonValue reasonValue || !reasonValue.TryGetValue<string>(out string? reason)
            || String.IsNullOrWhiteSpace(reason) || reason.Length > 500 || reason != reason.Trim()
            || !ReadUtc(change["At"], out DateTimeOffset at) || at == default
            || change["Action"] is not JsonValue action || !action.TryGetValue<int>(out int actionCode))
            return false;
        Guid generation = Guid.ParseExact(link["Generation"]!.GetValue<string>(), "D");
        return actionCode switch
        {
            1 => generation == expected && ReadUtc(link["RevokedAt"], out DateTimeOffset revoked)
                && revoked == at && change["Endpoint"] == null,
            2 => generation != expected && ReadUtc(link["IssuedAt"], out DateTimeOffset issued)
                && issued == at && link["RevokedAt"] == null && ShareEndpoint(change["Endpoint"]),
            _ => false
        };
    }

    private static bool ShareEndpoint(JsonNode? value)
        => value is JsonValue endpointValue && endpointValue.TryGetValue<string>(out string? endpoint)
            && endpoint is { Length: > 0 and <= 512 } && endpoint == endpoint.Trim() && !endpoint.EndsWith('/')
            && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps
            && !String.IsNullOrEmpty(uri.Host) && String.IsNullOrEmpty(uri.UserInfo)
            && String.IsNullOrEmpty(uri.Query) && String.IsNullOrEmpty(uri.Fragment);

    private static bool ReadUtc(JsonNode? value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return value is JsonValue date && date.TryGetValue(out timestamp) && timestamp.Offset == TimeSpan.Zero;
    }

    private static bool ValidSoftDeletion(TableEntity invoice, JsonNode? value)
        => value is JsonObject deletion
            && Guid.TryParseExact(deletion["Operation"]?.GetValue<string>(), "D", out Guid operation) && operation != Guid.Empty
            && Guid.TryParseExact(deletion["Actor"]?.GetValue<string>(), "D", out Guid actor) && actor != Guid.Empty
            && invoice.PartitionKey == actor.ToString()
            && deletion["Reason"] is JsonValue reasonValue && reasonValue.TryGetValue<string>(out string? reason)
            && !String.IsNullOrWhiteSpace(reason) && reason.Length <= 500 && reason == reason.Trim()
            && deletion["At"] is JsonValue atValue && atValue.TryGetValue<DateTimeOffset>(out DateTimeOffset at)
            && at != default && at.Offset == TimeSpan.Zero;

    private static InvalidOperationException Invalid() => new("Unsupported invoice preparation checkpoint in test storage.");
}
