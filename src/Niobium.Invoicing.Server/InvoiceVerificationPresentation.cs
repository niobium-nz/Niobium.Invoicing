using Microsoft.Extensions.Configuration;

namespace Niobium.Invoicing.Server;

/// <summary>Same ordinary verification copy for every configured Identity deployment.</summary>
internal static class InvoiceVerificationPresentation
{
    internal const string MailboxInstruction = "Check your email for a six-digit code. It expires in ten minutes.";

    // Historical display settings are intentionally ignored. They cannot
    // select inspection, delivery mode, authority or a different user hint.
    internal static string Read(IConfiguration? _) => MailboxInstruction;
}
