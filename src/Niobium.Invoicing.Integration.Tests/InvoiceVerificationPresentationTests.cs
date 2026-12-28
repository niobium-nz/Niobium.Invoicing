using Microsoft.Extensions.Configuration;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceVerificationPresentationTests
{
    [TestMethod]
    public void Only_explicit_known_hint_selects_fixed_display_copy_regardless_of_deployment_label()
    {
        (string? Hint, string Expected)[] cases =
        [
            ("operator-assisted", "No email is sent in TEST. Contact your verification operator for assistance."),
            ("check-mailbox", "Check your email for an eight-digit code. It expires in ten minutes."),
            (null, "Follow the verification instructions provided by your sign-in service."),
            ("", "Follow the verification instructions provided by your sign-in service."),
            (" operator-assisted ", "Follow the verification instructions provided by your sign-in service."),
            ("OPERATOR-ASSISTED", "Follow the verification instructions provided by your sign-in service."),
            ("<unexpected-display-value>", "Follow the verification instructions provided by your sign-in service."),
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
        Assert.AreEqual("Follow the verification instructions provided by your sign-in service.",
            InvoiceVerificationPresentation.Read(null));
    }
}
