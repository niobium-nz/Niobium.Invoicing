using System.Net;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

public readonly record struct EmailRequest(HttpStatusCode Status, Guid Challenge = default);

/// <summary>Validates an interactive Identity sign-in and returns the matching invoicing entitlement.</summary>
public interface IInvoiceMcpLogin
{
    Task<EmailRequest> RequestEmailAsync(Guid application, string email, CancellationToken cancellationToken);
    Task<BillerAccount?> VerifyEmailAsync(Guid application, string email, Guid challenge, string code, CancellationToken cancellationToken);
    Task<BillerAccount?> AuthenticateAsync(Guid application, string account, string password, CancellationToken cancellationToken);
}

/// <summary>Handles the browser side of a registered MCP client's authorization-code request.</summary>
public sealed partial class InvoiceMcpOAuthBrowser(OAuthAuthorizationCodeFlow? codes = null, OAuthTransactionDomain? transactions = null,
    IInvoiceMcpLogin? login = null, InvoiceMcpOAuthTokenService? tokens = null,
    InvoiceIdentityResolver? identities = null, IBillerRegistration? registration = null)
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
        if (codes == null || transactions == null || login == null || tokens == null || identities == null || registration == null)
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
        return SignInForm(request.HttpContext.Response, callback, authorization.Scope, ticket.Transaction, ticket.Csrf, failed: false);
    }

    [Function(nameof(InvoiceMcpOAuthSignIn))]
    public async Task<IActionResult> InvoiceMcpOAuthSignIn([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = SignInRoute)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        ProtectBrowserResponse(request.HttpContext.Response);
        if (codes == null || transactions == null || login == null || tokens == null || identities == null || registration == null)
            return new NotFoundResult();
        if (codes.Resource != tokens.Resource)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);

        IFormCollection? form = await InvoiceMcpOAuthForm.ReadAsync(request, cancellationToken);
        bool email = form != null && InvoiceMcpOAuthForm.ContainsField(form, "email");
        bool verify = email && InvoiceMcpOAuthForm.ContainsField(form!, "code");
        string credential = String.Empty;
        if (form == null || form.Count != (form.ContainsKey("application") ? 5 : 4) - (email && !verify ? 1 : 0)
            || form.Any(field => field.Value.Count != 1)
            || !InvoiceMcpOAuthForm.TryField(form, "transaction", out string transaction)
            || !InvoiceMcpOAuthForm.TryField(form, "csrf", out string csrf)
            || !InvoiceMcpOAuthForm.TryField(form, email ? "email" : "account", out string account)
            || ((!email || verify) && !InvoiceMcpOAuthForm.TryField(form, verify ? "code" : "password", out credential))
            || (email && (account.Length > 50 || account.Any(c => Char.IsControl(c) || c is '|' or ':')))
            || (verify && (credential.Length != 8 || !credential.All(Char.IsAsciiDigit))))
            return new BadRequestResult();
        if (transaction.Length != 43 || !transaction.All(character => Char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            || !request.Cookies.TryGetValue(CookiePrefix + transaction, out string? browserSecret))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        Guid? selected = identities.Select(form.TryGetValue("application", out var requested) ? requested.ToString() : null);
        if (selected is not Guid application)
            return new BadRequestResult();
        OAuthLoginAction action = verify ? OAuthLoginAction.VerifyEmail
            : email ? OAuthLoginAction.RequestEmail : OAuthLoginAction.Password;
        OAuthLoginAttempt? attempt = await transactions.BeginLoginAttemptAsync(transaction, browserSecret, csrf,
            cancellationToken, application, action);
        if (attempt == null)
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        OAuthAuthorizationRequest authorization = attempt.Request;

        ContentResult Failure(string reason, int status) => SignInForm(request.HttpContext.Response,
            new Uri(authorization.RedirectUri), authorization.Scope, transaction, csrf, true, application, reason, status);
        BillerAccount? authenticated;
        try
        {
            if (email && !verify)
            {
                EmailRequest result = await login.RequestEmailAsync(application, account, cancellationToken);
                if (result.Status != HttpStatusCode.Accepted || result.Challenge == Guid.Empty)
                    return result.Status switch
                    {
                        HttpStatusCode.BadRequest => Failure("Enter a valid email address of up to 50 characters.", StatusCodes.Status400BadRequest),
                        HttpStatusCode.TooManyRequests => Failure("Please wait before requesting another code.", StatusCodes.Status429TooManyRequests),
                        _ => Failure("Email sign-in is unavailable. Please try again later.", StatusCodes.Status503ServiceUnavailable),
                    };
                bool bound = await transactions.BindEmailAsync(transaction, browserSecret, application, account,
                    result.Challenge, attempt.Number, cancellationToken);
                return bound ? VerificationForm(request.HttpContext.Response, authorization, transaction, csrf, application, account, false)
                    : new StatusCodeResult(StatusCodes.Status403Forbidden);
            }
            if (verify)
            {
                Guid? challenge = await transactions.EmailChallengeAsync(transaction, browserSecret, application, account,
                    attempt.Number, cancellationToken);
                if (challenge == null)
                    return new StatusCodeResult(StatusCodes.Status403Forbidden);
                authenticated = await login.VerifyEmailAsync(application, account, challenge.Value, credential, cancellationToken);
                if (authenticated == null)
                    return VerificationForm(request.HttpContext.Response, authorization, transaction, csrf, application, account, true);
            }
            else
                authenticated = await login.AuthenticateAsync(application, account, credential, cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or IOException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Failure("We could not reach Niobium.Identity. Try signing in again.", StatusCodes.Status503ServiceUnavailable);
        }
        if (authenticated == null || authenticated.ApplicationId != application || authenticated.UserId == Guid.Empty)
            return SignInForm(request.HttpContext.Response, new Uri(authorization.RedirectUri), authorization.Scope, transaction, csrf, failed: true, application);
        OAuthBusinessGrant grant = new(authenticated.UserId, authenticated.UserId, application, authorization.Scope);
        RegistrationStatus status = await registration.CheckAsync(authenticated, cancellationToken);
        if (status == RegistrationStatus.Missing)
        {
            bool pending = await transactions.RequireRegistrationAsync(transaction, browserSecret, grant, attempt.Number, cancellationToken);
            return pending ? RegistrationForm(request.HttpContext.Response, authorization, transaction, csrf)
                : new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
        if (status != RegistrationStatus.Active)
            return ProfileFailure(status);
        return await FinishAsync(request, transaction, browserSecret, authorization, grant, attempt.Number, cancellationToken);
    }

    private async Task<IActionResult> FinishAsync(HttpRequest request, string transaction, string browserSecret,
        OAuthAuthorizationRequest authorization, OAuthBusinessGrant grant, int attempt, CancellationToken cancellationToken)
    {
        string? code = await transactions!.AuthorizeAsync(transaction, browserSecret, grant, attempt, cancellationToken);
        if (code == null)
            return new StatusCodeResult(StatusCodes.Status403Forbidden);

        HttpResponse response = request.HttpContext.Response;
        response.Cookies.Delete(CookiePrefix + transaction, BrowserCookie());
        response.Headers.Append("Vary", "Accept");
        // A human submitting an HTML form needs the result of the sign-in before
        // returning to the client. Non-HTML clients retain the existing 303.
        if (request.GetTypedHeaders().Accept.Any(type => type.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            && type.Quality.GetValueOrDefault(1) > 0))
            return CompletionPage(response, AuthorizationCallback(authorization, tokens!.Issuer, "code", code));
        return AuthorizationResponse(response, authorization, tokens!.Issuer, "code", code);
    }

    private static IActionResult AuthorizationResponse(HttpResponse response, OAuthAuthorizationRequest authorization, string issuer,
        string name, string value)
    {
        response.Headers.Location = AuthorizationCallback(authorization, issuer, name, value);
        return new StatusCodeResult(StatusCodes.Status303SeeOther);
    }

    private static string AuthorizationCallback(OAuthAuthorizationRequest authorization, string issuer, string name, string value)
        => QueryHelpers.AddQueryString(authorization.RedirectUri, new Dictionary<string, string?>
        {
            [name] = value,
            ["state"] = authorization.State is { Length: > 0 and <= 1024 } ? authorization.State : null,
            ["iss"] = issuer,
        });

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

    private ContentResult VerificationForm(HttpResponse response, OAuthAuthorizationRequest authorization,
        string transaction, string csrf, Guid application, string email, bool failed)
    {
        string style = PageStyle(response, new Uri(authorization.RedirectUri).GetLeftPart(UriPartial.Authority));
        string instruction = tokens!.Issuer.TrimEnd('/') == "https://test.api.invoicing.niobium.co.nz"
            ? "No email is sent in TEST. Ask the TEST operator for your code."
            : "Check your email for an eight-digit code. It expires in ten minutes.";
        string message = failed ? """<p role="alert">That code was invalid or expired. Try again or restart sign-in.</p>""" : String.Empty;
        return new ContentResult
        {
            ContentType = "text/html; charset=utf-8",
            StatusCode = failed ? StatusCodes.Status401Unauthorized : StatusCodes.Status200OK,
            Content = $$"""
                <!doctype html>
                <html lang="en">
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>Verify your email · Niobium Invoicing</title>
                {{style}}
                <main>
                  <p class="brand">Niobium Invoicing</p>
                  <h1>Verify your email</h1>
                  <p><strong>{{HtmlEncoder.Default.Encode(email)}}</strong></p>
                  <p id="instructions">{{instruction}}</p>
                  {{message}}
                  <p>After verification and any required registration, you can return to {{ConnectingAppName(new Uri(authorization.RedirectUri))}} to finish connecting.</p>
                  {{RequestedWorkflowPermissions(authorization.Scope)}}
                  <form action="/{{SignInRoute}}" method="post">
                    <input type="hidden" name="transaction" value="{{HtmlEncoder.Default.Encode(transaction)}}">
                    <input type="hidden" name="csrf" value="{{HtmlEncoder.Default.Encode(csrf)}}">
                    <input type="hidden" name="application" value="{{application:D}}">
                    <input type="hidden" name="email" value="{{HtmlEncoder.Default.Encode(email)}}">
                    <p><label>One-time code
                      <input name="code" type="text" autocomplete="one-time-code" inputmode="numeric"
                        pattern="[0-9]{8}" minlength="8" maxlength="8" required aria-describedby="instructions">
                    </label></p>
                    <button type="submit">Verify and continue</button>
                  </form>
                </main>
                </html>
                """,
        };
    }

    private ContentResult SignInForm(HttpResponse response, Uri callback, string scopes, string transaction, string csrf, bool failed, Guid? selected = null,
        string? registrationError = null, int errorStatus = StatusCodes.Status401Unauthorized)
    {
        string callbackOrigin = callback.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        string style = PageStyle(response, callbackOrigin);
        string message = failed ? "<p role=\"alert\">Sign-in failed. Check your credentials or restart from the app.</p>" : String.Empty;
        if (registrationError != null)
            message = $"<p role=\"alert\">{HtmlEncoder.Default.Encode(registrationError)}</p>";
        string GroupPicker(IReadOnlyList<Guid> apps)
        {
            if (selected is Guid id)
                return $"<p>Selected group <strong>{id:D}</strong></p><input type=\"hidden\" name=\"application\" value=\"{id:D}\">";
            if (identities!.Applications.Count == 1)
                return String.Empty;
            return "<p><label>Management group <select name=\"application\" required><option value=\"\">Choose a group</option>"
                + String.Concat(apps.Select(app => $"<option value=\"{app:D}\">{app:D}</option>"))
                + "</select></label></p>";
        }
        string groups = GroupPicker(identities!.Applications);
        string signUp = String.Empty;
        if (identities.Applications.Count > 0)
        {
            string open = registrationError == null ? String.Empty : " open";
            signUp = $$"""
              <details{{open}}>
                <summary>Sign in or create a free account with email</summary>
                <p>Verify your email with a one-time code. New users can then register as a biller.</p>
                <form action="/{{SignInRoute}}" method="post">
                  <input type="hidden" name="transaction" value="{{HtmlEncoder.Default.Encode(transaction)}}">
                  <input type="hidden" name="csrf" value="{{HtmlEncoder.Default.Encode(csrf)}}">
                  {{groups}}
                  <p><label>Email address
                    <input type="email" name="email" autocomplete="email" maxlength="50" required>
                  </label></p>
                  <button type="submit">Request a code</button>
                </form>
              </details>
              """;
        }
        string html = $$"""
            <!doctype html>
            <html lang="en">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Sign in to Niobium Invoicing</title>
            {{style}}
            <main>
              <p class="brand">Niobium Invoicing</p>
              <h1>Sign in</h1>
              <p>Use your Niobium.Identity account. If this is your first visit, you can register as a biller for free after signing in.</p>
              {{message}}
              <p>After signing in and any required registration, you can return to {{ConnectingAppName(callback)}} to finish connecting.</p>
              {{RequestedWorkflowPermissions(scopes)}}
              <form action="/{{SignInRoute}}" method="post">
                <input type="hidden" name="transaction" value="{{HtmlEncoder.Default.Encode(transaction)}}">
                <input type="hidden" name="csrf" value="{{HtmlEncoder.Default.Encode(csrf)}}">
                {{groups}}
                <p><label>Account <input name="account" autocomplete="username" required></label></p>
                <p><label>Password <input type="password" name="password" autocomplete="current-password" required></label></p>
                <button type="submit">Sign in</button>
              </form>
              {{signUp}}
            </main>
            </html>
            """;
        return new ContentResult
        {
            Content = html,
            ContentType = "text/html; charset=utf-8",
            StatusCode = failed ? errorStatus : StatusCodes.Status200OK,
        };
    }
}
