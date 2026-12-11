using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Niobium.Invoicing.Authentication;

public sealed record OAuthAuthorizationRequest(string ClientId, string RedirectUri, string Resource,
    string Scope, string State, string CodeChallenge);

public sealed record OAuthBusinessGrant(Guid Subject, Guid Biller, Guid ManagementGroup, string Scope);

public sealed record OAuthLoginTicket(string Transaction, string BrowserSecret, string Csrf, DateTimeOffset ExpiresAt);

public enum OAuthTransactionState
{
    Pending,
    Authorized,
    Redeemed,
}

/// <summary>Owns the stored representation of a short-lived, browser-bound authorization transaction.</summary>
public sealed class OAuthTransaction
{
    private static readonly JsonSerializerOptions Codec = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8,
    };
    private const int SchemaVersion = 1;

    [EntityKey(EntityKeyKind.PartitionKey)]
    public string Shard { get; private init; } = String.Empty;

    [EntityKey(EntityKeyKind.RowKey)]
    public string HandleDigest { get; private init; } = String.Empty;

    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get; private init;
    }

    public DateTimeOffset ExpiresAt
    {
        get; private init;
    }

    public int Version
    {
        get; private init;
    }

    public string TransactionData { get; private init; } = String.Empty;

    public static bool IsHandle(string? value) => value is { Length: 43 }
        && value.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public static StorageKey Key(string transaction)
    {
        if (!IsHandle(transaction))
            throw new ArgumentException("Invalid authorization transaction handle.", nameof(transaction));
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transaction)));
        return new StorageKey(digest[..2], digest);
    }

    public static string NewHandle() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Csrf(string transaction, string browserSecret)
        => Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(browserSecret), Encoding.UTF8.GetBytes("login:" + transaction)));

    public static bool IsVerifier(string? value) => value is { Length: >= 43 and <= 128 }
        && value.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~');

    public static string ProofChallenge(string verifier) => Digest(verifier);

    internal static OAuthTransaction Capture(string transaction, string browserSecret,
        OAuthAuthorizationRequest request, DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (String.IsNullOrWhiteSpace(request.ClientId) || request.ClientId.Length > 128
            || String.IsNullOrWhiteSpace(request.RedirectUri) || request.RedirectUri.Length > 2048
            || String.IsNullOrWhiteSpace(request.Resource) || request.Resource.Length > 2048
            || String.IsNullOrWhiteSpace(request.Scope) || request.Scope.Length > 1024
            || String.IsNullOrWhiteSpace(request.State) || request.State.Length > 1024
            || !IsHandle(request.CodeChallenge) || !IsHandle(browserSecret))
            throw new ArgumentException("Invalid authorization request.", nameof(request));

        StorageKey key = Key(transaction);
        return new OAuthTransaction
        {
            Shard = key.PartitionKey,
            HandleDigest = key.RowKey,
            ExpiresAt = expiresAt,
            Version = SchemaVersion,
            TransactionData = Encode(new StoredTransaction(request, Digest(browserSecret), OAuthTransactionState.Pending, 0, null, null)),
        };
    }

    internal StoredTransaction Read()
    {
        if (Version != SchemaVersion || TransactionData.Length is 0 or > 16384)
            throw new InvalidDataException("Invalid authorization transaction representation.");
        StoredTransaction stored = JsonSerializer.Deserialize<StoredTransaction>(TransactionData, Codec)
            ?? throw new InvalidDataException("Missing authorization transaction.");
        if (stored.Request == null || !Enum.IsDefined(stored.State) || stored.Attempts < 0 || stored.Attempts > 5
            || !IsHandle(stored.BrowserDigest))
            throw new InvalidDataException("Invalid authorization transaction state.");
        return stored;
    }

    internal OAuthTransaction Change(StoredTransaction stored, DateTimeOffset? expiresAt = null) => new()
    {
        Shard = Shard,
        HandleDigest = HandleDigest,
        ETag = ETag,
        ExpiresAt = expiresAt ?? ExpiresAt,
        Version = SchemaVersion,
        TransactionData = Encode(stored),
    };

    internal static bool MatchesDigest(string expected, string supplied)
        => FixedEquals(expected, Digest(supplied));

    internal static bool FixedEquals(string expected, string supplied)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));

    internal static string Digest(string value) => Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Encode(StoredTransaction stored)
    {
        string value = JsonSerializer.Serialize(stored, Codec);
        return value.Length <= 16384 ? value : throw new InvalidDataException("Authorization transaction exceeds its size limit.");
    }

    internal sealed record StoredTransaction(OAuthAuthorizationRequest Request, string BrowserDigest,
        OAuthTransactionState State, int Attempts, string? CodeDigest, OAuthBusinessGrant? Grant);
}
