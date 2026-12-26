using System.Net;
using Azure;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Billees;

/// <summary>Directories use the existing biller partition. The single-group reservation is checked before every directory operation.</summary>
public sealed class BilleeDirectoryFlow(IRepository<Billee> billees, IRepository<BillerHome> homes,
    TimeProvider clock, IOptions<BillingOptions> options, BilleeDisablementStore disablements) : IFlow
{
    private readonly BilleeDirectoryDomain domain = new(billees, disablements, clock);

    public async Task<BilleePage> ListAsync(Guid biller, Guid tenant, int limit, string? cursor, string? name,
        bool includeDisabled, CancellationToken cancellationToken)
    {
        var (matches, next) = await ListCoreAsync(DirectoryCursor.Kind.Billee, biller, tenant, limit, cursor, name, includeDisabled,
            static (row, disabled) => new BilleeSummary(row.ID, row.Name, row.BusinessID, row.City, row.Currency, disabled),
            cancellationToken);
        return new(matches, next);
    }

    public async Task<BilleeApplicationPage> ListApplicationAsync(Guid biller, Guid tenant, int limit,
        string? cursor, string? name, bool includeDisabled, CancellationToken cancellationToken)
    {
        var (matches, next) = await ListCoreAsync(DirectoryCursor.Kind.ApplicationBillee, biller, tenant, limit, cursor, name, includeDisabled,
            static (row, disabled) => new BilleeApplicationCard(row.ID, row.Name, row.BusinessID,
                row.AddressLine1, row.Email, row.Currency, disabled), cancellationToken);
        return new(matches, next);
    }

    private async Task<(IReadOnlyList<T>, string?)> ListCoreAsync<T>(DirectoryCursor.Kind kind, Guid biller, Guid tenant, int limit,
        string? cursor, string? name, bool includeDisabled, Func<Billee, bool, T> project,
        CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 100 || name is { Length: > 256 } || name?.Any(Char.IsControl) == true)
            throw Invalid();
        await RequireHomeAsync(biller, tenant, cancellationToken);
        DirectoryCursor.Binding binding = new(kind, biller, tenant,
            Billee: null, limit, includeDisabled, name);
        string? providerCursor = cursor == null ? null
            : DirectoryCursor.Read(binding, cursor, clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        // One storage page per request, even when there are no matches. Follow nextCursor until it is null.
        EntityBag<Billee> page;
        try
        {
            page = await billees.GetAsync(Billee.BuildPartitionKey(biller), limit, providerCursor,
                cancellationToken: cancellationToken);
        }
        catch (Exception error) when (cursor != null && (error is FormatException or ArgumentException
            || error is RequestFailedException { Status: 400 } or HttpRequestException { StatusCode: HttpStatusCode.BadRequest }))
        {
            throw Invalid();
        }

        List<T> matches = [];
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
                matches.Add(project(row, disabled));
            }
        }
        string? next = page.ContinuationToken == null ? null : DirectoryCursor.Create(binding, page.ContinuationToken,
            clock.GetUtcNow(), options.Value.InvoiceTokenSecretSalt);
        return (matches, next);
    }

    public async Task<BilleeRecord> GetAsync(Guid biller, Guid tenant, Guid billeeId, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        Billee row = await domain.ReadAsync(biller, billeeId, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(row, cancellationToken);
        return new(row.ID, BilleeDetailsRules.From(row), BilleeDirectoryDomain.RequireVersion(row), disabledAt);
    }

    public async Task<BilleeMutationReceipt> CreateAsync(Guid biller, Guid tenant, Guid actor, Guid billeeId,
        BilleeDetails details, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return await domain.CreateAsync(biller, tenant, actor, billeeId, details, cancellationToken);
    }

    public async Task<BilleeMutationReceipt> UpdateAsync(Guid biller, Guid tenant, Guid actor, Guid billeeId, string version,
        BilleeDetails details, CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return await domain.UpdateAsync(biller, actor, billeeId, version, details, cancellationToken);
    }

    public async Task<BilleeMutationReceipt> DisableAsync(Guid biller, Guid tenant, Guid actor, Guid billeeId, string version,
        CancellationToken cancellationToken)
    {
        await RequireHomeAsync(biller, tenant, cancellationToken);
        return await domain.DisableAsync(biller, tenant, actor, billeeId, version, cancellationToken);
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

    internal Task RequireNewUseAsync(Guid biller, Guid billeeId, Billee row, CancellationToken cancellationToken)
        => disablements.RequireNewUseAsync(biller, billeeId, row, cancellationToken);

    private static ApplicationException Unavailable() => new(InternalError.NotFound, "The billee directory or record is unavailable to this biller.");
    private static ApplicationException Invalid() => new(InternalError.BadRequest, "Check the billee ID, version and directory input.");
}
