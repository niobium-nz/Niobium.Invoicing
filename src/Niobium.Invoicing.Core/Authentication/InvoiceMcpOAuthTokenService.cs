using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Niobium.Invoicing.Authentication;

public sealed class InvoiceMcpAccessToken
{
    [JsonPropertyName("access_token")]
    public required string AccessToken
    {
        get; init;
    }

    [JsonPropertyName("token_type")]
    public string TokenType { get; } = "Bearer";

    [JsonPropertyName("expires_in")]
    public required int ExpiresIn
    {
        get; init;
    }

    [JsonPropertyName("refresh_token")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RefreshToken
    {
        get; init;
    }

    [JsonPropertyName("scope")]
    public required string Scope
    {
        get; init;
    }
}

/// <summary>Issues and validates a service token restricted to the configured Invoicing MCP resource.</summary>
public sealed class InvoiceMcpOAuthTokenService
{
    public const string AuthenticationScheme = "InvoicingMcpOAuth";
    private const string AccessTokenType = "at+jwt";
    private const string BillerClaim = "biller";
    private const string GroupClaim = "management_group";
    private const string ScopeClaim = "scope";
    private const string ClientClaim = "client_id";
    private readonly HashSet<Guid> applications;
    private readonly string issuer;
    private readonly string resource;
    private readonly int lifetimeSeconds;
    private readonly TimeProvider clock;
    private readonly SigningCredentials signer;
    private readonly byte[] refreshKey;
    private readonly TokenValidationParameters validation;
    private readonly JsonWebTokenHandler handler = new();

    public string Issuer => issuer;

    public string Resource => resource;

    public InvoiceMcpOAuthTokenService(string issuer, string resource, byte[] signingKey, int lifetimeSeconds, TimeProvider clock, IEnumerable<Guid> applications)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        ArgumentNullException.ThrowIfNull(clock);
        if (!OAuthEndpoint.IsHttpsIdentifier(issuer) || issuer.Contains('?', StringComparison.Ordinal))
            throw new ArgumentException("An explicit HTTPS OAuth issuer is required.", nameof(issuer));
        if (!OAuthEndpoint.IsHttpsIdentifier(resource))
            throw new ArgumentException("An explicit HTTPS MCP resource is required.", nameof(resource));
        if (signingKey.Length < 32)
            throw new ArgumentException("The MCP access-token signing key must contain at least 32 bytes.", nameof(signingKey));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lifetimeSeconds);

        this.applications = new HashSet<Guid>(applications);
        if (this.applications.Count == 0 || this.applications.Contains(Guid.Empty))
            throw new ArgumentException("Registered MCP applications are required.", nameof(applications));

        this.issuer = issuer;
        this.resource = resource;
        this.lifetimeSeconds = lifetimeSeconds;
        this.clock = clock;
        SymmetricSecurityKey key = new(signingKey.ToArray());
        refreshKey = HMACSHA256.HashData(signingKey, "Niobium.Invoicing/MCP/refresh/v1"u8);
        signer = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        validation = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            AudienceValidator = (audiences, _, _) => audiences?.SequenceEqual([resource], StringComparer.Ordinal) == true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            IssuerSigningKey = key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidTypes = [AccessTokenType],
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (start, end, _, _) =>
            {
                DateTime now = clock.GetUtcNow().UtcDateTime;
                return start.HasValue && end.HasValue && start.Value <= now && now < end.Value && start.Value < end.Value;
            },
        };
    }

    public bool Accepts(OAuthBusinessGrant grant)
        => grant.Subject != Guid.Empty && grant.Subject == grant.Biller && applications.Contains(grant.ManagementGroup);

    internal byte[] SignRefresh(string value) => HMACSHA256.HashData(refreshKey, Encoding.UTF8.GetBytes(value));

    public InvoiceMcpAccessToken Issue(OAuthRedeemedCode redemption) => Issue(redemption, null);

    internal InvoiceMcpAccessToken Issue(OAuthRedeemedCode redemption, string? refreshToken)
    {
        ArgumentNullException.ThrowIfNull(redemption);
        if (redemption.Resource != resource)
            throw new ArgumentException("The authorized code belongs to a different MCP resource.", nameof(redemption));

        OAuthBusinessGrant grant = redemption.Grant;
        InvoiceMcpScopes scopes = InvoiceMcpScopePolicy.Parse(grant.Scope);
        if (redemption.ClientId is not { Length: > 0 and <= 128 } || String.IsNullOrWhiteSpace(redemption.ClientId)
            || !Accepts(grant) || !InvoiceMcpScopePolicy.Allows(scopes, scopes))
            throw new ArgumentException("The authorized MCP grant is invalid.", nameof(redemption));

        bool draft = (scopes & InvoiceMcpScopes.Draft) != 0;
        string scope = draft ? InvoiceMcpScopePolicy.Read + " " + InvoiceMcpScopePolicy.Draft : InvoiceMcpScopePolicy.Read;
        DateTime now = clock.GetUtcNow().UtcDateTime;
        string accessToken = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = resource,
            TokenType = AccessTokenType,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddSeconds(lifetimeSeconds),
            SigningCredentials = signer,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = grant.Subject.ToString("D"),
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
                [BillerClaim] = grant.Biller.ToString("D"),
                [GroupClaim] = grant.ManagementGroup.ToString("D"),
                [ScopeClaim] = scope,
                [ClientClaim] = redemption.ClientId,
            },
        });
        return new InvoiceMcpAccessToken
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresIn = lifetimeSeconds,
            Scope = scope,
        };
    }

    public Task<ClaimsPrincipal?> AuthenticateAsync(string? accessToken) => AuthenticateAsync(accessToken, null);

    internal async Task<ClaimsPrincipal?> AuthenticateAsync(string? accessToken, string? expectedClientId)
    {
        if (accessToken is not { Length: > 0 and <= 8192 })
            return null;

        TokenValidationResult result = await handler.ValidateTokenAsync(accessToken, validation);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken token
            || !ReadIdentity(token, JwtRegisteredClaimNames.Sub, out Guid subject)
            || !ReadIdentity(token, BillerClaim, out Guid biller)
            || !ReadIdentity(token, GroupClaim, out Guid group) || subject != biller || !applications.Contains(group)
            || !token.TryGetPayloadValue(ClientClaim, out string clientId) || String.IsNullOrWhiteSpace(clientId)
            || (expectedClientId != null && clientId != expectedClientId)
            || clientId.Length > 128 || !token.TryGetPayloadValue(ScopeClaim, out string scope))
            return null;
        InvoiceMcpScopes scopes = InvoiceMcpScopePolicy.Parse(scope);
        if (!InvoiceMcpScopePolicy.Allows(scopes, scopes))
            return null;

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, subject.ToString("D")),
            new(ClaimTypes.Sid, biller.ToString("D")),
            new(ClaimTypes.GroupSid, group.ToString("D")),
            new(ScopeClaim, scope),
            new(ClaimTypes.Role, InvoiceMcpScopePolicy.Read),
        ];
        if ((scopes & InvoiceMcpScopes.Draft) != 0)
            claims.Add(new(ClaimTypes.Role, InvoiceMcpScopePolicy.Draft));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationScheme));
    }

    private static bool ReadIdentity(JsonWebToken token, string name, out Guid identity)
    {
        identity = Guid.Empty;
        return token.TryGetPayloadValue(name, out string text) && Guid.TryParseExact(text, "D", out identity) && identity != Guid.Empty;
    }
}
