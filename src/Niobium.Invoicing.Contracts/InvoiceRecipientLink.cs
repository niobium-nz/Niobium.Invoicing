using System.Security.Cryptography;
using System.Text;

namespace Niobium.Invoicing;

/// <summary>Committed metadata for a managed recipient link, excluding the bearer token.</summary>
public sealed record InvoiceRecipientLink(Guid Generation, int KeyVersion, string TokenDigest,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt = null)
{
    private const string CredentialVersion = "v3";
    private const string TokenPrefix = CredentialVersion + ".";
    private const int HexDigestLength = 64;
    private const int SigningKeyLength = 32;

    /// <summary>Creates link metadata from the invoice identity and the selected signing secret.</summary>
    public static InvoiceRecipientLink? Create(Invoice invoice, Guid generation, int keyVersion, string? signingSecret,
        DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        string? token = EncodeToken(invoice, generation, keyVersion, signingSecret);
        if (token == null)
            return null;

        InvoiceRecipientLink link = new(generation, keyVersion, Convert.ToHexStringLower(HashToken(token)), issuedAt, expiresAt);
        return link.IsValid() ? link : null;
    }

    /// <summary>Recreates the original token when the signing secret matches the committed digest.</summary>
    public string? RecreateToken(Invoice invoice, string? signingSecret)
    {
        string? token = EncodeToken(invoice, Generation, KeyVersion, signingSecret);
        return Authorizes(token, IssuedAt) ? token : null;
    }

    internal bool IsValid() => Generation != Guid.Empty && KeyVersion > 0
        && TokenDigest is { Length: HexDigestLength } && IsLowerHex(TokenDigest)
        && IssuedAt != default && IssuedAt.Offset == TimeSpan.Zero
        && ExpiresAt.Offset == TimeSpan.Zero && ExpiresAt > IssuedAt
        && (RevokedAt is not { } revoked || (revoked.Offset == TimeSpan.Zero && revoked >= IssuedAt));

    public bool Authorizes(string? token, DateTimeOffset now)
    {
        if (!IsValid() || RevokedAt.HasValue || now < IssuedAt || now >= ExpiresAt
            || token == null || token.Length != TokenPrefix.Length + HexDigestLength
            || !token.StartsWith(TokenPrefix, StringComparison.Ordinal)
            || !IsLowerHex(token.AsSpan(TokenPrefix.Length)))
            return false;

        return CryptographicOperations.FixedTimeEquals(HashToken(token), Convert.FromHexString(TokenDigest));
    }

    private static string? EncodeToken(Invoice invoice, Guid generation, int keyVersion, string? signingSecret)
    {
        Span<byte> secretBytes = stackalloc byte[SigningKeyLength];
        try
        {
            if (keyVersion <= 0 || signingSecret is not { Length: 44 }
                || !Convert.TryFromBase64String(signingSecret, secretBytes, out int length) || length != secretBytes.Length)
                return null;

            string identity = FormattableString.Invariant(
                $"Niobium.Invoicing:managed-recipient-link:{CredentialVersion}|{keyVersion}|{invoice.Tenant:D}|{invoice.Biller:D}|{invoice.GetID()}|{generation:D}");
            return TokenPrefix + Convert.ToHexStringLower(HMACSHA256.HashData(secretBytes, Encoding.UTF8.GetBytes(identity)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    private static byte[] HashToken(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    private static bool IsLowerHex(ReadOnlySpan<char> text)
    {
        foreach (char value in text)
            if (value is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        return true;
    }
}

public enum InvoiceRecipientLinkAction
{
    Revoke = 1, Replace = 2
}

public sealed record InvoiceRecipientLinkChange(Guid Operation, Guid ExpectedGeneration,
    InvoiceRecipientLinkAction Action, Guid Actor, string Reason, DateTimeOffset At, string? Endpoint)
{
    public bool Describes(Guid biller, InvoiceRecipientLinkDetails link) =>
        biller != Guid.Empty && Actor == biller && Operation != Guid.Empty && ExpectedGeneration != Guid.Empty
        && At != default && At.Offset == TimeSpan.Zero && !String.IsNullOrWhiteSpace(Reason)
        && Reason.Length <= 500 && Reason == Reason.Trim()
        && (Action switch
        {
            InvoiceRecipientLinkAction.Revoke => ExpectedGeneration == link.Generation && link.RevokedAt == At && Endpoint == null,
            InvoiceRecipientLinkAction.Replace => ExpectedGeneration != link.Generation
                && link.IssuedAt == At && link.RevokedAt == null && IsShareEndpoint(Endpoint),
            _ => false
        });

    /// <summary>Formats a verified replacement token with the recorded share endpoint.</summary>
    public string BuildShareUrl(Invoice invoice, string token)
        => FormattableString.Invariant($"{Endpoint}/{invoice.Biller}/invoices/{invoice.GetID()}?token={Uri.EscapeDataString(token)}");

    public static bool IsShareEndpoint(string? endpoint) => endpoint is { Length: > 0 and <= 512 }
        && endpoint == endpoint.Trim() && !endpoint.EndsWith('/')
        && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps
        && !String.IsNullOrEmpty(uri.Host) && String.IsNullOrEmpty(uri.UserInfo)
        && String.IsNullOrEmpty(uri.Query) && String.IsNullOrEmpty(uri.Fragment);
}

public sealed record InvoiceRecipientLinkDetails(Guid Generation, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt);

public sealed record InvoiceRecipientLinkResult(InvoiceRecipientLinkDetails Link, string? Url);

public sealed class ChangeInvoiceRecipientLinkRequest
{
    public Guid Operation
    {
        get; set;
    }
    public Guid ExpectedGeneration
    {
        get; set;
    }
    public string Reason { get; set; } = String.Empty;
}
