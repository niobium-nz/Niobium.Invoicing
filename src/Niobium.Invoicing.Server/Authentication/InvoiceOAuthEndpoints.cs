using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server.Authentication;

/// <summary>Service-owned OAuth endpoints. Identity has no hosted login or consent page.</summary>
public sealed class InvoiceOAuthEndpoints(IOptions<InvoiceOAuthOptions> options, InvoiceOAuthPolicy policy,
    InvoiceOAuthTokens tokens, OAuthTransactionDomain transactions, InvoiceIdentityAuthentication authentication)
{
    public const string TokenRoute = "oauth/token";
    public const string AuthorizeRoute = "oauth/authorize";
    public const string LoginRoute = "oauth/login";

    [Function(nameof(InvoiceOAuthToken))]
    public async Task<IActionResult> InvoiceOAuthToken(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", Route = TokenRoute)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        InvoiceOAuthHttp.NoStore(request.HttpContext.Response);
        if (!HttpMethods.IsPost(request.Method))
        {
            request.HttpContext.Response.Headers.Allow = "POST";
            return InvoiceOAuthHttp.Error("invalid_request", StatusCodes.Status405MethodNotAllowed);
        }
        try
        {
            Dictionary<string, StringValues> form = await InvoiceOAuthHttp.FormAsync(request, cancellationToken);
            string grantType = InvoiceOAuthHttp.Required(form, "grant_type");
            if (grantType != TokenExchangeProtocol.GrantType && grantType != InvoiceOAuthOptions.CodeGrant)
                throw new InvoiceOAuthException("unsupported_grant_type");
            InvoiceOAuthClient client = InvoiceOAuthHttp.AuthenticateClient(request, form, grantType, policy);
            OAuthBusinessGrant grant;
            if (grantType == TokenExchangeProtocol.GrantType)
            {
                // Authenticate confidential clients first, then pass only exchange fields to the shared parser.
                Dictionary<string, StringValues> exchange = form.Where(pair => pair.Key != "client_secret")
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                exchange["client_id"] = client.ClientId;
                bool parsed = TokenExchangeRequest.TryParse(new FormCollection(exchange), out TokenExchangeRequest? subject, out string error);
                if (!parsed)
                    throw new InvoiceOAuthException(error);
                grant = await tokens.ExchangeAsync(subject!.SubjectToken, client, subject.Resource, subject.Scope, cancellationToken);
            }
            else
            {
                string resource = InvoiceOAuthHttp.Required(form, "resource");
                policy.Resource(resource);
                string callback = InvoiceOAuthHttp.Required(form, "redirect_uri");
                if (!client.RedirectUris.Contains(callback, StringComparer.Ordinal))
                    throw new InvoiceOAuthException("invalid_grant");
                OAuthBusinessGrant? redeemed = await transactions.RedeemAsync(InvoiceOAuthHttp.Required(form, "code"), client.ClientId,
                    callback, resource, InvoiceOAuthHttp.Required(form, "code_verifier"), cancellationToken);
                grant = redeemed ?? throw new InvoiceOAuthException("invalid_grant");
            }
            TokenExchangeResponse token = tokens.Issue(grant, client);
            // RFC 8693 issued_token_type is harmless on the code response, but no refresh token is issued.
            return new JsonResult(token);
        }
        catch (InvoiceOAuthException error)
        {
            int status = error.Error == "temporarily_unavailable" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest;
            if (error.Error == "invalid_client" && request.Headers.ContainsKey("Authorization"))
            {
                request.HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"Invoicing OAuth\"";
                status = StatusCodes.Status401Unauthorized;
            }
            return InvoiceOAuthHttp.Error(error.Error, status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return InvoiceOAuthHttp.Error("temporarily_unavailable", StatusCodes.Status503ServiceUnavailable); }
    }

    [Function(nameof(InvoiceOAuthAuthorize))]
    public async Task<IActionResult> InvoiceOAuthAuthorize(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = AuthorizeRoute)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        InvoiceOAuthHttp.NoStore(request.HttpContext.Response);
        if (!options.Value.Enabled)
            return new NotFoundResult();
        try
        {
            if (request.Query.Any(pair => pair.Value.Count != 1))
                throw new InvoiceOAuthException("invalid_request");
            InvoiceOAuthClient client = policy.Client(InvoiceOAuthHttp.Required(request.Query, "client_id"), InvoiceOAuthOptions.CodeGrant);
            string redirect = InvoiceOAuthHttp.Required(request.Query, "redirect_uri");
            if (!client.RedirectUris.Contains(redirect, StringComparer.Ordinal))
                throw new InvoiceOAuthException("invalid_request");
            if (InvoiceOAuthHttp.Value(request.Query, "response_type") != "code")
                throw new InvoiceOAuthException("unsupported_response_type");
            OAuthAuthorizationRequest authorization = policy.Authorization(client, redirect,
                InvoiceOAuthHttp.Required(request.Query, "resource"), InvoiceOAuthHttp.Value(request.Query, "scope"),
                InvoiceOAuthHttp.Required(request.Query, "state"), InvoiceOAuthHttp.Required(request.Query, "code_challenge"),
                InvoiceOAuthHttp.Required(request.Query, "code_challenge_method"));
            OAuthLoginTicket ticket = await transactions.CreateAsync(authorization, cancellationToken);
            request.HttpContext.Response.Cookies.Append(CookieName(ticket.Transaction), ticket.BrowserSecret, Cookie(ticket.ExpiresAt));
            return new RedirectResult(QueryHelpers.AddQueryString(policy.Settings.Issuer + "/" + LoginRoute, "transaction", ticket.Transaction));
        }
        catch (InvoiceOAuthException error) { return InvoiceOAuthHttp.Error(error.Error); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return InvoiceOAuthHttp.Error("temporarily_unavailable", StatusCodes.Status503ServiceUnavailable); }
    }

    [Function(nameof(InvoiceOAuthLogin))]
    public async Task<IActionResult> InvoiceOAuthLogin(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = LoginRoute)] HttpRequest request,
        CancellationToken cancellationToken)
    {
        InvoiceOAuthHttp.NoStore(request.HttpContext.Response);
        request.HttpContext.Response.Headers["Content-Security-Policy"] = "default-src 'none'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        request.HttpContext.Response.Headers["X-Frame-Options"] = "DENY";
        if (!options.Value.Enabled)
            return new NotFoundResult();
        try
        {
            if (HttpMethods.IsGet(request.Method))
            {
                if (request.Query.Any(pair => pair.Value.Count != 1))
                    throw new InvoiceOAuthException("invalid_request");
                string transaction = InvoiceOAuthHttp.Required(request.Query, "transaction");
                string browserSecret = BrowserSecret(request, transaction);
                OAuthAuthorizationRequest? pending = await transactions.ReadPendingAsync(transaction, browserSecret, cancellationToken);
                if (pending == null)
                    throw new InvoiceOAuthException("invalid_request");
                return Page(transaction, browserSecret, String.Empty, "Sign in to Niobium Invoicing.");
            }
            if (request.Headers.Origin.Count != 1 || request.Headers.Origin[0] != policy.Settings.Issuer)
                throw new InvoiceOAuthException("invalid_request");
            Dictionary<string, StringValues> form = await InvoiceOAuthHttp.FormAsync(request, cancellationToken);
            string handle = InvoiceOAuthHttp.Required(form, "transaction");
            string secret = BrowserSecret(request, handle);
            OAuthAuthorizationRequest? authorization = await transactions.BeginLoginAttemptAsync(handle, secret,
                InvoiceOAuthHttp.Required(form, "csrf"), cancellationToken);
            if (authorization == null)
                throw new InvoiceOAuthException("invalid_request");
            string username = InvoiceOAuthHttp.Required(form, "username");
            InvoiceIdentityLoginResult result = await authentication.LoginAsync(username,
                InvoiceOAuthHttp.Value(form, "credential") ?? String.Empty,
                InvoiceOAuthHttp.Required(form, "credential_kind"), InvoiceOAuthHttp.Value(form, "action") == "send-code", cancellationToken);
            if (result.Status != InvoiceIdentityLoginStatus.Authenticated)
                return Page(handle, secret, username, result.Status == InvoiceIdentityLoginStatus.Challenge
                    ? "Complete the sign-in challenge using the code provided by your configured Identity method."
                    : "Sign-in was not accepted. Check your credentials or restart sign-in.");

            InvoiceOAuthClient client = policy.Client(authorization.ClientId, InvoiceOAuthOptions.CodeGrant);
            // Revalidate the static callback and grant policy after login as well as before it.
            if (!client.RedirectUris.Contains(authorization.RedirectUri, StringComparer.Ordinal))
                throw new InvoiceOAuthException("invalid_request");
            OAuthBusinessGrant grant = await tokens.ExchangeAsync(result.Assertion!, client,
                authorization.Resource, authorization.Scope, cancellationToken);
            string? code = await transactions.AuthorizeAsync(handle, secret, grant, cancellationToken);
            if (code == null)
                throw new InvoiceOAuthException("invalid_grant");
            request.HttpContext.Response.Cookies.Delete(CookieName(handle), Cookie(null));
            return new RedirectResult(QueryHelpers.AddQueryString(authorization.RedirectUri, new Dictionary<string, string?>
            {
                ["code"] = code,
                ["state"] = authorization.State,
                ["iss"] = policy.Settings.Issuer,
            }));
        }
        catch (InvoiceOAuthException error) { return InvoiceOAuthHttp.Error(error.Error); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return InvoiceOAuthHttp.Error("temporarily_unavailable", StatusCodes.Status503ServiceUnavailable); }
    }

    [Function(nameof(InvoiceOAuthMetadata))]
    public IActionResult InvoiceOAuthMetadata(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = ".well-known/oauth-authorization-server")] HttpRequest request)
    {
        InvoiceOAuthHttp.NoStore(request.HttpContext.Response);
        if (!options.Value.Enabled)
            return new NotFoundResult();
        InvoiceOAuthOptions settings = policy.Settings;
        return new JsonResult(new
        {
            issuer = settings.Issuer,
            authorization_endpoint = settings.Issuer + "/" + AuthorizeRoute,
            token_endpoint = settings.Issuer + "/" + TokenRoute,
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { InvoiceOAuthOptions.CodeGrant, TokenExchangeProtocol.GrantType },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "none", "client_secret_basic", "client_secret_post" },
            scopes_supported = InvoiceOAuthOptions.SupportedScopes,
            authorization_response_iss_parameter_supported = true,
        });
    }

    public static string CookieName(string transaction) => "__Host-niobium-oauth-" + transaction;

    private static CookieOptions Cookie(DateTimeOffset? expires) => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Expires = expires, IsEssential = true,
    };

    private static string BrowserSecret(HttpRequest request, string transaction)
    {
        if (!OAuthTransaction.IsHandle(transaction) || !request.Cookies.TryGetValue(CookieName(transaction), out string? secret)
            || !OAuthTransaction.IsHandle(secret))
            throw new InvoiceOAuthException("invalid_request");
        return secret;
    }

    private ContentResult Page(string transaction, string browserSecret, string username, string message)
    {
        string encode(string value) => WebUtility.HtmlEncode(value);
        string content = $"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Niobium Invoicing sign-in</title></head>
            <body><main><h1>Niobium Invoicing</h1><p>{encode(message)}</p>
            <form method="post" action="{encode(policy.Settings.Issuer + "/" + LoginRoute)}">
            <input type="hidden" name="transaction" value="{encode(transaction)}"><input type="hidden" name="csrf" value="{encode(OAuthTransaction.Csrf(transaction, browserSecret))}">
            <p><label>Username or email <input name="username" value="{encode(username)}" maxlength="320" autocomplete="username" required></label></p>
            <p><label>Credential type <select name="credential_kind"><option value="password">Password</option><option value="code">Sign-in code</option></select></label></p>
            <p><label>Password or code <input name="credential" type="password" maxlength="1024" autocomplete="off"></label></p>
            <button name="action" value="sign-in">Sign in</button><button name="action" value="send-code">Request a sign-in code</button>
            </form><p>Code delivery must be supported by the configured Identity integration. No separate scope-consent page is required.</p></main></body></html>
            """;
        return new ContentResult { Content = content, ContentType = "text/html; charset=utf-8", StatusCode = StatusCodes.Status200OK };
    }
}
