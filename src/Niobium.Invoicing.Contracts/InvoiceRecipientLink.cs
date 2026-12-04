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
