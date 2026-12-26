
namespace Niobium.Invoicing.Authentication;

public enum RegistrationStatus
{
    Unavailable,
    Missing,
    Active,
    Created,
    Conflict,
    Invalid,
}

public sealed record BillingProfileResult(RegistrationStatus Status, BillerRegistration? Details = null);

public interface IBillingProfiles
{
    Task<BillingProfileResult> GetAsync(BillerAccount account, CancellationToken cancellationToken);
    Task<RegistrationStatus> CreateAsync(BillerAccount account, BillerRegistration details, CancellationToken cancellationToken);
}

/// <summary>A user can register under one management group. Never infer membership from this reservation alone.</summary>
public sealed class BillerHome
{
    [EntityKey(EntityKeyKind.PartitionKey)]
    public string UserPrefix { get; private init; } = String.Empty;
    [EntityKey(EntityKeyKind.RowKey)]
    public Guid BillerId
    {
        get; private init;
    }
    public Guid ManagementGroupId
    {
        get; private init;
    }

    internal static string BuildRowKey(Guid billerId) => billerId.ToString("D");

    internal static BillerHome For(BillerAccount account) => new()
    {
        UserPrefix = BuildRowKey(account.UserId)[..8],
        BillerId = account.UserId,
        ManagementGroupId = account.ApplicationId,
    };
}

public interface IBillerRegistration
{
    Task<RegistrationStatus> CheckAsync(BillerAccount account, CancellationToken cancellationToken);
    Task<RegistrationStatus> RegisterAsync(BillerAccount account, BillerRegistration details, CancellationToken cancellationToken);
}

public sealed class BillerRegistrationDomain(IBillingProfiles profiles, IRepository<BillerHome> homes,
    IReadOnlyList<Guid> applications) : IBillerRegistration
{
    public async Task<RegistrationStatus> CheckAsync(BillerAccount account, CancellationToken cancellationToken)
    {
        ValidateAccount(account);
        if (!applications.Contains(account.ApplicationId))
            return RegistrationStatus.Unavailable;
        BillingProfileResult result = await profiles.GetAsync(account, cancellationToken);
        if (result.Status is not (RegistrationStatus.Active or RegistrationStatus.Missing))
            return result.Status;

        RegistrationStatus group = await ConfirmGroupAsync(account, reserve: result.Status == RegistrationStatus.Active, cancellationToken);
        return group == RegistrationStatus.Active ? result.Status : group;
    }

    public async Task<RegistrationStatus> RegisterAsync(BillerAccount account, BillerRegistration details, CancellationToken cancellationToken)
    {
        ValidateAccount(account);
        if (!applications.Contains(account.ApplicationId))
            return RegistrationStatus.Unavailable;
        ArgumentNullException.ThrowIfNull(details);
        if (details.Validate().Count != 0)
            return RegistrationStatus.Invalid;
        BillingProfileResult existing = await profiles.GetAsync(account, cancellationToken);
        if (existing.Status is not (RegistrationStatus.Active or RegistrationStatus.Missing))
            return existing.Status;
        if (existing.Status == RegistrationStatus.Active && existing.Details != details)
            return RegistrationStatus.Conflict;

        // Reserve only on explicit registration or a verified pre-existing profile. If the
        // provider times out the same group can retry, but another group cannot take over.
        RegistrationStatus group = await ConfirmGroupAsync(account, reserve: true, cancellationToken);
        if (group != RegistrationStatus.Active || existing.Status == RegistrationStatus.Active)
            return group;

        RegistrationStatus write = await profiles.CreateAsync(account, details, cancellationToken);
        if (write is not (RegistrationStatus.Created or RegistrationStatus.Conflict))
            return RegistrationStatus.Unavailable;
        BillingProfileResult confirmed = await profiles.GetAsync(account, cancellationToken);
        if (confirmed.Status != RegistrationStatus.Active)
            return RegistrationStatus.Unavailable;
        if (confirmed.Details != details)
            return RegistrationStatus.Conflict;
        return write == RegistrationStatus.Created ? RegistrationStatus.Created : RegistrationStatus.Active;
    }

    private static void ValidateAccount(BillerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.ApplicationId == Guid.Empty || account.UserId == Guid.Empty)
            throw new ArgumentException("A verified application and subject are required.", nameof(account));
    }

    private async Task<RegistrationStatus> ConfirmGroupAsync(BillerAccount account, bool reserve, CancellationToken cancellationToken)
    {
        BillerHome desired = BillerHome.For(account);
        try
        {
            BillerHome? current = await ReadAsync();
            if (current == null)
            {
                // Billing Profiles can predate BillerHome. A first request in another
                // app must never let login order decide which group owns this biller.
                foreach (Guid application in applications)
                {
                    if (application == account.ApplicationId)
                        continue;
                    BillerAccount other = new(application, account.UserId);
                    BillingProfileResult existing = await profiles.GetAsync(other, cancellationToken);
                    if (existing.Status is RegistrationStatus.Active or RegistrationStatus.Conflict)
                        return RegistrationStatus.Conflict;
                    if (existing.Status != RegistrationStatus.Missing)
                        return RegistrationStatus.Unavailable;
                }
                if (!reserve)
                    return RegistrationStatus.Missing;

                try
                {
                    await homes.CreateAsync(desired, replaceIfExist: false, cancellationToken: cancellationToken);
                    return RegistrationStatus.Active;
                }
                catch (RepositoryFailureException error) when (error is { WriteOutcome: RepositoryWriteOutcome.NotCommitted, Kind: RepositoryFailureKind.AlreadyExists or RepositoryFailureKind.Conflict })
                {
                    current = await ReadAsync();
                    if (current == null)
                        return RegistrationStatus.Unavailable;
                }
            }
            return current.BillerId == account.UserId && current.ManagementGroupId == account.ApplicationId
                ? RegistrationStatus.Active : RegistrationStatus.Conflict;
        }
        catch (Exception error) when (error is RepositoryFailureException or IOException or TimeoutException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return RegistrationStatus.Unavailable;
        }

        Task<BillerHome?> ReadAsync() => homes.RetrieveAsync(desired.UserPrefix, BillerHome.BuildRowKey(desired.BillerId),
            cancellationToken: cancellationToken);
    }
}
