
namespace Niobium.Invoicing.Billees;

/// <summary>Owns the billee lifecycle and its persistence. The caller establishes biller ownership before invoking this domain.</summary>
internal sealed class BilleeDirectoryDomain(IRepository<Billee> billees, BilleeDisablementStore disablements, TimeProvider clock)
{
    internal async Task<BilleeMutationReceipt> CreateAsync(Guid biller, Guid tenant, Guid actor, Guid billeeId,
        BilleeDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || billeeId == Guid.Empty || details == null)
            throw Invalid();
        details.Validate();
        string fingerprint = details.CreationKey();
        BilleeDisablement? stopped = await disablements.ReadAsync(biller, billeeId, cancellationToken);
        if (stopped != null)
            return ReplayDisabledCreation(stopped, tenant, fingerprint);
        Billee proposed = new()
        {
            Biller = biller,
            ID = billeeId,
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
            await billees.CreateAsync([proposed], replaceIfExist: false, cancellationToken: cancellationToken);
        }
        catch (RepositoryFailureException error) when (error is { WriteOutcome: RepositoryWriteOutcome.NotCommitted, Kind: RepositoryFailureKind.AlreadyExists or RepositoryFailureKind.Conflict })
        {
            // Create-only, never upsert: distinguish an exact retry from an unrelated or legacy row.
        }
        Billee saved = await ReadAsync(biller, billeeId, cancellationToken);
        BilleeDisablement? committed = await disablements.ReadAsync(biller, billeeId, cancellationToken);
        if (committed != null)
            return ReplayDisabledCreation(committed, tenant, fingerprint);
        if (saved.CreationFingerprint != fingerprint)
            throw Conflict();
        return new(saved.ID, RequireVersion(saved), saved.DisabledAt);
    }

    internal async Task<BilleeMutationReceipt> UpdateAsync(Guid biller, Guid actor, Guid billeeId, string version,
        BilleeDetails details, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || !ValidVersion(version) || details == null)
            throw Invalid();
        details.Validate();
        Billee saved = await ReadAsync(biller, billeeId, cancellationToken);
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(saved, cancellationToken);
        if (disabledAt.HasValue || saved.ETag != version)
            throw Conflict();
        details.Apply(saved);
        saved.DirectoryActor = actor;
        bool won = await TryReplaceVersionAsync(saved, cancellationToken);
        if (!won)
            throw Conflict();
        // The installed adapter may lose the new ETag. Do not return the version of unrelated newer content.
        Billee current = await ReadAsync(biller, billeeId, cancellationToken);
        if (current.DirectoryActor != actor || BilleeDetailsRules.From(current) != details)
            throw Conflict();
        DateTimeOffset? currentDisabled = await disablements.DisabledAtAsync(current, cancellationToken);
        return new(current.ID, RequireVersion(current), currentDisabled);
    }

    internal async Task<BilleeMutationReceipt> DisableAsync(Guid biller, Guid tenant, Guid actor, Guid billeeId, string version,
        CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || billeeId == Guid.Empty || !ValidVersion(version))
            throw Invalid();
        BilleeDisablement? existing = await disablements.ReadAsync(biller, billeeId, cancellationToken);
        if (existing != null)
            return OwnedReceipt(existing, tenant);

        Billee profile = await ReadAsync(biller, billeeId, cancellationToken);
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
                BilleeDisablement? winner = await disablements.ReadAsync(biller, billeeId, cancellationToken);
                if (winner != null)
                    return OwnedReceipt(winner, tenant);
                profile = await ReadAsync(biller, billeeId, cancellationToken);
                if (!IsPendingDisable(profile, version))
                    throw Conflict();
            }
        }

        // The profile fence blocks ordinary new uses immediately. The private, create-only stop blocks
        // legacy profile replacement/deletion as well. Never acknowledge until that second write is verified.
        BilleeDisablement proposed = BilleeDisablement.For(profile, tenant, actor, version, clock.GetUtcNow());
        BilleeDisablement committed = await disablements.DisableAsync(proposed, cancellationToken);
        return OwnedReceipt(committed, tenant);
    }

    private static bool IsPendingDisable(Billee row, string version)
        => row.DisabledAt.HasValue && row.DisableRequestVersion == version;

    private async Task<bool> TryReplaceVersionAsync(Billee row, CancellationToken cancellationToken)
    {
        try
        {
            await billees.UpdateAsync([row], preconditionCheck: true, mergeIfExists: false, cancellationToken: cancellationToken);
            return true;
        }
        catch (RepositoryFailureException error) when (error is { WriteOutcome: RepositoryWriteOutcome.NotCommitted, Kind: RepositoryFailureKind.Missing or RepositoryFailureKind.AlreadyExists or RepositoryFailureKind.Conflict or RepositoryFailureKind.StaleVersion })
        {
            return false;
        }
    }

    internal async Task<Billee> ReadAsync(Guid biller, Guid billeeId, CancellationToken cancellationToken)
    {
        if (billeeId == Guid.Empty)
            throw Invalid();
        Billee? row = await billees.RetrieveAsync(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(billeeId), cancellationToken: cancellationToken);
        if (row?.Biller != biller || row.ID != billeeId)
            throw Unavailable();
        return row;
    }

    private static BilleeMutationReceipt ReplayDisabledCreation(BilleeDisablement marker, Guid tenant, string fingerprint)
        => marker.CreationFingerprint == fingerprint ? OwnedReceipt(marker, tenant) : throw Conflict();

    private static BilleeMutationReceipt OwnedReceipt(BilleeDisablement marker, Guid tenant)
        => marker.ManagementGroup == tenant ? marker.Receipt() : throw Unavailable();

    internal static string RequireVersion(Billee row) => ValidVersion(row.ETag) ? row.ETag! : throw Conflict();
    private static bool ValidVersion(string? value) => !String.IsNullOrWhiteSpace(value) && value.Length <= 256 && value != "*";
    private static ApplicationException Conflict() => new(InternalError.Conflict, "Billee ID or version conflict. Read the billee before retrying.");
    private static ApplicationException Unavailable() => new(InternalError.NotFound, "The billee directory or record is unavailable to this biller.");
    private static ApplicationException Invalid() => new(InternalError.BadRequest, "Check the billee ID, version and directory input.");
}
