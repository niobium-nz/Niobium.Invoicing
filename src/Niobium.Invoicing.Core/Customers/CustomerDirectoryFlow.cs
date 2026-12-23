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
    private readonly CustomerDirectoryDomain domain = new(customers, disablements, clock);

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
        Billee row = await domain.ReadAsync(biller, customerId, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(row, cancellationToken);
        return new(row.ID, CustomerDetails.From(row), CustomerDirectoryDomain.RequireVersion(row), disabledAt);
    }

    public async Task<CustomerMutationReceipt> CreateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return await domain.CreateAsync(biller, tenant, actor, customerId, details, cancellationToken);
    }

    public async Task<CustomerMutationReceipt> UpdateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return await domain.UpdateAsync(biller, actor, customerId, version, details, cancellationToken);
    }

    public async Task<CustomerMutationReceipt> DisableAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return await domain.DisableAsync(biller, tenant, actor, customerId, version, cancellationToken);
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

    internal Task RequireNewUseAsync(Guid biller, Guid customerId, Billee row, CancellationToken cancellationToken)
        => disablements.RequireNewUseAsync(biller, customerId, row, cancellationToken);

    private static ApplicationException Unavailable() => new(InternalError.NotFound, "The customer directory or record is unavailable to this biller.");
    private static ApplicationException Invalid() => new(InternalError.BadRequest, "Check the customer ID, version and directory input.");
}
