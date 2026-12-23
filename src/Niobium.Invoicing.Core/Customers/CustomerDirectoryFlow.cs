using System.Net;
using Azure;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Customers;

/// <summary>Directories use the existing biller partition. The single-group reservation is checked before every directory operation.</summary>
public sealed class CustomerDirectoryFlow(IRepository<Billee> customers, IRepository<BillerHome> homes,
    TimeProvider clock, IOptions<BillingOptions> options, CustomerDisablementStore disablements) : IFlow
{
    public async Task<CustomerPage> ListAsync(Guid biller, Guid tenant, int limit, string? cursor, string? name,
        bool includeDisabled, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 100 || name is { Length: > 256 } || name?.Any(Char.IsControl) == true)
            throw Invalid();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        DirectoryCursor.Binding binding = new(DirectoryCursor.Kind.Customer, biller, tenant,
            Customer: null, limit, includeDisabled, name);
        string? providerCursor = cursor == null ? null
            : DirectoryCursor.Read(binding, cursor, clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        // One storage page per request, even when there are no matches. Follow nextCursor until it is null.
        EntityBag<Billee> page;
        try
        {
            page = await customers.GetAsync(Billee.BuildPartitionKey(biller), limit, providerCursor,
                cancellationToken: cancellationToken);
        }
        catch (Exception error) when (cursor != null && (error is FormatException or ArgumentException
            || error is RequestFailedException { Status: 400 } or HttpRequestException { StatusCode: HttpStatusCode.BadRequest }))
        {
            throw Invalid();
        }

        List<CustomerSummary> matches = [];
        IEnumerable<Billee> selected = page.Where(row => row.Biller == biller && row.ID != Guid.Empty
            && (String.IsNullOrWhiteSpace(name) || row.Name.Contains(name, StringComparison.OrdinalIgnoreCase)));
        // At most the validated storage page size, with bounded concurrency and stable provider order.
        foreach (Billee[] batch in selected.Take(limit).Chunk(8))
        {
            DateTimeOffset?[] states = await Task.WhenAll(batch.Select(row => disablements.DisabledAtAsync(row, cancellationToken)));
            for (int i = 0; i < batch.Length; i++)
            {
                bool disabled = states[i].HasValue;
                if (!includeDisabled && disabled)
                    continue;
                Billee row = batch[i];
                matches.Add(new(row.ID, row.Name, row.BusinessID, row.City, row.Currency, disabled));
            }
        }
        string? next = page.ContinuationToken == null ? null : DirectoryCursor.Create(binding, page.ContinuationToken,
            clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        return new(matches, next);
    }

    public async Task<CustomerRecord> GetAsync(Guid biller, Guid tenant, Guid customerId, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        Billee row = await ReadAsync(biller, customerId, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(row, cancellationToken);
        return new(row.ID, CustomerDetails.From(row), RequireVersion(row), disabledAt);
    }

    public async Task<CustomerMutationReceipt> CreateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || customerId == Guid.Empty || details == null)
            throw Invalid();
        details.Validate();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        string fingerprint = details.CreationKey();
        CustomerDisablement? stopped = await disablements.ReadAsync(biller, customerId, cancellationToken);
        if (stopped != null)
            return ReplayDisabledCreation(stopped, tenant, fingerprint);
        Billee proposed = new()
        {
            Biller = biller,
            ID = customerId,
            Name = details.Name,
            Currency = details.Currency,
            Culture = details.Culture,
            TimeZone = details.TimeZone,
            CreationFingerprint = fingerprint,
            DirectoryActor = actor,
        };
        details.Apply(proposed);
        try
        {
            await customers.CreateAsync([proposed], replaceIfExist: false, cancellationToken: cancellationToken);
        }
        catch (Exception error) when (error is RequestFailedException { Status: 409 } or HttpRequestException { StatusCode: HttpStatusCode.Conflict })
        {
            // Create-only, never upsert: distinguish an exact retry from an unrelated or legacy row.
        }
        Billee saved = await ReadAsync(biller, customerId, cancellationToken);
        CustomerDisablement? committed = await disablements.ReadAsync(biller, customerId, cancellationToken);
        if (committed != null)
            return ReplayDisabledCreation(committed, tenant, fingerprint);
        if (saved.CreationFingerprint != fingerprint)
            throw Conflict();
        return new(saved.ID, RequireVersion(saved), saved.DisabledAt);
    }

    public async Task<CustomerMutationReceipt> UpdateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || !ValidVersion(version) || details == null)
            throw Invalid();
        details.Validate();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        Billee saved = await ReadAsync(biller, customerId, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(saved, cancellationToken);
        if (disabledAt.HasValue || saved.ETag != version)
            throw Conflict();
        details.Apply(saved);
        saved.DirectoryActor = actor;
        return await WriteAsync(saved, cancellationToken);
    }

    public async Task<CustomerMutationReceipt> DisableAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || customerId == Guid.Empty || !ValidVersion(version))
            throw Invalid();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        CustomerDisablement? existing = await disablements.ReadAsync(biller, customerId, cancellationToken);
        if (existing != null)
            return OwnedReceipt(existing, tenant);
        Billee saved = await ReadAsync(biller, customerId, cancellationToken);
        if (saved.ETag != version)
            throw Conflict();
        CustomerDisablement proposed = CustomerDisablement.For(saved, tenant, actor, version, clock.GetUtcNow());
        CustomerDisablement committed = await disablements.DisableAsync(proposed, cancellationToken);
        return OwnedReceipt(committed, tenant);
    }

    private async Task<CustomerMutationReceipt> WriteAsync(Billee saved, CancellationToken cancellationToken)
    {
        try
        {
            await customers.UpdateAsync([saved], preconditionCheck: true, mergeIfExists: false, cancellationToken: cancellationToken);
        }
        catch (Exception error) when (error is RequestFailedException { Status: 404 or 409 or 412 }
            or HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed })
        {
            throw Conflict();
        }
        // The adapter does not always return a usable write ETag. Return an independently loaded version and its actual contents.
        Billee current = await ReadAsync(saved.Biller, saved.ID, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(current, cancellationToken);
        return new(current.ID, RequireVersion(current), disabledAt);
    }

    internal async Task RequireHomeAsync(Guid biller, Guid tenant, CancellationToken cancellationToken)
    {
        if (biller == Guid.Empty || tenant == Guid.Empty)
            throw Unavailable();
        BillerHome expected = BillerHome.For(new(tenant, biller));
        BillerHome? home = await homes.RetrieveAsync(expected.UserPrefix, BillerHome.BuildRowKey(biller), cancellationToken: cancellationToken);
        if (home?.BillerId != biller || home.ManagementGroupId != tenant)
            throw Unavailable();
    }

    private async Task<Billee> ReadAsync(Guid biller, Guid customerId, CancellationToken cancellationToken)
    {
        if (customerId == Guid.Empty)
            throw Invalid();
        Billee? row = await customers.RetrieveAsync(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(customerId), cancellationToken: cancellationToken);
        if (row?.Biller != biller || row.ID != customerId)
            throw Unavailable();
        return row;
    }

    internal Task RequireNewUseAsync(Guid biller, Guid customerId, Billee row, CancellationToken cancellationToken)
        => disablements.RequireNewUseAsync(biller, customerId, row, cancellationToken);

    private static CustomerMutationReceipt ReplayDisabledCreation(CustomerDisablement marker, Guid tenant, string fingerprint)
        => marker.CreationFingerprint == fingerprint ? OwnedReceipt(marker, tenant) : throw Conflict();

    private static CustomerMutationReceipt OwnedReceipt(CustomerDisablement marker, Guid tenant)
        => marker.ManagementGroup == tenant ? marker.Receipt() : throw Unavailable();

    private static string RequireVersion(Billee row) => ValidVersion(row.ETag) ? row.ETag! : throw Conflict();
    private static bool ValidVersion(string? value) => !String.IsNullOrWhiteSpace(value) && value.Length <= 256 && value != "*";
    private static ApplicationException Conflict() => new(InternalError.Conflict, "Customer ID or version conflict. Read the customer before retrying.");
    private static ApplicationException Unavailable() => new(InternalError.NotFound, "The customer directory or record is unavailable to this biller.");
    private static ApplicationException Invalid() => new(InternalError.BadRequest, "Check the customer ID, version and directory input.");
}
