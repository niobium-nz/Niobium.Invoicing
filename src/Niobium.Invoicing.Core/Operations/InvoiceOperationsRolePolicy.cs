using Niobium.Identity;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Operations;

/// <summary>The product's distinct non-default operator role names.</summary>
public static class InvoiceOperationsRoles
{
    public const string Read = "INVOICING.OPERATIONS.READ";
    public const string Admin = "INVOICING.OPERATIONS.ADMIN";
}

/// <summary>
/// Owning application policy for the shared authority. A role claim or a
/// BillerHome reservation alone is not current administrative eligibility.
/// This policy never provisions a group, Profile or Role, and never selects
/// a target or actor from a browser-supplied management group.
/// </summary>
public sealed class InvoiceOperationsRolePolicy(ICurrentActorStoredRoleMembership authority,
    IRepository<BillerHome> homes, IBillingProfiles profiles, IReadOnlyList<Guid> applications)
    : IEntitlementProvisioningPolicy
{
    public async Task<EntitlementProvisioningDecision> AuthorizeAsync(EntitlementProvisioningActor actor,
        EntitlementProvisioningTarget target, EntitlementProvisioningAction action, CancellationToken cancellationToken)
    {
        if (actor == null || target == null || actor.Application == Guid.Empty || actor.Subject == Guid.Empty
            || target.Subject == Guid.Empty || actor.Application != target.Application || actor.Subject == target.Subject
            || !applications.Contains(actor.Application) || target.Role != InvoiceOperationsRoles.Read
            || action is not (EntitlementProvisioningAction.Read or EntitlementProvisioningAction.Grant
                or EntitlementProvisioningAction.Revoke or EntitlementProvisioningAction.Reconcile))
            return EntitlementProvisioningDecision.Denied;

        try
        {
            EntitlementProvisioningDecision membership = await CurrentAdminAsync(actor, cancellationToken);
            if (membership != EntitlementProvisioningDecision.Allowed)
                return membership;

            EntitlementProvisioningDecision administrator = await EligibleAsync(new(actor.Application, actor.Subject),
                requireActiveProfile: true, cancellationToken);
            if (administrator != EntitlementProvisioningDecision.Allowed)
                return administrator;

            // A historical known same-group target may be reconciled to repair
            // only a previously committed operation receipt. The shared
            // ReconcileAsync primitive cannot assign/revoke the role.
            EntitlementProvisioningDecision eligible = await EligibleAsync(new(target.Application, target.Subject),
                requireActiveProfile: action != EntitlementProvisioningAction.Reconcile, cancellationToken);
            if (eligible != EntitlementProvisioningDecision.Allowed)
                return eligible;
            // Re-read stored authority again after the potentially slow Profile
            // checks. A caller whose admin role changed mid-check must not
            // receive a permitted outcome from a previous observation.
            return await CurrentAdminAsync(actor, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return EntitlementProvisioningDecision.Unavailable;
        }
    }

    private async Task<EntitlementProvisioningDecision> CurrentAdminAsync(EntitlementProvisioningActor actor,
        CancellationToken cancellationToken)
        => (await authority.CheckAsync(actor, InvoiceOperationsRoles.Admin, cancellationToken)) switch
        {
            CurrentActorStoredRoleOutcome.Member => EntitlementProvisioningDecision.Allowed,
            CurrentActorStoredRoleOutcome.Unavailable => EntitlementProvisioningDecision.Unavailable,
            _ => EntitlementProvisioningDecision.Denied,
        };

    private async Task<EntitlementProvisioningDecision> EligibleAsync(BillerAccount account,
        bool requireActiveProfile, CancellationToken cancellationToken)
    {
        // Do not call IBillerRegistration.CheckAsync, which may reserve a
        // BillerHome for a valid historical Profile. Authority administration
        // only reads a pre-existing explicit ownership record.
        BillerHome key = BillerHome.For(account);
        BillerHome? actual = await homes.RetrieveAsync(key.UserPrefix, BillerHome.BuildRowKey(account.UserId),
            cancellationToken: cancellationToken);
        if (actual == null || actual.BillerId != account.UserId || actual.ManagementGroupId != account.ApplicationId)
            return EntitlementProvisioningDecision.Denied;
        if (!requireActiveProfile)
            return EntitlementProvisioningDecision.Allowed;

        BillingProfileResult profile = await profiles.GetAsync(account, cancellationToken);
        return profile.Status switch
        {
            RegistrationStatus.Active when profile.Details != null => EntitlementProvisioningDecision.Allowed,
            RegistrationStatus.Unavailable => EntitlementProvisioningDecision.Unavailable,
            _ => EntitlementProvisioningDecision.Denied,
        };
    }
}
