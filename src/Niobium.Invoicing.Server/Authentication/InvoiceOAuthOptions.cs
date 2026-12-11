using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Niobium.Identity;

namespace Niobium.Invoicing.Server.Authentication;

/// <summary>Service-owned static OAuth registrations and explicit Identity-to-biller grants.</summary>
public sealed class InvoiceOAuthOptions
{
    public const string ConfigurationKey = "InvoiceOAuthConfiguration";
    public const string ReadScope = "invoicing.mcp.read";
    public const string DraftScope = "invoicing.mcp.draft";
    public const string CodeGrant = "authorization_code";
    public static readonly string[] SupportedScopes = [ReadScope, DraftScope];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 12 };

    public bool Enabled { get; set; }
    public string Issuer { get; set; } = String.Empty;
    public string Resource { get; set; } = String.Empty;
    public Guid IdentityApplicationId { get; set; }
    public string IdentityAuthenticationEndpoint { get; set; } = String.Empty;
    public string AccessTokenSigningKey { get; set; } = String.Empty;
    public int TokenLifetimeSeconds { get; set; } = 600;
    public InvoiceOAuthClient[] Clients { get; set; } = [];
    public InvoiceOAuthBiller[] Billers { get; set; } = [];

    public void Load(string? json)
    {
        if (String.IsNullOrWhiteSpace(json))
            return;
        InvoiceOAuthOptions value = JsonSerializer.Deserialize<InvoiceOAuthOptions>(json, Json)
            ?? throw new InvalidOperationException("Invoice OAuth configuration must be an object.");
        Enabled = value.Enabled;
        Issuer = value.Issuer;
        Resource = value.Resource;
        IdentityApplicationId = value.IdentityApplicationId;
        IdentityAuthenticationEndpoint = value.IdentityAuthenticationEndpoint;
        AccessTokenSigningKey = value.AccessTokenSigningKey;
        TokenLifetimeSeconds = value.TokenLifetimeSeconds;
        Clients = value.Clients;
        Billers = value.Billers;
    }

    public bool IsValid()
    {
        if (!Enabled)
            return true;
        return IsHttps(Issuer) && new Uri(Issuer).GetLeftPart(UriPartial.Authority) == Issuer
            && Resource == Issuer + "/mcp" && IdentityApplicationId != Guid.Empty
            && IsHttps(IdentityAuthenticationEndpoint) && new Uri(IdentityAuthenticationEndpoint).Query.Length == 0
            && TokenLifetimeSeconds is >= 60 and <= 900 && DecodeKey(AccessTokenSigningKey) is { Length: >= 32 and <= 128 }
            && Clients is { Length: > 0 } && Clients.All(client => client != null && ValidClient(client))
            && Clients.Select(client => client.ClientId).Distinct(StringComparer.Ordinal).Count() == Clients.Length
            && Billers != null && Billers.All(biller => biller != null && biller.SubjectId != Guid.Empty
                && biller.BillerId != Guid.Empty && biller.ManagementGroupId != Guid.Empty && ValidScopes(biller.AllowedScopes))
            && Billers.Select(biller => biller.SubjectId).Distinct().Count() == Billers.Length
            && Billers.GroupBy(biller => biller.BillerId).All(group => group.Select(biller => biller.ManagementGroupId).Distinct().Count() == 1);
    }

    public static bool IsHttps(string? value) => !String.IsNullOrWhiteSpace(value) && !value.Any(Char.IsWhiteSpace)
        && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        && (uri.AbsoluteUri == value || uri.GetLeftPart(UriPartial.Authority) == value);

    public static byte[]? DecodeKey(string? value)
    {
        try { return String.IsNullOrWhiteSpace(value) ? null : Convert.FromBase64String(value); }
        catch (FormatException) { return null; }
    }

    private static bool ValidClient(InvoiceOAuthClient client)
    {
        if (String.IsNullOrWhiteSpace(client.ClientId) || client.ClientId.Length > 128 || client.ClientId.Any(Char.IsWhiteSpace)
            || !ValidScopes(client.AllowedScopes) || client.AllowedGrantTypes is not { Length: > 0 }
            || client.AllowedGrantTypes.Any(grant => grant != CodeGrant && grant != TokenExchangeProtocol.GrantType)
            || client.RedirectUris == null)
            return false;
        if (client.AllowedGrantTypes.Contains(CodeGrant, StringComparer.Ordinal) && client.RedirectUris.Length == 0)
            return false;
        if (client.RedirectUris.Any(uri => !IsHttps(uri) || QueryHelpers.ParseQuery(new Uri(uri).Query).Keys
                .Any(key => key is "code" or "state" or "iss" or "error")))
            return false;
        return client.TokenEndpointAuthMethod switch
        {
            "none" => client.SecretHash == null,
            "client_secret_basic" or "client_secret_post" => DecodeKey(client.SecretHash) is { Length: 32 },
            _ => false,
        };
    }

    private static bool ValidScopes(string[]? scopes) => scopes is { Length: > 0 }
        && scopes.Contains(ReadScope, StringComparer.Ordinal)
        && scopes.All(scope => SupportedScopes.Contains(scope, StringComparer.Ordinal))
        && scopes.Distinct(StringComparer.Ordinal).Count() == scopes.Length;
}

public sealed class InvoiceOAuthClient
{
    public string ClientId { get; set; } = String.Empty;
    public string TokenEndpointAuthMethod { get; set; } = "none";
    public string? SecretHash { get; set; }
    public string[] RedirectUris { get; set; } = [];
    public string[] AllowedScopes { get; set; } = [];
    public string[] AllowedGrantTypes { get; set; } = [];

    public bool MatchesSecret(string? secret)
    {
        byte[]? expected = InvoiceOAuthOptions.DecodeKey(SecretHash);
        return expected is { Length: 32 } && !String.IsNullOrEmpty(secret) && secret.Length <= 1024
            && CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    }
}

public sealed class InvoiceOAuthBiller
{
    public Guid SubjectId { get; set; }
    public Guid BillerId { get; set; }
    public Guid ManagementGroupId { get; set; }
    public string[] AllowedScopes { get; set; } = [];
}
