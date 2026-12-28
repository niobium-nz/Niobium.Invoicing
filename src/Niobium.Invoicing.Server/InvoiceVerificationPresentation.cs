using Microsoft.Extensions.Configuration;

namespace Niobium.Invoicing.Server;

/// <summary>Fixed display copy for the owning Identity service's configured verification presentation.</summary>
internal static class InvoiceVerificationPresentation
{
    internal const string Setting = "InvoiceVerificationPresentation:Hint";
    internal const string OperatorInstruction = "No email is sent in TEST. Contact your verification operator for assistance.";
    internal const string MailboxInstruction = "Check your email for an eight-digit code. It expires in ten minutes.";
    internal const string NeutralInstruction = "Follow the verification instructions provided by your sign-in service.";

    internal static string Read(IConfiguration? configuration) => configuration?[Setting] switch
    {
        "operator-assisted" => OperatorInstruction,
        "check-mailbox" => MailboxInstruction,
        _ => NeutralInstruction,
    };
}
