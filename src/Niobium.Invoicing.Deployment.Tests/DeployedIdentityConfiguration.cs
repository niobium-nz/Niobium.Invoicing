namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private static Guid FirstApplication => Guid.ParseExact(Required("TEST_IDENTITY_APPLICATION_ID"), "D");

    // One registered group is sufficient. Exercise a real second group when
    // present, and always check rejection of an unknown group.
    private static Guid? OtherApplication
    {
        get
        {
            string? extra = Environment.GetEnvironmentVariable("TEST_IDENTITY_ADDITIONAL_APPLICATION_IDS");
            if (String.IsNullOrEmpty(extra))
                return null;
            Guid second = Guid.ParseExact(extra.Split(',')[0].Trim(), "D");
            Assert.IsTrue(second != FirstApplication && second != Guid.Empty);
            return second;
        }
    }

}
