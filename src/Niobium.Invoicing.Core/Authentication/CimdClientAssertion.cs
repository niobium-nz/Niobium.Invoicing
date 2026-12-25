using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Niobium.Invoicing.Authentication;

internal enum CimdAssertionEndpoint
{
    Token,
    Revoke,
}

internal enum CimdAssertionResult
{
    Valid,
    InvalidClient,
    TemporarilyUnavailable,
}

internal enum CimdReplayResult
{
    Consumed,
    Repeated,
    Unavailable,
}

internal interface ICimdAssertionReplayStore
{
    Task<CimdReplayResult> ConsumeAsync(string clientId, string jti, DateTimeOffset retainUntil, CancellationToken cancellationToken);
}

/// <summary>Signed client authentication only; not an end-user token or authorization grant.</summary>
internal sealed class CimdClientAssertionValidator(
    CimdPublicKeyCache keys, ICimdAssertionReplayStore replay, TimeProvider time)
{
    private static readonly string[] ForbiddenHeaderFields = ["jku", "jwk", "x5u", "x5c", "crit", "b64", "enc", "cty"];
    internal const int MaximumLifetimeSeconds = 300;
    internal const int ClockSkewSeconds = 30;
    // Retain through the acceptance skew, two replicas' maximum assumed
    // 30-second clock errors and a further cleanup/scheduling margin.
    internal const int ReplayRetentionSeconds = 120;
    // Limited to the isolated TEST authority until actual interoperability and
    // the reviewed production configuration are explicitly accepted.
    internal const string TestIssuer = "https://test.api.invoicing.niobium.co.nz";

    internal async Task<CimdAssertionResult> ValidateAsync(string clientId, string? assertionType,
        string? assertion, CimdAssertionEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (clientId != ChatGptCimd.ClientId || assertionType != ChatGptCimd.AssertionType ||
            assertion is not { Length: > 0 and <= 16384 } || endpoint is not (CimdAssertionEndpoint.Token or CimdAssertionEndpoint.Revoke))
            return CimdAssertionResult.InvalidClient;
        try
        {
            string[] parts = assertion.Split('.');
            if (parts.Length != 3)
                return CimdAssertionResult.InvalidClient;
            using JsonDocument header = CimdJson.Parse(CimdJson.DecodeBase64Url(parts[0], 2048));
            using JsonDocument payload = CimdJson.Parse(CimdJson.DecodeBase64Url(parts[1], 8192));
            byte[] signature = CimdJson.DecodeBase64Url(parts[2], 1024);
            JsonElement h = header.RootElement, p = payload.RootElement;
            if (h.ValueKind != JsonValueKind.Object || p.ValueKind != JsonValueKind.Object ||
                CimdJson.StringField(h, "alg") != ChatGptCimd.Algorithm ||
                ForbiddenHeaderFields.Any(name => h.TryGetProperty(name, out _)) ||
                h.TryGetProperty("typ", out _) && CimdJson.StringField(h, "typ") is not ("JWT" or "client-authentication+jwt"))
                return CimdAssertionResult.InvalidClient;
            string? kid = CimdJson.StringField(h, "kid");
            if (kid is not { Length: > 0 and <= 128 } || kid.Any(character => character is < '!' or > '~'))
                return CimdAssertionResult.InvalidClient;
            string? jti = CimdJson.StringField(p, "jti");
            string target = TestIssuer + (endpoint == CimdAssertionEndpoint.Token ? "/oauth/token" : "/oauth/revoke");
            long now = time.GetUtcNow().ToUnixTimeSeconds();
            if (CimdJson.StringField(p, "iss") != clientId || CimdJson.StringField(p, "sub") != clientId ||
                !AcceptAudience(p, target) || !IsValidJti(jti) || !TryNumericDate(p, "exp", out long expiry) ||
                expiry <= now - ClockSkewSeconds || expiry > now + MaximumLifetimeSeconds ||
                p.TryGetProperty("iat", out _) && (!TryNumericDate(p, "iat", out long issued) ||
                    issued < now - MaximumLifetimeSeconds || issued > now + ClockSkewSeconds || issued > expiry || expiry - issued > MaximumLifetimeSeconds) ||
                p.TryGetProperty("nbf", out _) && (!TryNumericDate(p, "nbf", out long notBefore) ||
                    notBefore > now + ClockSkewSeconds || notBefore > expiry))
                return CimdAssertionResult.InvalidClient;

            // Never fetch a URL carried by the JWT. Key selection is confined to
            // the reviewed ChatGPT CIMD and its same-origin public key set.
            RSAParameters? publicKey = await keys.GetKeyAsync(kid, cancellationToken);
            if (publicKey is not { } key)
                return CimdAssertionResult.InvalidClient;
            byte[] signingInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
            if (!Verify(key, signingInput, signature))
            {
                // Key operators should change kid on rollover, but permit a
                // bounded refresh even for same-kid replacement. The cache's
                // global single-flight/minimum interval limits attacker fetches.
                RSAParameters? refreshed = await keys.RefreshAfterSignatureMismatchAsync(kid, cancellationToken);
                if (refreshed is not { } next || !Verify(next, signingInput, signature))
                    return CimdAssertionResult.InvalidClient;
            }

            // Recalculate wall time after bounded network discovery. Even a
            // previously valid claim cannot become an expired admitted row.
            if (expiry <= time.GetUtcNow().ToUnixTimeSeconds() - ClockSkewSeconds)
                return CimdAssertionResult.InvalidClient;
            CimdReplayResult consumed = await replay.ConsumeAsync(clientId, jti!,
                DateTimeOffset.FromUnixTimeSeconds(expiry + ReplayRetentionSeconds), cancellationToken);
            return consumed switch
            {
                CimdReplayResult.Consumed => CimdAssertionResult.Valid,
                CimdReplayResult.Repeated => CimdAssertionResult.InvalidClient,
                _ => CimdAssertionResult.TemporarilyUnavailable,
            };
        }
        catch (CimdRejectedException)
        {
            return CimdAssertionResult.InvalidClient;
        }
        catch (CimdUnavailableException)
        {
            return CimdAssertionResult.TemporarilyUnavailable;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException or
                                      ArgumentException or CryptographicException or InvalidOperationException)
        {
            return CimdAssertionResult.InvalidClient;
        }
    }

    private static bool Verify(RSAParameters key, byte[] input, byte[] signature)
    {
        using RSA verifier = RSA.Create();
        verifier.ImportParameters(key);
        return verifier.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool TryNumericDate(JsonElement value, string name, out long date)
    {
        date = 0;
        return value.TryGetProperty(name, out JsonElement field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out date);
    }

    private static bool AcceptAudience(JsonElement value, string endpoint)
    {
        if (!value.TryGetProperty("aud", out JsonElement audience))
            return false;
        if (audience.ValueKind == JsonValueKind.Array)
        {
            if (audience.GetArrayLength() != 1)
                return false;
            audience = audience[0];
        }
        // RFC 7523 permits the authorization server identifier or exact
        // endpoint. A shared durable jti ledger prevents cross-use at token
        // and revocation endpoints. Any other audience is rejected.
        return audience.ValueKind == JsonValueKind.String && (audience.GetString() == TestIssuer || audience.GetString() == endpoint);
    }

    internal static bool IsValidJti(string? jti)
        => jti is { Length: > 0 and <= 256 } && jti.All(character => character is >= '!' and <= '~');

    // Future signed refresh families use the stable client/authentication
    // method identity, not a per-JWKS-key fingerprint. The family MAC still
    // requires the existing server-private refresh signing key.
    internal static byte[] StableRefreshBinding()
        => SHA256.HashData(Encoding.UTF8.GetBytes("Niobium.Invoicing/MCP/CIMD/private_key_jwt/v1\0" + ChatGptCimd.ClientId));
}
