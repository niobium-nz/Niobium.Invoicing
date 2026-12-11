using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server.Authentication;

/// <summary>Issues and validates MCP-only tokens independently of general API/resource-token credentials.</summary>
public sealed class InvoiceOAuthTokens(InvoiceOAuthPolicy policy, PrincipalParser assertionParser,
    IOptions<IdentityServiceOptions> platform, TimeProvider clock)
{
    public async Task<OAuthBusinessGrant> ExchangeAsync(string assertion, InvoiceOAuthClient client, string resource,
        string? scope, CancellationToken cancellationToken)
    {
        policy.Resource(resource);
        ClaimsPrincipal principal;
        try
        {
            principal = await assertionParser.ParseIdentityAssertionAsync(assertion,
                policy.Settings.IdentityApplicationId.ToString("D"), cancellationToken);
        }
        catch (Niobium.ApplicationException)
        {
            throw new InvoiceOAuthException("invalid_grant");
        }
        return policy.Resolve(principal, client, scope);
    }

    public TokenExchangeResponse Issue(OAuthBusinessGrant grant, InvoiceOAuthClient client)
    {
        OAuthBusinessGrant current = policy.Resolve(grant.Subject, client, grant.Scope);
        if (current.Biller != grant.Biller || current.ManagementGroup != grant.ManagementGroup)
            throw new InvoiceOAuthException("invalid_grant");
        InvoiceOAuthOptions settings = policy.Settings;
        DateTime now = clock.GetUtcNow().UtcDateTime;
        string token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Resource,
            TokenType = "at+jwt",
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddSeconds(settings.TokenLifetimeSeconds),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = current.Subject.ToString("D"),
                ["client_id"] = client.ClientId,
                ["scope"] = current.Scope,
                ["jti"] = Guid.NewGuid().ToString("N"),
                [ClaimTypes.Sid] = current.Biller.ToString("D"),
                [ClaimTypes.GroupSid] = current.ManagementGroup.ToString("D"),
            },
            SigningCredentials = new SigningCredentials(this.SigningKey(), SecurityAlgorithms.HmacSha256),
        });
        return new TokenExchangeResponse
        {
            AccessToken = token,
            IssuedTokenType = TokenExchangeProtocol.AccessTokenType,
            TokenType = "Bearer",
            ExpiresIn = settings.TokenLifetimeSeconds,
            Scope = current.Scope,
        };
    }

    public async Task<ClaimsPrincipal?> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (String.IsNullOrWhiteSpace(token) || token.Length > 16384)
            return null;
        InvoiceOAuthOptions settings = policy.Settings;
        TokenValidationResult validation = await new JsonWebTokenHandler { MapInboundClaims = false, MaximumTokenSizeInBytes = 16384 }
            .ValidateTokenAsync(token, new TokenValidationParameters
            {
                IssuerSigningKey = this.SigningKey(),
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ValidTypes = ["at+jwt"],
                ValidIssuer = settings.Issuer,
                ValidateIssuer = true,
                ValidateAudience = true,
                RequireAudience = true,
                ValidAudience = settings.Resource,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                RequireExpirationTime = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                IncludeTokenOnFailedValidation = false,
            });
        cancellationToken.ThrowIfCancellationRequested();
        if (!validation.IsValid || validation.SecurityToken is not JsonWebToken jwt
            || !jwt.Audiences.SequenceEqual([settings.Resource], StringComparer.Ordinal))
            return null;
        ClaimsPrincipal claims = new(validation.ClaimsIdentity);
        if (!Guid.TryParse(InvoiceOAuthPolicy.Single(claims, "sub"), out Guid subject)
            || !Guid.TryParse(InvoiceOAuthPolicy.Single(claims, ClaimTypes.Sid), out Guid biller)
            || !Guid.TryParse(InvoiceOAuthPolicy.Single(claims, ClaimTypes.GroupSid), out Guid group)
            || InvoiceOAuthPolicy.Single(claims, "scope") is not { } scope
            || InvoiceOAuthPolicy.Single(claims, "client_id") is not { } clientId
            || String.IsNullOrWhiteSpace(InvoiceOAuthPolicy.Single(claims, "jti")))
            return null;
        InvoiceOAuthClient? client = settings.Clients.SingleOrDefault(entry => entry.ClientId == clientId);
        if (client == null)
            return null;
        try
        {
            OAuthBusinessGrant current = policy.Resolve(subject, client, scope);
            if (current.Biller != biller || current.ManagementGroup != group || current.Scope != scope)
                return null;
            ClaimsIdentity identity = new("Niobium.Invoicing.OAuth");
            identity.AddClaims([
                new Claim(ClaimTypes.Sid, biller.ToString("D")),
                new Claim(ClaimTypes.GroupSid, group.ToString("D")),
                new Claim(ClaimTypes.NameIdentifier, subject.ToString("D")),
                new Claim("client_id", clientId),
                new Claim("scope", scope),
            ]);
            identity.AddClaims(InvoiceOAuthPolicy.ParseScopes(scope).Select(value => new Claim(ClaimTypes.Role, value)));
            return new ClaimsPrincipal(identity);
        }
        catch (InvoiceOAuthException)
        {
            return null;
        }
    }

    private SymmetricSecurityKey SigningKey()
    {
        InvoiceOAuthOptions settings = policy.Settings;
        byte[] key = InvoiceOAuthOptions.DecodeKey(settings.AccessTokenSigningKey)!;
        byte[] apiKey = Encoding.UTF8.GetBytes(platform.Value.AccessTokenSecret ?? String.Empty);
        if (settings.Resource == platform.Value.AccessTokenAudience || CryptographicOperations.FixedTimeEquals(key, apiKey))
            throw new InvalidOperationException("MCP tokens require a separate resource audience and signing key from general API tokens.");
        return new SymmetricSecurityKey(key);
    }
}
