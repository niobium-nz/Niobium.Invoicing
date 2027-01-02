using Microsoft.Extensions.Configuration;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceVerificationPresentationTests
{
    [TestMethod]
    public void All_deployments_and_legacy_hints_use_the_same_ordinary_mailbox_copy()
    {
        (string? Hint, string Expected)[] cases =
        [
            ("operator-assisted", "Check your email for a six-digit code. It expires in ten minutes."),
            ("check-mailbox", "Check your email for a six-digit code. It expires in ten minutes."),
            (null, "Check your email for a six-digit code. It expires in ten minutes."),
            ("", "Check your email for a six-digit code. It expires in ten minutes."),
            (" operator-assisted ", "Check your email for a six-digit code. It expires in ten minutes."),
            ("OPERATOR-ASSISTED", "Check your email for a six-digit code. It expires in ten minutes."),
            ("<unexpected-display-value>", "Check your email for a six-digit code. It expires in ten minutes."),
        ];
        foreach (string label in new[] { "fictional-a", "fictional-b", "test", "prod" })
        {
            foreach ((string? hint, string expected) in cases)
            {
                IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["INVOICING_DEPLOYMENT_ENVIRONMENT"] = label,
                        ["InvoiceVerificationPresentation:Hint"] = hint,
                    }).Build();
                Assert.AreEqual(expected, InvoiceVerificationPresentation.Read(configuration));
            }
        }
        Assert.AreEqual("Check your email for a six-digit code. It expires in ten minutes.",
            InvoiceVerificationPresentation.Read(null));
    }
}
