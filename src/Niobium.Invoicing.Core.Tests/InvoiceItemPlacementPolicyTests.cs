using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Core.Tests;

[TestClass]
public sealed class InvoiceItemPlacementPolicyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void New_placement_uses_explicit_ordinary_policy_and_always_isolates_reviewed_operations(bool ordinaryScoped)
    {
        int ordinaryCalls = 0;
        InvoiceItemPlacementPolicy policy = new(() =>
        {
            ordinaryCalls++;
            return ordinaryScoped;
        });
        Assert.AreEqual(InvoiceItemLayout.BillerScoped, policy.SelectNew(InvoiceItemCreationIntent.ReviewedOperation));
        Assert.AreEqual(0, ordinaryCalls, "Reviewed issuance must not consult a pilot or fall back to legacy.");
        Assert.AreEqual(ordinaryScoped ? InvoiceItemLayout.BillerScoped : InvoiceItemLayout.Legacy,
            policy.SelectNew(InvoiceItemCreationIntent.Ordinary));
        Assert.AreEqual(1, ordinaryCalls);
        Assert.AreEqual(InvoiceItemLayout.Legacy,
            InvoiceItemPlacementPolicy.LegacyOrdinary.SelectNew(InvoiceItemCreationIntent.Ordinary));
    }
}
