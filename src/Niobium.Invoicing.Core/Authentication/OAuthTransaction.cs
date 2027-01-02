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
    // 1: legacy browser, 2: admission, 3: refresh, 4: CIMD replay.
    private const int TypedBrowserVersion = 5;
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
            Version = TypedBrowserVersion,
            TransactionData = Encode(new StoredTransaction(request, Digest(browserSecret), OAuthTransactionState.Pending, 0, null, null)),
        };
    }

    internal StoredTransaction? ReadBrowser()
    {
        // A short-lived legacy browser or other record is not a typed delivery
        // transaction. Never reinterpret or migrate it during authentication.
        if (Version != TypedBrowserVersion || TransactionData is not { Length: > 0 and <= 16384 })
            return null;
        StoredTransaction? stored;
        try
        {
            using JsonDocument document = JsonDocument.Parse(TransactionData, new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = document.RootElement;
            // Version 5 explicitly represents all marker fields and all
            // nested authorization/grant fields. Never let deserialization
            // choose among duplicate, missing, case-variant or unknown members.
            if (!HasExactFields(root, "request", "browserDigest", "state", "attempts", "codeDigest", "grant", "application",
                    "emailChallenge", "emailDigest", "typedEmailDeliveryAccepted", "typedEmailDigest")
                || !IsIntegerToken(root.GetProperty("state")) || !IsIntegerToken(root.GetProperty("attempts"))
                || !HasExactFields(root.GetProperty("request"), "clientId", "redirectUri", "resource", "scope", "state", "codeChallenge")
                || (root.GetProperty("grant") is { ValueKind: not JsonValueKind.Null } grant
                    && !HasExactFields(grant, "subject", "biller", "managementGroup", "scope")))
                return null;
            stored = document.RootElement.Deserialize<StoredTransaction>(Codec);
        }
        catch (JsonException) { return null; }
        if (stored == null || stored.Request == null || !HasValidStoredRequest(stored.Request) || !Enum.IsDefined(stored.State) || stored.Attempts < 0 || stored.Attempts > 5
            || !IsDigest(stored.BrowserDigest) || stored.Application == Guid.Empty || stored.EmailChallenge != null || stored.EmailDigest != null
            || !HasValidState(stored)
            || (stored.TypedEmailDeliveryAccepted
                ? !IsDigest(stored.TypedEmailDigest)
                    || stored.State != OAuthTransactionState.Pending || stored.Application is not Guid app || app == Guid.Empty
                    || stored.Attempts is < 1 or > 5
                : stored.TypedEmailDigest != null))
            return null;
        return stored;
    }

    private static bool HasExactFields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        HashSet<string> fields = new(names, StringComparer.Ordinal);
        return !value.EnumerateObject().Any(field => !fields.Remove(field.Name)) && fields.Count == 0;
    }

    private static bool IsIntegerToken(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _);

    private static bool HasValidStoredRequest(OAuthAuthorizationRequest request)
    {
        // Reuse the pure admission predicates without looking up a new client
        // registration, redirect or resource. The original exact callback binding
        // is unchanged; a corrupted stored request cannot start authentication.
        InvoiceMcpScopes scopes = InvoiceMcpScopePolicy.Parse(request.Scope);
        return IsAuthorizationRequest(request) && OAuthEndpoint.IsHttpsIdentifier(request.RedirectUri)
            && OAuthEndpoint.IsHttpsIdentifier(request.Resource) && InvoiceMcpScopePolicy.Allows(scopes, scopes);
    }

    private static bool IsDigest(string? value)
        => IsHandle(value) && S256FinalCharacters.Contains(value![^1]);

    private static bool HasValidState(StoredTransaction stored)
    {
        if (stored.State == OAuthTransactionState.Pending)
            return stored.Grant == null && stored.CodeDigest == null
                && (stored.Attempts != 0 || stored.Application == null);
        if (stored.Attempts == 0 || stored.Grant is not { } grant
            || grant.Subject == Guid.Empty || grant.Biller == Guid.Empty || grant.ManagementGroup == Guid.Empty
            || !InvoiceMcpScopePolicy.Allows(InvoiceMcpScopePolicy.Parse(stored.Request.Scope), InvoiceMcpScopePolicy.Parse(grant.Scope))
            || (stored.Application != null && (stored.Application != grant.ManagementGroup || grant.Subject != grant.Biller)))
            return false;
        // These are the existing produced state shapes. Registration owns a
        // full same-app grant; only Authorized can carry a code digest.
        return stored.State switch
        {
            OAuthTransactionState.AwaitingRegistration or OAuthTransactionState.Registering or OAuthTransactionState.Cancelled
                => stored.Application == grant.ManagementGroup && grant.Subject == grant.Biller
                    && grant.Scope == stored.Request.Scope && stored.CodeDigest == null,
            OAuthTransactionState.Authorized => IsDigest(stored.CodeDigest),
            OAuthTransactionState.Redeemed => stored.CodeDigest == null,
            _ => false,
        };
    }

    internal OAuthTransaction Change(StoredTransaction stored, DateTimeOffset? expiresAt = null) => new()
    {
        Shard = Shard,
        HandleDigest = HandleDigest,
        ETag = ETag,
        ExpiresAt = expiresAt ?? ExpiresAt,
        Version = TypedBrowserVersion,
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

    internal static bool IsEmailIdentity(string? email) => email is { Length: > 0 and <= 50 }
        && email.All(c => Char.IsAscii(c) && !Char.IsWhiteSpace(c) && !Char.IsControl(c) && c is not ('|' or ':'));

    internal sealed record StoredTransaction(OAuthAuthorizationRequest Request, string BrowserDigest,
        OAuthTransactionState State, int Attempts, string? CodeDigest, OAuthBusinessGrant? Grant, Guid? Application = null,
        Guid? EmailChallenge = null, string? EmailDigest = null,
        bool TypedEmailDeliveryAccepted = false, string? TypedEmailDigest = null)
    {
        private string EmailBinding(string browserSecret, string email)
            => Digest($"typed-email-v1|{browserSecret}|{Application:D}|{email}");

        internal StoredTransaction WithEmail(string browserSecret, string email) => this with
        {
            EmailChallenge = null,
            EmailDigest = null,
            TypedEmailDeliveryAccepted = true,
            TypedEmailDigest = EmailBinding(browserSecret, email),
        };

        internal bool EmailMatches(string browserSecret, string email) => TypedEmailDeliveryAccepted
            && TypedEmailDigest is { } expected && IsEmailIdentity(email)
            && FixedEquals(expected, EmailBinding(browserSecret, email));

        internal bool MatchesBrowser(string secret) => IsHandle(secret) && FixedEquals(BrowserDigest, Digest(secret));

        internal bool MatchesAuthorizationCode(string code) => CodeDigest is { } digest && FixedEquals(digest, Digest(code));

        internal bool MatchesProof(string verifier) => FixedEquals(Request.CodeChallenge, Digest(verifier));
    }
}
