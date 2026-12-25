using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Niobium.Invoicing.Authentication;

/// <summary>Only the stable published ChatGPT client is eligible in the initial prototype.</summary>
internal static class ChatGptCimd
{
    internal const string ClientId = "https://chatgpt.com/oauth/client.json";
    internal const string Callback = "https://chatgpt.com/connector_platform_oauth_redirect";
    internal const string KeySet = "https://chatgpt.com/oauth/jwks.json";
    internal const string Authentication = "private_key_jwt";
    internal const string Algorithm = "RS256";
    internal const string AssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    internal static HttpClient CreateTransport()
    {
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = ConnectAsync,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxResponseHeadersLength = 16,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        // These exact URLs are service policy, not derived from untrusted
        // client_id, JWT headers or arbitrary document URLs. Verify every DNS
        // result, and connect to the resolved IP, so no second DNS lookup can
        // introduce a local address. TLS still authenticates chatgpt.com.
        if (!String.Equals(context.DnsEndPoint.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase)
            || context.DnsEndPoint.Port != 443)
            throw new HttpRequestException("Unapproved CIMD destination.");
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("Unapproved CIMD DNS destination.");
        foreach (IPAddress address in addresses)
        {
            Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("CIMD destination unavailable.");
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return false;
        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // Reject non-routable, special-use, private, documentation, carrier
            // NAT and multicast space; notably cloud metadata/link-local.
            return b[0] is > 0 and < 224 and not 10 and not 127
                && !(b[0] == 100 && b[1] is >= 64 and <= 127)
                && !(b[0] == 169 && b[1] == 254)
                && !(b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16)
                && !(b[0] == 172 && b[1] is >= 16 and <= 31)
                && !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99))
                && !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100))
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || b[0] is < 0x20 or > 0x3f)
            return false;
        // Require ordinary global unicast; exclude special-purpose/transition
        // and documentation ranges rather than try routing embedded IPv4.
        return !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8))
            && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x3f && b[1] == 0xff);
    }
}

