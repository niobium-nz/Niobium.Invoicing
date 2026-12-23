using System.Net;
using Azure;

namespace Niobium.Invoicing.Customers;

/// <summary>Owns the customer lifecycle and its persistence. The caller establishes biller ownership before invoking this domain.</summary>
internal sealed class CustomerDirectoryDomain(IRepository<Billee> customers, CustomerDisablementStore disablements, TimeProvider clock)
{
    internal async Task<CustomerMutationReceipt> CreateAsync(Guid biller, Guid tenant, Guid actor, Guid customerId,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || customerId == Guid.Empty || details == null)
            throw Invalid();
        details.Validate();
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

    internal async Task<CustomerMutationReceipt> UpdateAsync(Guid biller, Guid actor, Guid customerId, string version,
        CustomerDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || !ValidVersion(version) || details == null)
            throw Invalid();
        details.Validate();
        Billee saved = await ReadAsync(biller, customerId, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(saved, cancellationToken);
        if (disabledAt.HasValue || saved.ETag != version)
            throw Conflict();
        details.Apply(saved);
        saved.DirectoryActor = actor;
        bool won = await TryReplaceVersionAsync(saved, cancellationToken);
        if (!won)
            throw Conflict();
        // The installed adapter may lose the new ETag. Do not return the version of unrelated newer content.
        Billee current = await ReadAsync(biller, customerId, cancellationToken);
        if (current.DirectoryActor != actor || CustomerDetails.From(current) != details)
            throw Conflict();
        DateTimeOffset? currentDisabled = await disablements.DisabledAtAsync(current, cancellationToken);
        return new(current.ID, RequireVersion(current), currentDisabled);
    }

    internal async Task<CustomerMutationReceipt> DisableAsync(Guid biller, Guid tenant, Guid actor, Guid customerId, string version,
        CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || customerId == Guid.Empty || !ValidVersion(version))
            throw Invalid();
        CustomerDisablement? existing = await disablements.ReadAsync(biller, customerId, cancellationToken);
        if (existing != null)
            return OwnedReceipt(existing, tenant);

        Billee profile = await ReadAsync(biller, customerId, cancellationToken);
        if (!IsPendingDisable(profile, version))
        {
            if (profile.ETag != version)
                throw Conflict();
            // An edit and a disable now compete on the SAME physical row/version. Creating the private stop
            // without first winning this write could disable a newer edit or report success for both writers.
            profile.DisabledAt ??= clock.GetUtcNow().ToUniversalTime();
            profile.DirectoryActor = actor;
            profile.DisableRequestVersion = version;
            bool won = await TryReplaceVersionAsync(profile, cancellationToken);
            if (!won)
            {
                CustomerDisablement? winner = await disablements.ReadAsync(biller, customerId, cancellationToken);
                if (winner != null)
                    return OwnedReceipt(winner, tenant);
                profile = await ReadAsync(biller, customerId, cancellationToken);
                if (!IsPendingDisable(profile, version))
                    throw Conflict();
            }
        }

        // The profile fence blocks ordinary new uses immediately. The private, create-only stop blocks
        // legacy profile replacement/deletion as well. Never acknowledge until that second write is verified.
        CustomerDisablement proposed = CustomerDisablement.For(profile, tenant, actor, version, clock.GetUtcNow());
        CustomerDisablement committed = await disablements.DisableAsync(proposed, cancellationToken);
        return OwnedReceipt(committed, tenant);
    }

    private static bool IsPendingDisable(Billee row, string version)
        => row.DisabledAt.HasValue && row.DisableRequestVersion == version;

    private async Task<bool> TryReplaceVersionAsync(Billee row, CancellationToken cancellationToken)
    {
        try
        {
            await customers.UpdateAsync([row], preconditionCheck: true, mergeIfExists: false, cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception error) when (error is RequestFailedException { Status: 404 or 409 or 412 }
            or HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed })
        {
            return false;
        }
    }

    internal async Task<Billee> ReadAsync(Guid biller, Guid customerId, CancellationToken cancellationToken)
    {
        if (customerId == Guid.Empty)
            throw Invalid();
        Billee? row = await customers.RetrieveAsync(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(customerId), cancellationToken: cancellationToken);
        if (row?.Biller != biller || row.ID != customerId)
            throw Unavailable();
        return row;
    }

    private static CustomerMutationReceipt ReplayDisabledCreation(CustomerDisablement marker, Guid tenant, string fingerprint)
        => marker.CreationFingerprint == fingerprint ? OwnedReceipt(marker, tenant) : throw Conflict();

    private static CustomerMutationReceipt OwnedReceipt(CustomerDisablement marker, Guid tenant)
        => marker.ManagementGroup == tenant ? marker.Receipt() : throw Unavailable();

    internal static string RequireVersion(Billee row) => ValidVersion(row.ETag) ? row.ETag! : throw Conflict();
    private static bool ValidVersion(string? value) => !String.IsNullOrWhiteSpace(value) && value.Length <= 256 && value != "*";
    private static ApplicationException Conflict() => new(InternalError.Conflict, "Customer ID or version conflict. Read the customer before retrying.");
    private static ApplicationException Unavailable() => new(InternalError.NotFound, "The customer directory or record is unavailable to this biller.");
    private static ApplicationException Invalid() => new(InternalError.BadRequest, "Check the customer ID, version and directory input.");
}
