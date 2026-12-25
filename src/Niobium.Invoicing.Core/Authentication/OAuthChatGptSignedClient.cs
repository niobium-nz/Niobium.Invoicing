namespace Niobium.Invoicing.Authentication;

/// <summary>
/// Owns the reviewed ChatGPT public metadata, assertion validation and durable
/// replay admission for the isolated TEST authorization server.
/// </summary>
public sealed class OAuthChatGptSignedClient : IDisposable
{
    public const string TestIssuer = CimdClientAssertionValidator.TestIssuer;
    public const string ClientId = ChatGptCimd.ClientId;
    public const string RedirectUri = ChatGptCimd.Callback;
    public const string SigningAlgorithm = ChatGptCimd.Algorithm;
    public const int MaximumAssertionsPerMinute = CimdAssertionReplayStore.MaximumAssertionsPerMinute;
    private readonly HttpClient http;
    private readonly CimdPublicKeyCache keys;
    private readonly CimdClientAssertionValidator validator;
    private bool disposed;

    public OAuthChatGptSignedClient(string issuer, OAuthTransactionDomain transactions, TimeProvider clock)
        : this(issuer, transactions, clock, CreateTransport(issuer, transactions, clock))
    {
    }

    internal OAuthChatGptSignedClient(string issuer, OAuthTransactionDomain transactions, TimeProvider clock, HttpClient transport)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(transport);
        if (issuer != TestIssuer)
            throw new ArgumentException("The signed ChatGPT client is currently supported only by isolated TEST.", nameof(issuer));

        http = transport;
        keys = new CimdPublicKeyCache(http, clock);
        validator = new CimdClientAssertionValidator(keys, new CimdAssertionReplayStore(transactions), clock);
    }

    private static HttpClient CreateTransport(string issuer, OAuthTransactionDomain transactions, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(clock);
        return issuer == TestIssuer ? ChatGptCimd.CreateTransport()
            : throw new ArgumentException("The signed ChatGPT client is currently supported only by isolated TEST.", nameof(issuer));
    }

    internal async Task<string?> CheckRegistrationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await keys.ValidateRegistrationAsync(cancellationToken);
            return null;
        }
        catch (CimdUnavailableException)
        {
            return "temporarily_unavailable";
        }
        catch (CimdRejectedException)
        {
            return "invalid_request";
        }
    }

    internal async Task<string?> AuthenticateAsync(string clientId, string? assertionType, string? assertion,
        CimdAssertionEndpoint endpoint, CancellationToken cancellationToken)
        => (await validator.ValidateAsync(clientId, assertionType, assertion, endpoint, cancellationToken)) switch
        {
            CimdAssertionResult.Valid => null,
            CimdAssertionResult.TemporarilyUnavailable => "temporarily_unavailable",
            _ => "invalid_client",
        };

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        keys.Dispose();
        http.Dispose();
        GC.SuppressFinalize(this);
    }
}
