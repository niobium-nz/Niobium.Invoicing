using System.Net;
using Azure;

namespace Niobium.Invoicing.Customers;

/// <summary>Private durable stop for one customer ID; client access to Billee must never include this table.</summary>
public sealed class CustomerDisablement
{
    [EntityKey(EntityKeyKind.PartitionKey)]
    public Guid Biller
    {
        get; private init;
    }

    [EntityKey(EntityKeyKind.RowKey)]
    public Guid CustomerId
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

    public string CustomerVersion
    {
        get; private init;
    } = String.Empty;

    public string? CreationFingerprint
    {
        get; private init;
    }

    internal static StorageKey Key(Guid biller, Guid customer)
        => new(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(customer));

    internal static CustomerDisablement For(Billee row, Guid managementGroup, Guid actor, string version, DateTimeOffset now)
        => new()
        {
            Biller = row.Biller,
            CustomerId = row.ID,
            ManagementGroup = managementGroup,
            Actor = actor,
            DisabledAt = (row.DisabledAt ?? now).ToUniversalTime(),
            CustomerVersion = version,
            CreationFingerprint = row.CreationFingerprint,
        };

    internal CustomerMutationReceipt Receipt() => new(CustomerId, CustomerVersion, DisabledAt);
}

public sealed class CustomerDisablementStore(IRepository<CustomerDisablement> markers)
{
    internal async Task<CustomerDisablement?> ReadAsync(Guid biller, Guid customer, CancellationToken cancellationToken)
    {
        StorageKey key = CustomerDisablement.Key(biller, customer);
        CustomerDisablement? marker = await markers.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
        if (marker != null && (marker.Biller != biller || marker.CustomerId != customer || marker.ManagementGroup == Guid.Empty
            || marker.Actor == Guid.Empty || marker.DisabledAt == default || String.IsNullOrWhiteSpace(marker.CustomerVersion)
            || marker.CustomerVersion == "*"))
            throw new ApplicationException(InternalError.Conflict, "Customer disablement state is unavailable.");
        return marker;
    }

    internal async Task<DateTimeOffset?> DisabledAtAsync(Billee row, CancellationToken cancellationToken)
    {
        CustomerDisablement? marker = await ReadAsync(row.Biller, row.ID, cancellationToken);
        return marker?.DisabledAt ?? row.DisabledAt;
    }

    internal async Task RequireNewUseAsync(Guid biller, Guid customer, Billee? row, CancellationToken cancellationToken)
    {
        CustomerDisablement? marker = await ReadAsync(biller, customer, cancellationToken);
        if (marker != null || row?.DisabledAt.HasValue == true)
            throw new ApplicationException(InternalError.Conflict, "This customer is disabled for new invoices.");
    }

    internal async Task<CustomerDisablement> DisableAsync(CustomerDisablement proposed, CancellationToken cancellationToken)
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

        CustomerDisablement? committed = await ReadAsync(proposed.Biller, proposed.CustomerId, cancellationToken);
        if (committed == null || committed.ManagementGroup != proposed.ManagementGroup)
            throw new ApplicationException(InternalError.Conflict, "Customer disablement could not be verified.");
        return committed;
    }
}
