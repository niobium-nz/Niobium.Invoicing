using System.Security.Cryptography;
using System.Text;

namespace Niobium.Invoicing.Authentication;

public enum OAuthClientType
{
    Public = 1,
    Confidential = 2,
}

public sealed class OAuthClientRegistration
{
    public required string ClientId
    {
        get; init;
    }
    public required OAuthClientType Type
    {
        get; init;
    }
    public required IReadOnlyList<string> RedirectUris
    {
        get; init;
    }
    public required string AllowedScopes
    {
        get; init;
    }
    public string? ClientSecretSha256
    {
        get; init;
    }
}

public sealed class OAuthCodeRedemption
{
    public required string Code
    {
        get; init;
    }
    public required string ClientId
    {
        get; init;
    }
    public required string RedirectUri
    {
        get; init;
    }
    public required string Resource
    {
        get; init;
    }
    public required string CodeVerifier
    {
        get; init;
    }
    public string? ClientSecret
    {
        get; init;
    }
}

public sealed record OAuthCodeRedemptionResult(OAuthRedeemedCode? Code, string? Error);

public sealed class OAuthAuthorizationResult
{
    internal OAuthAuthorizationResult(OAuthLoginTicket? ticket, string? error, bool mayRedirect)
    {
        Ticket = ticket;
        Error = error;
        MayRedirect = mayRedirect;
    }

    public OAuthLoginTicket? Ticket
    {
        get;
    }
    public string? Error
    {
        get;
    }
    public bool MayRedirect
    {
        get;
    }
}

/// <summary>Applies the static MCP client policy before creating a login or redeeming a code.</summary>
public sealed partial class OAuthAuthorizationCodeFlow
{
    private static readonly string[] PublicAuthentication = ["none"];
    private static readonly string[] ConfidentialAuthentication = ["client_secret_basic", "client_secret_post"];
    private readonly OAuthTransactionDomain transactions;
    private readonly string resource;
    private readonly int maximumStartsPerMinute;
    private readonly Dictionary<string, RegisteredClient> clients = new(StringComparer.Ordinal);

    public string Resource => resource;

    /// <summary>Scopes that an unauthenticated challenge can offer to every registered client.</summary>
    public string DefaultScopes => clients.Count > 0 && clients.Values.All(client => (client.Scopes & InvoiceMcpScopes.Draft) != 0)
        ? InvoiceMcpScopePolicy.Read + " " + InvoiceMcpScopePolicy.Draft
        : InvoiceMcpScopePolicy.Read;

    /// <summary>Scopes available to at least one configured client, not the unauthenticated challenge.</summary>
    public IReadOnlyList<string> SupportedScopes => InvoiceMcpScopePolicy.Names(
        clients.Values.Aggregate(InvoiceMcpScopes.None, (scopes, client) => scopes | client.Scopes)).ToArray();

    /// <summary>Whether this registered client can request every scope in a proposed grant.</summary>
    public bool AllowsClientScopes(string clientId, string scope)
        => clients.TryGetValue(clientId, out RegisteredClient? client)
            && InvoiceMcpScopePolicy.Allows(client.Scopes, InvoiceMcpScopePolicy.Parse(scope));

    public IReadOnlyList<string> TokenEndpointAuthenticationMethods => clients.Values
        .SelectMany(client => client.SecretDigest == null ? PublicAuthentication : ConfidentialAuthentication)
        .Distinct(StringComparer.Ordinal).ToArray();