internal static class CimdJson
{
    internal static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
        if (Duplicate(document.RootElement))
        {
            document.Dispose();
            throw new InvalidDataException("Ambiguous client metadata or assertion.");
        }
        return document;
    }

    private static bool Duplicate(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty field in element.EnumerateObject())
                if (!names.Add(field.Name) || Duplicate(field.Value))
                    return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement value in element.EnumerateArray())
                if (Duplicate(value))
                    return true;
        }
        return false;
    }

    internal static byte[] DecodeBase64Url(string? text, int maximum)
    {
        if (text is null || text.Length == 0 || text.Length > maximum
            || !text.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            throw new InvalidDataException("Invalid compact assertion encoding.");
        string padded = text.Replace('-', '+').Replace('_', '/');
        padded += new String('=', (4 - padded.Length % 4) % 4);
        byte[] value = Convert.FromBase64String(padded);
        if (Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_') != text)
            throw new InvalidDataException("Noncanonical compact assertion encoding.");
        return value;
    }

    internal static string? StringField(JsonElement value, string name)
        => value.TryGetProperty(name, out JsonElement field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    internal static bool HasString(JsonElement value, string property, string match)
        => value.TryGetProperty(property, out JsonElement fields) && fields.ValueKind == JsonValueKind.Array
            && fields.EnumerateArray().All(field => field.ValueKind == JsonValueKind.String)
            && fields.EnumerateArray().Any(field => field.GetString() == match);
}

internal sealed class CimdRejectedException : Exception
{
    internal CimdRejectedException() : base("Trusted CIMD policy was rejected.")
    {
    }
}

internal sealed class CimdUnavailableException : Exception
{
    internal CimdUnavailableException() : base("Trusted CIMD metadata is unavailable.")
    {
    }
}

/// <summary>Only validated same-origin public keys; bounded cache and single-flight rollover.</summary>
internal sealed class CimdPublicKeyCache(HttpClient http, TimeProvider clock, TimeSpan? requestBudget = null) : IDisposable
{
    private static readonly string[] PrivateKeyFields = ["d", "p", "q", "dp", "dq", "qi", "oth"];
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumRefreshInterval = TimeSpan.FromSeconds(10);
    private readonly Lock gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private Snapshot? current;
    private Task<Snapshot>? inFlight;
    private DateTimeOffset lastAttempt = DateTimeOffset.MinValue;
    private volatile bool lastAttemptRejected;
    private bool disposed;

    private sealed record Snapshot(DateTimeOffset Expires, Dictionary<string, RSAParameters> Keys);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            shutdown.Cancel();
            shutdown.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    internal async Task<RSAParameters?> GetKeyAsync(string kid, CancellationToken cancellationToken)
    {
        Snapshot snapshot = await GetSnapshotAsync(false, cancellationToken);
        if (snapshot.Keys.TryGetValue(kid, out RSAParameters key))
            return Copy(key);
        snapshot = await GetSnapshotAsync(true, cancellationToken);
        return snapshot.Keys.TryGetValue(kid, out key) ? Copy(key) : null;
    }

    internal async Task<RSAParameters?> RefreshAfterSignatureMismatchAsync(string kid, CancellationToken cancellationToken)
    {
        Snapshot snapshot = await GetSnapshotAsync(true, cancellationToken);
        return snapshot.Keys.TryGetValue(kid, out RSAParameters key) ? Copy(key) : null;
    }

    internal async Task ValidateRegistrationAsync(CancellationToken cancellationToken)
        => _ = await GetSnapshotAsync(false, cancellationToken);

    private static RSAParameters Copy(RSAParameters key)
        => new()
        {
            Modulus = key.Modulus!.ToArray(),
            Exponent = key.Exponent!.ToArray(),
        };

    private async Task<Snapshot> GetSnapshotAsync(bool rollover, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<Snapshot> refresh;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            DateTimeOffset now = clock.GetUtcNow();
            Snapshot? snapshot = Volatile.Read(ref current);
            if (!rollover && snapshot is not null && snapshot.Expires > now)
                return snapshot;
            if (inFlight is { IsCompleted: false } pending)
                refresh = pending;
            else if (now - lastAttempt < MinimumRefreshInterval)
            {
                if (snapshot is not null && snapshot.Expires > now)
                    return snapshot;
                if (lastAttemptRejected)
                    throw new CimdRejectedException();
                throw new CimdUnavailableException();
            }
            else
            {
                lastAttempt = now;
                lastAttemptRejected = false;
                refresh = inFlight = RefreshAsync(shutdown.Token);
                // A disconnecting HTTP caller cannot cancel the shared
                // bounded metadata fetch. Observe failure even if every
                // individual waiter has gone away.
                _ = refresh.ContinueWith(static completed =>
                {
                    _ = completed.Exception;
                }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        return await refresh.WaitAsync(cancellationToken);
    }

    private async Task<Snapshot> RefreshAsync(CancellationToken shutdownToken)
    {
        try
        {
            // HttpClient.Timeout with ResponseHeadersRead does not bound body
            // streaming. Use one ten-second maximum, independent of each
            // waiter's cancellation, for both requests and all reads.
            using CancellationTokenSource refreshTimeout = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            TimeSpan budget = requestBudget ?? TimeSpan.FromSeconds(10);
            if (budget <= TimeSpan.Zero || budget > TimeSpan.FromSeconds(10))
                throw new InvalidDataException("Unapproved CIMD network budget.");
            refreshTimeout.CancelAfter(budget);
            var registrationResult = await FetchAsync(ChatGptCimd.ClientId, 32 * 1024, refreshTimeout.Token);
            using JsonDocument registration = registrationResult.Document;
            ValidateRegistration(registration.RootElement);
            var jwksResult = await FetchAsync(ChatGptCimd.KeySet, 64 * 1024, refreshTimeout.Token);
            using JsonDocument jwks = jwksResult.Document;
            DateTimeOffset expiry = registrationResult.Expires < jwksResult.Expires
                ? registrationResult.Expires : jwksResult.Expires;
            bool cacheable = registrationResult.Cacheable && jwksResult.Cacheable;
            if (cacheable && expiry <= clock.GetUtcNow())
                throw new HttpRequestException("Client metadata freshness elapsed during retrieval.");
            Snapshot accepted = new(expiry, ReadKeys(jwks.RootElement));
            Volatile.Write(ref current, cacheable ? accepted : null);
            return accepted;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or FormatException or ArgumentException or
                                     InvalidOperationException or KeyNotFoundException or CryptographicException)
        {
            // A terminal metadata/key policy violation must not leave a fresh
            // but no longer trusted snapshot admissible. No raw disclosure.
            lastAttemptRejected = true;
            Volatile.Write(ref current, null);
            throw new CimdRejectedException();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            // Transient fetch failure does not revoke existing grants or
            // discard the earlier snapshot; its finite freshness still applies.
            throw new CimdUnavailableException();
        }
    }

    private async Task<(JsonDocument Document, DateTimeOffset Expires, bool Cacheable)> FetchAsync(string target, int maximum, CancellationToken cancellationToken)
    {
        using HttpRequestMessage query = new(HttpMethod.Get, target);
        query.Headers.Accept.ParseAdd("application/json");
        using HttpResponseMessage response = await http.SendAsync(query, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        DateTimeOffset received = clock.GetUtcNow();
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("CIMD provider temporarily unavailable.");
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        bool json = String.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            target == ChatGptCimd.KeySet && String.Equals(mediaType, "application/jwk-set+json", StringComparison.OrdinalIgnoreCase);
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != target
            || !json
            || response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("Unexpected CIMD response.");
        using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        byte[] buffer = new byte[maximum + 1];
        int count = 0;
        while (count < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken);
            if (read == 0)
                break;
            count += read;
        }
        if (count == 0 || count > maximum)
            throw new InvalidDataException("Invalid CIMD document size.");
        TimeSpan maxAge = response.Headers.CacheControl?.MaxAge ?? Lifetime;
        maxAge -= response.Headers.Age ?? TimeSpan.Zero;
        if (response.Headers.CacheControl?.NoStore == true || response.Headers.CacheControl?.NoCache == true || maxAge < TimeSpan.Zero)
            maxAge = TimeSpan.Zero;
        TimeSpan bounded = maxAge < Lifetime ? maxAge : Lifetime;
        return (CimdJson.Parse(buffer.AsMemory(0, count)), received + bounded, bounded > TimeSpan.Zero);
    }

    private static void ValidateRegistration(JsonElement registration)
    {
        if (registration.ValueKind != JsonValueKind.Object ||
            CimdJson.StringField(registration, "client_id") != ChatGptCimd.ClientId ||
            CimdJson.StringField(registration, "jwks_uri") != ChatGptCimd.KeySet ||
            CimdJson.StringField(registration, "token_endpoint_auth_signing_alg") != ChatGptCimd.Algorithm ||
            !CimdJson.HasString(registration, "redirect_uris", ChatGptCimd.Callback) ||
            !CimdJson.HasString(registration, "grant_types", "authorization_code") ||
            !CimdJson.HasString(registration, "grant_types", "refresh_token") ||
            !CimdJson.HasString(registration, "response_types", "code"))
            throw new InvalidDataException("CIMD registration does not match the local client policy.");
        bool signed = registration.TryGetProperty("token_endpoint_auth_methods_supported", out _)
            ? CimdJson.HasString(registration, "token_endpoint_auth_methods_supported", ChatGptCimd.Authentication)
            : CimdJson.StringField(registration, "token_endpoint_auth_method") == ChatGptCimd.Authentication;
        // The document can declare public auth, but our local signed-only
        // registration never permits a downgrade to it.
        if (!signed)
            throw new InvalidDataException("The approved signed method is not published.");
    }

    private static Dictionary<string, RSAParameters> ReadKeys(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty("keys", out JsonElement entries)
            || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > 16)
            throw new InvalidDataException("Invalid published signing key set.");
        Dictionary<string, RSAParameters> keys = new(StringComparer.Ordinal);
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid published signing key.");
            string? kid = CimdJson.StringField(entry, "kid");
            if (kid is not { Length: > 0 and <= 128 } || kid.Any(character => character is < '!' or > '~') || !ids.Add(kid))
                throw new InvalidDataException("Ambiguous published signing key.");
            if (CimdJson.StringField(entry, "kty") != "RSA" || CimdJson.StringField(entry, "alg") != ChatGptCimd.Algorithm ||
                (entry.TryGetProperty("use", out _) && CimdJson.StringField(entry, "use") != "sig"))
                continue;
            if (PrivateKeyFields.Any(name => entry.TryGetProperty(name, out _)) ||
                entry.TryGetProperty("key_ops", out JsonElement operations) &&
                (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() != 1 ||
                 operations[0].ValueKind != JsonValueKind.String || operations[0].GetString() != "verify"))
                throw new InvalidDataException("Published key does not permit unambiguous public signature verification.");
            RSAParameters key = new()
            {
                Modulus = CimdJson.DecodeBase64Url(CimdJson.StringField(entry, "n"), 1024),
                Exponent = CimdJson.DecodeBase64Url(CimdJson.StringField(entry, "e"), 16),
            };
            if (key.Modulus[0] == 0 || key.Exponent[0] == 0)
                throw new InvalidDataException("Noncanonical RSA key parameters.");
            using RSA verifier = RSA.Create();
            verifier.ImportParameters(key);
            if (verifier.KeySize is < 2048 or > 4096)
                throw new InvalidDataException("Unapproved RSA signing key size.");
            keys.Add(kid, key);
        }
        if (keys.Count == 0)
            throw new InvalidDataException("No permitted RSA signing key.");
        return keys;
    }
}
