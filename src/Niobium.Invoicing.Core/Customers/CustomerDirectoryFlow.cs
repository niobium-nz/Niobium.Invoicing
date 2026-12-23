using System.Net;
using Azure;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Customers;

/// <summary>Directories use the existing biller partition. The single-group reservation is checked before every directory operation.</summary>
public sealed class CustomerDirectoryFlow(IRepository<Billee> customers, IRepository<BillerHome> homes,
    TimeProvider clock, IOptions<BillingOptions> options) : IFlow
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
        foreach (Billee row in page)
        {
            if (row.Biller != biller || row.ID == Guid.Empty || (!includeDisabled && row.DisabledAt.HasValue)
                || (!String.IsNullOrWhiteSpace(name) && !row.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
                continue;
            matches.Add(new(row.ID, row.Name, row.BusinessID, row.City, row.Currency, row.DisabledAt.HasValue));
        }
        string? next = page.ContinuationToken == null ? null : DirectoryCursor.Create(binding, page.ContinuationToken,
            clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        return new(matches, next);
    }

    public async Task<CustomerRecord> GetAsync(Guid biller, Guid tenant, Guid customerId, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return Project(await ReadAsync(biller, customerId, cancellationToken));
    }

    public async Task<CustomerRecord> CreateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || customerId == Guid.Empty || details == null)
            throw Invalid();
        details.Validate();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        Billee proposed = new()
        {
            Biller = biller,
            ID = customerId,
            Name = details.Name,
            Currency = details.Currency,
            Culture = details.Culture,
            TimeZone = details.TimeZone,
            CreationFingerprint = details.CreationKey(),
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
        if (saved.CreationFingerprint != proposed.CreationFingerprint)
            throw Conflict();
        return Project(saved);
    }

    public async Task<CustomerRecord> UpdateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || !ValidVersion(version) || details == null)
            throw Invalid();
        details.Validate();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        Billee saved = await ReadAsync(biller, customerId, cancellationToken);
        if (saved.DisabledAt.HasValue || saved.ETag != version)
            throw Conflict();
        details.Apply(saved);
        saved.DirectoryActor = actor;
        return await WriteAsync(saved, cancellationToken);
    }

    public async Task<CustomerRecord> DisableAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || !ValidVersion(version))
            throw Invalid();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        Billee saved = await ReadAsync(biller, customerId, cancellationToken);
        if (saved.DisabledAt.HasValue)
            return Project(saved); // idempotent: a retained disabled row was never restored by this operation.
        if (saved.ETag != version)
            throw Conflict();
        saved.DisabledAt = clock.GetUtcNow();
        saved.DirectoryActor = actor;
        return await WriteAsync(saved, cancellationToken);
    }

    private async Task<CustomerRecord> WriteAsync(Billee saved, CancellationToken cancellationToken)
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
        return Project(await ReadAsync(saved.Biller, saved.ID, cancellationToken));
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

    private static CustomerRecord Project(Billee row) => new(row.ID, CustomerDetails.From(row),
        ValidVersion(row.ETag) ? row.ETag! : throw Conflict(), row.DisabledAt);
    private static bool ValidVersion(string? value) => !String.IsNullOrWhiteSpace(value) && value.Length <= 256 && value != "*";
    private static ApplicationException Conflict() => new(InternalError.Conflict, "Customer ID or version conflict. Read the customer before retrying.");
    private static ApplicationException Unavailable() => new(InternalError.NotFound, "The customer directory or record is unavailable to this biller.");
    private static ApplicationException Invalid() => new(InternalError.BadRequest, "Check the customer ID, version and directory input.");
}
