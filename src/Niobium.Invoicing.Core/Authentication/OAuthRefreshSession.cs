using System.Text.Json;

namespace Niobium.Invoicing.Authentication;

public sealed partial class OAuthTransaction
{
    // Separate key space and codec. Browser secrets, PKCE and callback state stay on the short-lived login row.
    internal const int RefreshVersion = 3;
    private const string RefreshPrefix = "r1.";

    internal sealed record RefreshSession(string ClientId, string RedirectUri, string Resource, OAuthBusinessGrant Grant,
        DateTimeOffset Deadline, string CurrentDigest, string? BindingFingerprint = null);

    private static StorageKey RefreshKey(string family)
    {
        StorageKey key = Key(family);
        return new StorageKey(key.PartitionKey, "refresh-" + key.RowKey);
    }

    internal static OAuthTransaction StartRefresh(OAuthRedeemedCode code, string redirectUri, DateTimeOffset now,
        InvoiceMcpOAuthTokenService tokens, byte[] clientDigest, out string token)
    {
        string family = NewHandle();
        StorageKey key = RefreshKey(family);
        RefreshSession session = new(code.ClientId, redirectUri, code.Resource, code.Grant, now.AddDays(90), String.Empty);
        OAuthTransaction row = new()
        {
            Shard = key.PartitionKey,
            HandleDigest = key.RowKey,
        };
        return row.RotateRefresh(session, family, now, tokens, clientDigest, out token);
    }

    // A valid MAC distinguishes replay of a spent token from a forged nonce. Authenticate before storage I/O.
    internal static StorageKey? FindRefreshKey(string token, string clientId, byte[] clientDigest,
        InvoiceMcpOAuthTokenService tokens, out string family)
    {
        family = String.Empty;
        if (token.Length != RefreshPrefix.Length + 3 * HandleLength + 2 || !token.StartsWith(RefreshPrefix, StringComparison.Ordinal))
            return null;
        string[] parts = token.Split('.');
        if (parts.Length != 4 || !IsHandle(parts[1]) || !IsHandle(parts[2]) || !IsHandle(parts[3]))
            return null;
        string proof = RefreshProof(token[..^(HandleLength + 1)], clientId, clientDigest, tokens);
        if (!FixedEquals(proof, parts[3]))
            return null;
        family = parts[1];
        return RefreshKey(family);
    }

    private static string RefreshProof(string handle, string clientId, byte[] clientDigest, InvoiceMcpOAuthTokenService tokens)
        => Base64Url(tokens.SignRefresh(JsonSerializer.Serialize(new[]
        {
            tokens.Issuer, tokens.Resource, clientId, Convert.ToHexString(clientDigest), handle,
        })));

    internal RefreshSession ReadRefresh()
    {
        if (Version != RefreshVersion || TransactionData.Length is 0 or > 16384)
            throw new InvalidDataException("Invalid refresh session representation.");
        RefreshSession? session = JsonSerializer.Deserialize<RefreshSession>(TransactionData, Codec);
        if (session?.Grant == null || !IsHandle(session.CurrentDigest) || session.Deadline < ExpiresAt
            || session.BindingFingerprint != null && !IsHandle(session.BindingFingerprint))
            throw new InvalidDataException("Invalid refresh session.");
        return session;
    }

    internal static bool IsCurrent(RefreshSession session, string token) => FixedEquals(session.CurrentDigest, Digest(token));

    internal static bool IsRefreshFamilyKey(StorageKey key)
        => key.PartitionKey is { Length: 2 } && key.RowKey is { Length: 72 } row
            && row.StartsWith("refresh-", StringComparison.Ordinal)
            && row.AsSpan(8, 2).SequenceEqual(key.PartitionKey.AsSpan())
            && row[8..].All(character => Char.IsAsciiDigit(character) || character is >= 'A' and <= 'F');

    // The token proof already binds the client credential and signing authority.
    // Record a separate HMAC domain marker so future families can be classified
    // without the raw presented token. Existing v3 rows lack this optional field.
    private static string BindingFingerprint(string clientId, byte[] clientDigest, InvoiceMcpOAuthTokenService tokens)
        => RefreshProof("refresh-family-binding-v1", clientId, clientDigest, tokens);

    internal static bool? MatchesRefreshBinding(RefreshSession session, byte[] clientDigest, InvoiceMcpOAuthTokenService tokens)
        => session.BindingFingerprint is { } recorded
            ? FixedEquals(recorded, BindingFingerprint(session.ClientId, clientDigest, tokens)) : null;

    internal OAuthTransaction RotateRefresh(RefreshSession session, string family, DateTimeOffset now,
        InvoiceMcpOAuthTokenService tokens, byte[] clientDigest, out string token)
    {
        string handle = RefreshPrefix + family + "." + NewHandle();
        token = handle + "." + RefreshProof(handle, session.ClientId, clientDigest, tokens);
        DateTimeOffset idleExpiry = now.AddDays(30);
        return new OAuthTransaction
        {
            Shard = Shard,
            HandleDigest = HandleDigest,
            ETag = ETag,
            Version = RefreshVersion,
            ExpiresAt = idleExpiry < session.Deadline ? idleExpiry : session.Deadline,
            TransactionData = JsonSerializer.Serialize(session with
            {
                CurrentDigest = Digest(token),
                BindingFingerprint = BindingFingerprint(session.ClientId, clientDigest, tokens),
            }, Codec),
        };
    }

    internal OAuthTransaction RevokeRefresh(DateTimeOffset now) => new()
    {
        Shard = Shard,
        HandleDigest = HandleDigest,
        ETag = ETag,
        Version = RefreshVersion,
        ExpiresAt = now,
        TransactionData = "{}",
    };
}
