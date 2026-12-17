using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Niobium.Invoicing.Authentication;

public sealed record OAuthAuthorizationRequest(string ClientId, string RedirectUri, string Resource,
    string Scope, string State, string CodeChallenge);

public sealed record OAuthBusinessGrant(Guid Subject, Guid Biller, Guid ManagementGroup, string Scope);

/// <summary>The client, resource and grant recovered by successfully redeeming a stored code.</summary>
public sealed class OAuthRedeemedCode
{
    internal OAuthRedeemedCode(string clientId, string resource, OAuthBusinessGrant grant)
    {
        ClientId = clientId;
        Resource = resource;
        Grant = grant;
    }

    public string ClientId
    {
        get;
    }
    public string Resource
    {
        get;
    }
    public OAuthBusinessGrant Grant
    {
        get;
    }
}

public sealed record OAuthLoginTicket(string Transaction, string BrowserSecret, string Csrf, DateTimeOffset ExpiresAt);

public enum OAuthLoginAction
{
    Password,
    RequestEmail,
    VerifyEmail,
}

public sealed record OAuthLoginAttempt(OAuthAuthorizationRequest Request, int Number);

public enum OAuthTransactionState
{
    Pending,
    Authorized,
    Redeemed,
    AwaitingRegistration,
    Registering,
    Cancelled,
}

public enum RegistrationAction
{
    Inspect,
    Submit,
    Cancel,
}

public sealed record OAuthRegistration(OAuthAuthorizationRequest Request, OAuthBusinessGrant Grant, int Attempt);

