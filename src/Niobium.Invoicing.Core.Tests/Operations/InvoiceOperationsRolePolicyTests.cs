using Moq;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Operations;

namespace Niobium.Invoicing.Core.Tests.Operations;

[TestClass]
public sealed class InvoiceOperationsRolePolicyTests
{
    private sealed class Fixture
    {
        public readonly Guid Group = Guid.NewGuid();
        public readonly Guid Administrator = Guid.NewGuid();
        public readonly Guid Recipient = Guid.NewGuid();
        public readonly Mock<ICurrentActorStoredRoleMembership> Authority = new(MockBehavior.Strict);
        public readonly Mock<IRepository<BillerHome>> Homes = new(MockBehavior.Strict);
        public readonly Mock<IBillingProfiles> Profiles = new(MockBehavior.Strict);
        public readonly BillerRegistration Business = new()
        {
            BusinessName = "Synthetic", Currency = "NZD", Culture = "en-NZ", TimeZone = "Pacific/Auckland",
        };
        public EntitlementProvisioningActor Actor => new(Group, Administrator);
        public EntitlementProvisioningTarget Target => new(Group, Recipient, InvoiceOperationsRoles.Read);
        public InvoiceOperationsRolePolicy Policy => new(Authority.Object, Homes.Object, Profiles.Object, [Group]);

        public void Member(CurrentActorStoredRoleOutcome status = CurrentActorStoredRoleOutcome.Member)
            => Authority.Setup(r => r.CheckAsync(Actor, InvoiceOperationsRoles.Admin, default)).ReturnsAsync(status);

        public void Active(Guid subject, BillerHome? row = null, RegistrationStatus status = RegistrationStatus.Active,
            bool readProfile = true)
        {
            BillerAccount account = new(Group, subject);
            BillerHome key = BillerHome.For(account);
            Homes.Setup(r => r.RetrieveAsync(key.UserPrefix, BillerHome.BuildRowKey(subject), null, default))
                .ReturnsAsync(row ?? key);
            if (readProfile)
                Profiles.Setup(r => r.GetAsync(account, default))
                    .ReturnsAsync(new BillingProfileResult(status, status == RegistrationStatus.Active ? Business : null));
        }
    }

    [TestMethod]
    [DataRow(EntitlementProvisioningAction.Read)]
    [DataRow(EntitlementProvisioningAction.Grant)]
    [DataRow(EntitlementProvisioningAction.Revoke)]
    public async Task Only_existing_same_group_active_billers_and_current_admin_are_allowed(EntitlementProvisioningAction action)
    {
        Fixture f = new();
        f.Member();
        f.Active(f.Administrator);
        f.Active(f.Recipient);
        Assert.AreEqual(EntitlementProvisioningDecision.Allowed,
            await f.Policy.AuthorizeAsync(f.Actor, f.Target, action, default));
        f.Authority.Verify(r => r.CheckAsync(f.Actor, InvoiceOperationsRoles.Admin, default), Times.Exactly(2));
        f.Homes.VerifyAll(); f.Profiles.VerifyAll();
        f.Homes.VerifyNoOtherCalls(); f.Profiles.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Wrong_group_admin_target_self_or_unknown_role_denied_before_any_IO()
    {
        Fixture f = new();
        foreach (EntitlementProvisioningTarget target in new[] {
            f.Target with { Application = Guid.NewGuid() },
            f.Target with { Subject = f.Administrator },
            f.Target with { Role = InvoiceOperationsRoles.Admin },
            f.Target with { Role = "USER" },
        })
            Assert.AreEqual(EntitlementProvisioningDecision.Denied,
                await f.Policy.AuthorizeAsync(f.Actor,target,EntitlementProvisioningAction.Grant,default));
        f.Authority.VerifyNoOtherCalls(); f.Homes.VerifyNoOtherCalls(); f.Profiles.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Removed_admin_never_reads_target_and_uncertain_membership_is_unavailable()
    {
        Fixture f = new();
        f.Member(CurrentActorStoredRoleOutcome.NotMember);
        Assert.AreEqual(EntitlementProvisioningDecision.Denied,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Revoke,default));
        f.Member(CurrentActorStoredRoleOutcome.Unavailable);
        Assert.AreEqual(EntitlementProvisioningDecision.Unavailable,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Revoke,default));
        f.Homes.VerifyNoOtherCalls(); f.Profiles.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Admin_revoked_during_slow_eligibility_check_denies_without_stale_grant()
    {
        Fixture f = new();
        f.Authority.SetupSequence(r => r.CheckAsync(f.Actor,InvoiceOperationsRoles.Admin,default))
            .ReturnsAsync(CurrentActorStoredRoleOutcome.Member).ReturnsAsync(CurrentActorStoredRoleOutcome.NotMember);
        f.Active(f.Administrator);
        f.Active(f.Recipient);
        Assert.AreEqual(EntitlementProvisioningDecision.Denied,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Grant,default));
    }

    [TestMethod]
    public async Task Historical_same_group_target_allows_receipt_only_reconciliation_not_new_role_change()
    {
        Fixture f = new();
        f.Member(); f.Active(f.Administrator);
        f.Active(f.Recipient, status: RegistrationStatus.Missing);
        Assert.AreEqual(EntitlementProvisioningDecision.Denied,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Revoke,default));
        Assert.AreEqual(EntitlementProvisioningDecision.Allowed,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Reconcile,default));
        f.Profiles.Verify(r => r.GetAsync(new(f.Group,f.Recipient),default),Times.Once);
    }

    [TestMethod]
    public async Task Existing_profile_cannot_bootstrap_a_missing_reservation_and_foreign_target_cannot_be_read()
    {
        Fixture f = new();
        f.Member(); f.Active(f.Administrator);
        string prefix = BillerHome.BuildRowKey(f.Recipient)[..8];
        f.Homes.Setup(r => r.RetrieveAsync(prefix,BillerHome.BuildRowKey(f.Recipient),null,default))
            .ReturnsAsync((BillerHome?)null);
        Assert.AreEqual(EntitlementProvisioningDecision.Denied,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Grant,default));
        f.Profiles.Verify(r => r.GetAsync(new(f.Group,f.Recipient),default),Times.Never);
        f.Homes.Setup(r => r.RetrieveAsync(prefix,BillerHome.BuildRowKey(f.Recipient),null,default))
            .ReturnsAsync(BillerHome.For(new(Guid.NewGuid(),f.Recipient)));
        Assert.AreEqual(EntitlementProvisioningDecision.Denied,
            await f.Policy.AuthorizeAsync(f.Actor,f.Target,EntitlementProvisioningAction.Read,default));
        f.Profiles.Verify(r => r.GetAsync(new(f.Group,f.Recipient),default),Times.Never);
    }
}
