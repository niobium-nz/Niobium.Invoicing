using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Exchanges MCP codes, rotates confidential-client refresh tokens and revokes sessions.</summary>
public sealed class InvoiceMcpOAuthToken(OAuthAuthorizationCodeFlow? codes = null, InvoiceMcpOAuthTokenService? tokens = null,
    IBillerRegistration? registration = null)
{
    internal const string Route = "oauth/token";
    internal const string RevokeRoute = "oauth/revoke";

    [Function(nameof(InvoiceMcpOAuthToken))]
    public Task<IActionResult> Run([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = Route)] HttpRequest request,
        CancellationToken cancellationToken) => HandleAsync(request, revoke: false, cancellationToken);

    [Function(nameof(InvoiceMcpOAuthRevoke))]
    public Task<IActionResult> InvoiceMcpOAuthRevoke(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = RevokeRoute)] HttpRequest request,
        CancellationToken cancellationToken) => HandleAsync(request, revoke: true, cancellationToken);

    private async Task<IActionResult> HandleAsync(HttpRequest request, bool revoke, CancellationToken cancellationToken)
    {
        HttpResponse response = request.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        if (codes == null || tokens == null)
            return new NotFoundResult();
        if (codes.Resource != tokens.Resource)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        IFormCollection? form = await InvoiceMcpOAuthForm.ReadAsync(request, cancellationToken, tokenRequest: true);
        if (form == null || form.Any(parameter => parameter.Value.Count != 1)
            || form.Keys.Any(key => key.Any(Char.IsUpper) && Reserved.Contains(key)))
            return Error("invalid_request");
        string grantType = String.Empty;
        if (!revoke && !InvoiceMcpOAuthForm.TryField(form, "grant_type", out grantType))
            return Error("invalid_request");
        if (!revoke && grantType is not ("authorization_code" or "refresh_token"))
            return Error("unsupported_grant_type");

        bool headerCredentials = request.Headers.ContainsKey("Authorization");
        string clientId;
        string? clientSecret;
        string? assertionType = null;
        string? assertion = null;
        bool hasAssertion = InvoiceMcpOAuthForm.ContainsField(form, "client_assertion") ||
            InvoiceMcpOAuthForm.ContainsField(form, "client_assertion_type");
        if (headerCredentials)
        {
            if (hasAssertion || InvoiceMcpOAuthForm.ContainsField(form, "client_id") || InvoiceMcpOAuthForm.ContainsField(form, "client_secret"))
                return Error("invalid_request");
            if (!TryReadBasic(request, out clientId, out clientSecret))
                return AuthenticationError(response);
        }
        else
        {
            if (hasAssertion &&
                (!InvoiceMcpOAuthForm.TryField(form, "client_assertion_type", out assertionType) ||
                 !InvoiceMcpOAuthForm.TryField(form, "client_assertion", out assertion) ||
                 InvoiceMcpOAuthForm.ContainsField(form, "client_secret")))
                return Error("invalid_request");
            if (!InvoiceMcpOAuthForm.TryField(form, "client_id", out clientId))
            {
                // RFC 7523 client authentication identifies the client in the
                // signed subject and issuer. Only the exact configured CIMD
                // identity can be selected without a form identifier. The
                // assertion must still pass cryptographic checks.
                if (InvoiceMcpOAuthForm.ContainsField(form, "client_id") || !hasAssertion || !codes.SupportsClientIdMetadataDocument)
                    return Error("invalid_request");
                clientId = OAuthChatGptSignedClient.ClientId;
            }
            clientSecret = InvoiceMcpOAuthForm.ContainsField(form, "client_secret") ? form["client_secret"][0] : null;
        }

        if (revoke)
        {
            if (!InvoiceMcpOAuthForm.TryField(form, "token", out string token))
                return Error("invalid_request");
            string? failure = await codes.RevokeAsync(clientId, clientSecret, assertionType, assertion, token, tokens, cancellationToken);
            return failure == null ? new OkResult() : Failure(failure);
        }

        OAuthTokenResult result;
        if (grantType == "refresh_token")
        {
            if (!InvoiceMcpOAuthForm.TryField(form, "refresh_token", out string refresh)
                || form.ContainsKey("code") || form.ContainsKey("code_verifier"))
                return Error("invalid_request");
            if (registration == null)
                return Failure("temporarily_unavailable");
            result = await codes.RefreshAsync(clientId, clientSecret, assertionType, assertion, refresh, form["resource"].FirstOrDefault(),
                form["scope"].FirstOrDefault(), tokens, registration, cancellationToken);
        }
        else
        {
            if (!InvoiceMcpOAuthForm.TryField(form, "code", out string code)
                || !InvoiceMcpOAuthForm.TryField(form, "redirect_uri", out string redirectUri)
                || !InvoiceMcpOAuthForm.TryField(form, "resource", out string resource)
                || !InvoiceMcpOAuthForm.TryField(form, "code_verifier", out string verifier)
                || form.ContainsKey("refresh_token"))
                return Error("invalid_request");
            result = await codes.ExchangeAsync(new OAuthCodeRedemption
            {
                Code = code,
                ClientId = clientId,
                RedirectUri = redirectUri,
                Resource = resource,
                CodeVerifier = verifier,
                ClientSecret = clientSecret,
                ClientAssertionType = assertionType,
                ClientAssertion = assertion,
            }, tokens, cancellationToken);
        }

        return result.Token == null ? Failure(result.Error ?? "invalid_grant") : new JsonResult(result.Token);

        JsonResult Failure(string error) => error switch
        {
            "invalid_client" when headerCredentials => AuthenticationError(response),
            "temporarily_unavailable" => Error(error, StatusCodes.Status503ServiceUnavailable),
            _ => Error(error),
        };
    }

    // ASP.NET form lookups ignore case. Never silently drop a mis-cased resource or scope constraint.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "grant_type", "code", "redirect_uri", "resource", "code_verifier", "client_id", "client_secret", "refresh_token", "scope", "token",
        "client_assertion_type", "client_assertion",
    };

    private static bool TryReadBasic(HttpRequest request, out string client, out string secret)
    {
        client = String.Empty;
        secret = String.Empty;
        if (request.Headers.Authorization.Count != 1
            || !AuthenticationHeaderValue.TryParse(request.Headers.Authorization[0], out AuthenticationHeaderValue? header)
            || !String.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is not { Length: > 0 and <= 8192 } encoded)
            return false;

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return false;
        }
        try
        {
            if (decoded.Any(value => value is < 0x20 or > 0x7e))
                return false;
            string credentials = Encoding.ASCII.GetString(decoded);
            int separator = credentials.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0 || separator == credentials.Length - 1)
                return false;
            client = WebUtility.UrlDecode(credentials[..separator]);
            secret = WebUtility.UrlDecode(credentials[(separator + 1)..]);
            return !String.IsNullOrWhiteSpace(client) && !String.IsNullOrWhiteSpace(secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    private static JsonResult AuthenticationError(HttpResponse response)
    {
        response.Headers.WWWAuthenticate = "Basic realm=\"Invoicing MCP\"";
        return Error("invalid_client", StatusCodes.Status401Unauthorized);
    }

    private static JsonResult Error(string error, int status = StatusCodes.Status400BadRequest) => new(new { error })
    {
        StatusCode = status,
    };
}