    public OAuthAuthorizationCodeFlow(OAuthTransactionDomain transactions, string resource,
        IEnumerable<OAuthClientRegistration> registrations, int maximumStartsPerMinute)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumStartsPerMinute);
        if (!OAuthEndpoint.IsHttpsIdentifier(resource))
            throw new ArgumentException("A canonical HTTPS MCP resource is required.", nameof(resource));

        this.transactions = transactions;
        this.resource = resource;
        this.maximumStartsPerMinute = maximumStartsPerMinute;
        foreach (OAuthClientRegistration registration in registrations)
        {
            RegisteredClient client = RegisteredClient.Create(registration);
            if (!clients.TryAdd(registration.ClientId, client))
                throw new ArgumentException("OAuth client identifiers must be unique.", nameof(registrations));
        }
    }

    public async Task<OAuthAuthorizationResult> BeginAsync(OAuthAuthorizationRequest request, string? responseType,
        string? codeChallengeMethod, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (String.IsNullOrWhiteSpace(request.ClientId) || !clients.TryGetValue(request.ClientId, out RegisteredClient? client)
            || !client.RedirectUris.Contains(request.RedirectUri))
            return new(null, "invalid_request", mayRedirect: false);
        if (String.IsNullOrEmpty(responseType))
            return new(null, "invalid_request", mayRedirect: true);
        if (responseType != "code")
            return new(null, "unsupported_response_type", mayRedirect: true);
        if (request.Resource != resource)
            return new(null, "invalid_target", mayRedirect: true);
        if (!InvoiceMcpScopePolicy.Allows(client.Scopes, InvoiceMcpScopePolicy.Parse(request.Scope)))
            return new(null, "invalid_scope", mayRedirect: true);
        if (codeChallengeMethod != "S256" || !OAuthTransaction.IsAuthorizationRequest(request))
            return new(null, "invalid_request", mayRedirect: true);
        bool admitted = await transactions.TryAdmitAsync(request.ClientId, maximumStartsPerMinute, cancellationToken);
        if (!admitted)
            return new(null, "temporarily_unavailable", mayRedirect: true);

        return new(await transactions.CreateAsync(request, cancellationToken), null, mayRedirect: true);
    }

    public async Task<OAuthCodeRedemptionResult> RedeemAsync(OAuthCodeRedemption request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (String.IsNullOrWhiteSpace(request.ClientId) || !clients.TryGetValue(request.ClientId, out RegisteredClient? client)
            || !client.Authenticates(request.ClientSecret))
            return new(null, "invalid_client");
        if (request.Resource != resource)
            return new(null, "invalid_target");
        if (!client.RedirectUris.Contains(request.RedirectUri))
            return new(null, "invalid_grant");

        OAuthRedeemedCode? redemption = await transactions.RedeemAsync(request.Code, request.ClientId, request.RedirectUri,
            request.Resource, request.CodeVerifier, cancellationToken);
        return redemption != null && InvoiceMcpScopePolicy.Allows(client.Scopes, InvoiceMcpScopePolicy.Parse(redemption.Grant.Scope))
            ? new(redemption, null) : new(null, "invalid_grant");
    }

    internal sealed record RegisteredClient(HashSet<string> RedirectUris, InvoiceMcpScopes Scopes, byte[]? SecretDigest)
    {
        internal static RegisteredClient Create(OAuthClientRegistration client)
        {
            ArgumentNullException.ThrowIfNull(client);
            InvoiceMcpScopes scopes = InvoiceMcpScopePolicy.Parse(client.AllowedScopes);
            if (client.ClientId is not { Length: > 0 and <= 128 } || String.IsNullOrWhiteSpace(client.ClientId)
                || client.RedirectUris == null || client.RedirectUris.Count == 0 || !client.RedirectUris.All(OAuthEndpoint.IsHttpsIdentifier)
                || !InvoiceMcpScopePolicy.Allows(scopes, scopes))
                throw new ArgumentException("OAuth client registration requires an identifier, exact callbacks and usable scopes.", nameof(client));

            byte[]? digest = client.Type switch
            {
                OAuthClientType.Public when client.ClientSecretSha256 == null => null,
                OAuthClientType.Confidential when client.ClientSecretSha256 is { Length: 64 } hash
                    && hash.All(Uri.IsHexDigit) => Convert.FromHexString(hash),
                _ => throw new ArgumentException("OAuth client credentials do not match the configured client type.", nameof(client)),
            };
            return new RegisteredClient(new HashSet<string>(client.RedirectUris, StringComparer.Ordinal), scopes, digest);
        }

        internal bool Authenticates(string? secret)
        {
            if (SecretDigest == null)
                return secret == null;
            if (secret is not { Length: > 0 and <= 512 })
                return false;

            byte[] bytes = Encoding.UTF8.GetBytes(secret);
            try
            {
                return CryptographicOperations.FixedTimeEquals(SecretDigest, SHA256.HashData(bytes));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