/// <summary>Owns the stored representation of a short-lived, browser-bound authorization transaction.</summary>
public sealed partial class OAuthTransaction
{
    private static readonly JsonSerializerOptions Codec = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8,
    };
    private const int SchemaVersion = 1;
    private const int AdmissionVersion = 2;
    private const int HandleLength = 43;
    private const int AuthorizationCodeLength = 2 * HandleLength + 1;
    private const char AuthorizationCodeSeparator = '.';
    // A base64url-encoded SHA-256 digest has two zero bits in its last character.
    private const string S256FinalCharacters = "AEIMQUYcgkosw048";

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

    private static bool IsHandle(string? value) => value is { Length: HandleLength }
        && value.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public static StorageKey Key(string transaction)
    {
        if (!IsHandle(transaction))
            throw new ArgumentException("Invalid authorization transaction handle.", nameof(transaction));
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transaction)));
        return new StorageKey(digest[..2], digest);
    }

    internal static StorageKey? FindTransactionKey(string transaction)
        => IsHandle(transaction) ? Key(transaction) : null;

    internal static StorageKey AdmissionKey(string clientId)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId)));
        return new StorageKey(digest[..2], "admission-" + digest);
    }

    internal static string RetentionShard(DateTimeOffset time)
        => (time.UtcTicks / TimeSpan.TicksPerMinute % 256).ToString("X2", CultureInfo.InvariantCulture);

    internal static OAuthTransaction StartAdmission(StorageKey key, DateTimeOffset windowEnd) => new()
    {
        Shard = key.PartitionKey,
        HandleDigest = key.RowKey,
        ExpiresAt = windowEnd,
        Version = AdmissionVersion,
        TransactionData = "1",
    };

    internal OAuthTransaction? ReserveAdmission(DateTimeOffset now, DateTimeOffset windowEnd, int maximum)
    {
        if (Version != AdmissionVersion || !Int32.TryParse(TransactionData, NumberStyles.None, CultureInfo.InvariantCulture, out int used) || used < 1)
            throw new InvalidDataException("Invalid authorization admission window.");
        bool expired = ExpiresAt <= now;
        if (!expired && used >= maximum)
            return null;
        return new OAuthTransaction
        {
            Shard = Shard,
            HandleDigest = HandleDigest,
            ETag = ETag,
            ExpiresAt = expired ? windowEnd : ExpiresAt,
            Version = AdmissionVersion,
            TransactionData = (expired ? 1 : used + 1).ToString(CultureInfo.InvariantCulture),
        };
    }

    internal static StorageKey? FindAuthorizationCodeKey(string code)
    {
        if (code is not { Length: AuthorizationCodeLength } || code[HandleLength] != AuthorizationCodeSeparator)
            return null;

        string transaction = code[..HandleLength];
        return IsHandle(code[(HandleLength + 1)..]) ? FindTransactionKey(transaction) : null;
    }

    private static string NewHandle() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Csrf(string transaction, string browserSecret)
        => Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(browserSecret), Encoding.UTF8.GetBytes("login:" + transaction)));

    internal static bool MatchesLoginProof(string transaction, string browserSecret, string csrf)
        => IsHandle(transaction) && IsHandle(browserSecret) && IsHandle(csrf)
            && FixedEquals(Csrf(transaction, browserSecret), csrf);

    internal static bool IsVerifier(string? value) => value is { Length: >= 43 and <= 128 }
        && value.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~');

    internal static bool IsAuthorizationRequest(OAuthAuthorizationRequest request) => !String.IsNullOrWhiteSpace(request.ClientId)
        && request.ClientId.Length <= 128
        && !String.IsNullOrWhiteSpace(request.RedirectUri) && request.RedirectUri.Length <= 2048
        && !String.IsNullOrWhiteSpace(request.Resource) && request.Resource.Length <= 2048
        && !String.IsNullOrWhiteSpace(request.Scope) && request.Scope.Length <= 1024
        && !String.IsNullOrWhiteSpace(request.State) && request.State.Length <= 1024
        && IsHandle(request.CodeChallenge) && S256FinalCharacters.Contains(request.CodeChallenge[^1]);

    internal static OAuthTransaction Capture(OAuthAuthorizationRequest request, DateTimeOffset expiresAt,
        out OAuthLoginTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsAuthorizationRequest(request))
            throw new ArgumentException("Invalid authorization request.", nameof(request));

        string transaction = NewHandle();
        string browserSecret = NewHandle();
        StorageKey key = Key(transaction);
        ticket = new OAuthLoginTicket(transaction, browserSecret, Csrf(transaction, browserSecret), expiresAt);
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

    internal OAuthTransaction CaptureAuthorizationCode(StoredTransaction authorized, string transaction,
        DateTimeOffset expiresAt, out string code)
    {
        code = transaction + AuthorizationCodeSeparator + NewHandle();
        return Change(authorized with
        {
            CodeDigest = Digest(code),
        }, expiresAt);
    }

    internal OAuthTransaction ClearAuthorizationCode(StoredTransaction redeemed) => Change(redeemed with
    {
        CodeDigest = null,
    });

    private static bool FixedEquals(string expected, string supplied)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));

    private static string Digest(string value) => Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Encode(StoredTransaction stored)
    {
        string value = JsonSerializer.Serialize(stored, Codec);
        return value.Length <= 16384 ? value : throw new InvalidDataException("Authorization transaction exceeds its size limit.");
    }

    internal sealed record StoredTransaction(OAuthAuthorizationRequest Request, string BrowserDigest,
        OAuthTransactionState State, int Attempts, string? CodeDigest, OAuthBusinessGrant? Grant, Guid? Application = null,
        Guid? EmailChallenge = null, string? EmailDigest = null)
    {
        internal StoredTransaction WithEmail(string browserSecret, string email, Guid challenge) => this with
        {
            EmailChallenge = challenge,
            EmailDigest = Digest($"{browserSecret}|{Application:D}|{email}|{challenge:N}"),
        };

        internal Guid? EmailFor(string browserSecret, string email) => EmailDigest is { } expected && EmailChallenge is Guid id
            && FixedEquals(expected, Digest($"{browserSecret}|{Application:D}|{email}|{id:N}")) ? id : null;

        internal bool MatchesBrowser(string secret) => IsHandle(secret) && FixedEquals(BrowserDigest, Digest(secret));

        internal bool MatchesAuthorizationCode(string code) => CodeDigest is { } digest && FixedEquals(digest, Digest(code));

        internal bool MatchesProof(string verifier) => FixedEquals(Request.CodeChallenge, Digest(verifier));
    }
}
