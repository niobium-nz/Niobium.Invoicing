using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Validates an interactive Identity sign-in and returns the matching invoicing entitlement.</summary>
public interface IInvoiceMcpLogin
{
    Task<OAuthBusinessGrant?> AuthenticateAsync(string account, string password, string scope, CancellationToken cancellationToken);
}

/// <summary>Handles the browser side of a registered MCP client's authorization-code request.</summary>
public sealed class InvoiceMcpOAuthBrowser(OAuthAuthorizationCodeFlow? codes = null, OAuthTransactionDomain? transactions = null,
    IInvoiceMcpLogin? login = null, InvoiceMcpOAuthTokenService? tokens = null)
{
    internal const string AuthorizeRoute = "oauth/authorize";
    private const string SignInRoute = "oauth/login";
    private const string CookiePrefix = "__Host-invoicing-oauth-";
    private static readonly HashSet<string> ResponseParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "state", "iss", "error", "error_description", "error_uri",
    };

    [Function(nameof(InvoiceMcpOAuthAuthorize))]
    public async Task<IActionResult> InvoiceMcpOAuthAuthorize([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = AuthorizeRoute)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        ProtectBrowserResponse(request.HttpContext.Response);
        if (codes == null || transactions == null || login == null || tokens == null)
            return new NotFoundResult();
        if (codes.Resource != tokens.Resource)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);

        IQueryCollection query = request.Query;
        if (query.Count > 16 || query.Any(field => field.Value.Count != 1))
            return new BadRequestResult();
        OAuthAuthorizationRequest authorization = new(QueryValue(query, "client_id"), QueryValue(query, "redirect_uri"),
            QueryValue(query, "resource"), QueryValue(query, "scope"), QueryValue(query, "state"), QueryValue(query, "code_challenge"));
        if (!Uri.TryCreate(authorization.RedirectUri, UriKind.Absolute, out Uri? callback)
            || QueryHelpers.ParseQuery(callback.Query).Keys.Any(ResponseParameters.Contains))
            return new BadRequestResult();
        OAuthAuthorizationResult result = await codes.BeginAsync(authorization, QueryValue(query, "response_type"),
            QueryValue(query, "code_challenge_method"), cancellationToken);
        if (result.Ticket is not { } ticket)
            return result.MayRedirect
                ? AuthorizationResponse(request.HttpContext.Response, authorization, tokens.Issuer, "error", result.Error ?? "invalid_request")
                : new BadRequestResult();

        CookieOptions cookie = BrowserCookie();
        cookie.Expires = ticket.ExpiresAt;
        request.HttpContext.Response.Cookies.Append(CookiePrefix + ticket.Transaction, ticket.BrowserSecret, cookie);
        return SignInForm(request.HttpContext.Response, callback, ticket.Transaction, ticket.Csrf, failed: false);
    }

    [Function(nameof(InvoiceMcpOAuthSignIn))]
    public async Task<IActionResult> InvoiceMcpOAuthSignIn([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = SignInRoute)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        ProtectBrowserResponse(request.HttpContext.Response);
        if (codes == null || transactions == null || login == null || tokens == null)
            return new NotFoundResult();
        if (codes.Resource != tokens.Resource)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);

        IFormCollection? form = await InvoiceMcpOAuthForm.ReadAsync(request, cancellationToken);
        if (form == null || form.Count != 4 || form.Any(field => field.Value.Count != 1)
            || !InvoiceMcpOAuthForm.TryField(form, "transaction", out string transaction)
            || !InvoiceMcpOAuthForm.TryField(form, "csrf", out string csrf)
            || !InvoiceMcpOAuthForm.TryField(form, "account", out string account)
            || !InvoiceMcpOAuthForm.TryField(form, "password", out string password))
            return new BadRequestResult();
        if (transaction.Length != 43 || !transaction.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            || !request.Cookies.TryGetValue(CookiePrefix + transaction, out string? browserSecret))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        OAuthAuthorizationRequest? authorization = await transactions.BeginLoginAttemptAsync(transaction, browserSecret, csrf, cancellationToken);
        if (authorization == null)
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        OAuthBusinessGrant? grant = await login.AuthenticateAsync(account, password, authorization.Scope, cancellationToken);
        if (grant == null)
            return SignInForm(request.HttpContext.Response, new Uri(authorization.RedirectUri), transaction, csrf, failed: true);
        string? code = await transactions.AuthorizeAsync(transaction, browserSecret, grant, cancellationToken);
        if (code == null)
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        request.HttpContext.Response.Cookies.Delete(CookiePrefix + transaction, BrowserCookie());
        return AuthorizationResponse(request.HttpContext.Response, authorization, tokens.Issuer, "code", code);
    }

    private static IActionResult AuthorizationResponse(HttpResponse response, OAuthAuthorizationRequest authorization, string issuer,
        string name, string value)
    {
        response.Headers.Location = QueryHelpers.AddQueryString(authorization.RedirectUri, new Dictionary<string, string?>
        {
            [name] = value,
            ["state"] = authorization.State is { Length: > 0 and <= 1024 } ? authorization.State : null,
            ["iss"] = issuer,
        });
        return new StatusCodeResult(StatusCodes.Status303SeeOther);
    }

    private static string QueryValue(IQueryCollection query, string name) => query.Keys.Contains(name, StringComparer.Ordinal)
        ? query[name].ToString() : String.Empty;

    private static void ProtectBrowserResponse(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.XContentTypeOptions = "nosniff";
    }

    private static CookieOptions BrowserCookie() => new()
    {
        HttpOnly = true,
        Secure = true,
        Path = "/",
        SameSite = SameSiteMode.Lax,
    };

    private static ContentResult SignInForm(HttpResponse response, Uri callback, string transaction, string csrf, bool failed)
    {
        string callbackOrigin = callback.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        response.Headers["Content-Security-Policy"] = $"default-src 'none'; form-action 'self' {callbackOrigin}; base-uri 'none'; frame-ancestors 'none'";
        string message = failed ? "<p role=\"alert\">Sign-in failed. Check your credentials or restart from the app.</p>" : String.Empty;
        string html = $$"""
            <!doctype html>
            <html lang="en">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Sign in to Niobium Invoicing</title>
            <main>
              <h1>Sign in to Niobium Invoicing</h1>
              {{message}}
              <form action="/{{SignInRoute}}" method="post">
                <input type="hidden" name="transaction" value="{{HtmlEncoder.Default.Encode(transaction)}}">
                <input type="hidden" name="csrf" value="{{HtmlEncoder.Default.Encode(csrf)}}">
                <p><label>Account <input name="account" autocomplete="username" required></label></p>
                <p><label>Password <input type="password" name="password" autocomplete="current-password" required></label></p>
                <button type="submit">Sign in</button>
              </form>
            </main>
            </html>
            """;
        return new ContentResult
        {
            Content = html,
            ContentType = "text/html; charset=utf-8",
            StatusCode = failed ? StatusCodes.Status401Unauthorized : StatusCodes.Status200OK,
        };
    }
}
