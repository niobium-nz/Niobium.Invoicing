using System.Net;
using Azure;

namespace Niobium.Invoicing.Billees;

/// <summary>Private durable stop for one billee ID; client access to Billee must never include this table.</summary>
public sealed class BilleeDisablement
{
    [EntityKey(EntityKeyKind.PartitionKey)]
    public Guid Biller
    {
        get; private init;
    }

    [EntityKey(EntityKeyKind.RowKey)]
    public Guid BilleeId
    {
        get; private init;
    }

    public Guid ManagementGroup
    {
        get; private init;
    }

    public Guid Actor
    {
        get; private init;
    }

    public DateTimeOffset DisabledAt
    {
        get; private init;
    }

    public string BilleeVersion
    {
        get; private init;
    } = String.Empty;

    public string? CreationFingerprint
    {
        get; private init;
    }

    internal static StorageKey Key(Guid biller, Guid billee)
        => new(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(billee));

    internal static BilleeDisablement For(Billee row, Guid managementGroup, Guid actor, string version, DateTimeOffset now)
        => new()
        {
            Biller = row.Biller,
            BilleeId = row.ID,
            ManagementGroup = managementGroup,
            Actor = actor,
            DisabledAt = (row.DisabledAt ?? now).ToUniversalTime(),
            BilleeVersion = version,
            CreationFingerprint = row.CreationFingerprint,
        };

    internal BilleeMutationReceipt Receipt() => new(BilleeId, BilleeVersion, DisabledAt);
}

public sealed class BilleeDisablementStore(IRepository<BilleeDisablement> markers)
{
    internal async Task<BilleeDisablement?> ReadAsync(Guid biller, Guid billee, CancellationToken cancellationToken)
    {
        StorageKey key = BilleeDisablement.Key(biller, billee);
        BilleeDisablement? marker = await markers.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
        if (marker != null && (marker.Biller != biller || marker.BilleeId != billee || marker.ManagementGroup == Guid.Empty
            || marker.Actor == Guid.Empty || marker.DisabledAt == default || String.IsNullOrWhiteSpace(marker.BilleeVersion)
            || marker.BilleeVersion == "*"))
            throw new ApplicationException(InternalError.Conflict, "Billee disablement state is unavailable.");
        return marker;
    }

    internal async Task<DateTimeOffset?> DisabledAtAsync(Billee row, CancellationToken cancellationToken)
    {
        BilleeDisablement? marker = await ReadAsync(row.Biller, row.ID, cancellationToken);
        return marker?.DisabledAt ?? row.DisabledAt;
    }

    internal async Task RequireNewUseAsync(Guid biller, Guid billee, Billee? row, CancellationToken cancellationToken)
    {
        BilleeDisablement? marker = await ReadAsync(biller, billee, cancellationToken);
        if (marker != null || row?.DisabledAt.HasValue == true)
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.BilleeUnavailable, "This billee is disabled for new invoices.");
    }

    internal async Task<BilleeDisablement> DisableAsync(BilleeDisablement proposed, CancellationToken cancellationToken)
    {
        try
        {
            await markers.CreateAsync([proposed], replaceIfExist: false, cancellationToken: cancellationToken);
        }
        catch (Exception conflict) when (conflict is RequestFailedException { Status: 409 }
            or HttpRequestException { StatusCode: HttpStatusCode.Conflict })
        {
            // Another concurrent disable wins permanently; return its actual durable receipt.
        }

        BilleeDisablement? committed = await ReadAsync(proposed.Biller, proposed.BilleeId, cancellationToken);
        if (committed == null || committed.ManagementGroup != proposed.ManagementGroup)
            throw new ApplicationException(InternalError.Conflict, "Billee disablement could not be verified.");
        return committed;
    }
}
