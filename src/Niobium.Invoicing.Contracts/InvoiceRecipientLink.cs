using System.Security.Cryptography;
using System.Text;

namespace Niobium.Invoicing;

/// <summary>Committed metadata for a managed recipient link, excluding the bearer token.</summary>
public sealed record InvoiceRecipientLink(Guid Generation, int KeyVersion, string TokenDigest,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt = null)
{
    private const string TokenPrefix = "v3.";
    private const int HexDigestLength = 64;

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

        byte[] supplied = SHA256.HashData(Encoding.ASCII.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(supplied, Convert.FromHexString(TokenDigest));
    }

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
