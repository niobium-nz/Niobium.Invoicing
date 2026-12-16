using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Redeems an Invoicing MCP authorization code at the scoped token endpoint.</summary>
public sealed class InvoiceMcpOAuthToken(OAuthAuthorizationCodeFlow? codes = null, InvoiceMcpOAuthTokenService? tokens = null)
{
    internal const string Route = "oauth/token";
    [Function(nameof(InvoiceMcpOAuthToken))]
    public async Task<IActionResult> Run([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = Route)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        HttpResponse response = request.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        if (codes == null || tokens == null)
            return new NotFoundResult();
        if (codes.Resource != tokens.Resource)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        IFormCollection? form = await InvoiceMcpOAuthForm.ReadAsync(request, cancellationToken);
        if (form == null || form.Any(parameter => parameter.Value.Count != 1)
            || !InvoiceMcpOAuthForm.TryField(form, "grant_type", out string grantType))
            return Error("invalid_request");
        if (grantType != "authorization_code")
            return Error("unsupported_grant_type");
        if (!InvoiceMcpOAuthForm.TryField(form, "code", out string code)
            || !InvoiceMcpOAuthForm.TryField(form, "redirect_uri", out string redirectUri)
            || !InvoiceMcpOAuthForm.TryField(form, "resource", out string resource)
            || !InvoiceMcpOAuthForm.TryField(form, "code_verifier", out string verifier))
            return Error("invalid_request");

        bool headerCredentials = request.Headers.ContainsKey("Authorization");
        string clientId;
        string? clientSecret;
        if (headerCredentials)
        {
            if (InvoiceMcpOAuthForm.ContainsField(form, "client_id") || InvoiceMcpOAuthForm.ContainsField(form, "client_secret"))
                return Error("invalid_request");
            if (!TryReadBasic(request, out clientId, out clientSecret))
                return AuthenticationError(response);
        }
        else
        {
            if (!InvoiceMcpOAuthForm.TryField(form, "client_id", out clientId))
                return Error("invalid_request");
            clientSecret = InvoiceMcpOAuthForm.ContainsField(form, "client_secret") ? form["client_secret"][0] : null;
        }

        OAuthCodeRedemptionResult result = await codes.RedeemAsync(new OAuthCodeRedemption
        {
            Code = code,
            ClientId = clientId,
            RedirectUri = redirectUri,
            Resource = resource,
            CodeVerifier = verifier,
            ClientSecret = clientSecret,
        }, cancellationToken);
        if (headerCredentials && result.Error == "invalid_client")
            return AuthenticationError(response);
        if (result.Code is not { } redeemed || !tokens.Accepts(redeemed.Grant))
            return Error(result.Error ?? "invalid_grant");
        return new JsonResult(tokens.Issue(redeemed));
    }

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
