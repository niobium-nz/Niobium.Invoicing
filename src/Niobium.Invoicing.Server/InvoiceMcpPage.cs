using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

public sealed partial class InvoiceMcpOAuthBrowser
{
    private static bool IsChatGptCallback(Uri callback)
        => callback.Scheme == Uri.UriSchemeHttps && callback.IsDefaultPort
            && callback.IdnHost == "chatgpt.com" && callback.AbsolutePath == "/connector_platform_oauth_redirect";

    private static string ConnectingAppName(Uri callback) => IsChatGptCallback(callback) ? "ChatGPT" : "the connecting app";

    // This page confirms the local authentication and grant, never the client's
    // subsequent code redemption. The only outgoing URL is the validated callback.
    private static ContentResult CompletionPage(HttpResponse response, string destination)
    {
        Uri callback = new(destination);
        bool chatGpt = IsChatGptCallback(callback);
        string name = ConnectingAppName(callback);
        string origin = callback.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        string style = PageStyle(response, origin);
        string next = chatGpt
            ? "ChatGPT may return you to the Plugins page. Check that Niobium Invoicing is connected there."
            : "Check the connection status in the app you return to.";
        return new ContentResult
        {
            StatusCode = StatusCodes.Status200OK,
            ContentType = "text/html; charset=utf-8",
            Content = $$"""
                <!doctype html>
                <html lang="en">
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>Signed in successfully · Niobium Invoicing</title>
                {{style}}
                <main>
                  <p class="brand">Niobium Invoicing</p>
                  <h1>Signed in successfully</h1>
                  <p>Your account has been verified and the requested Invoicing access has been authorized.</p>
                  <p>Continue to {{name}} to finish connecting. {{next}}</p>
                  <p><a class="continue" rel="noreferrer" href="{{HtmlEncoder.Default.Encode(destination)}}">Continue to {{name}}</a></p>
                  <p class="destination">You’ll return to <strong>{{HtmlEncoder.Default.Encode(origin)}}</strong>.</p>
                  <p>If the link expires (two minutes), restart the connection in {{name}}.</p>
                </main>
                </html>
                """,
        };
    }

    private static string RequestedWorkflowPermissions(string scopes)
    {
        string[] granted = scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<string> actions = [];
        if (granted.Contains(InvoiceMcpScopePolicy.Directory, StringComparer.Ordinal))
            actions.Add("<li>Browse your customers and saved invoices, and preview issuance.</li>");
        if (granted.Contains(InvoiceMcpScopePolicy.Customers, StringComparer.Ordinal))
            actions.Add("<li>Create, update and disable your customers.</li>");
        if (granted.Contains(InvoiceMcpScopePolicy.Issue, StringComparer.Ordinal))
            actions.Add("<li>Issue invoices. This does not send them or collect payments.</li>");
        return actions.Count == 0 ? String.Empty
            : "<section aria-label=\"Requested access\"><p>Continuing grants the connecting app additional access:</p><ul>"
                + String.Concat(actions) + "</ul><p>Close this page if you do not want to grant this access.</p></section>";
    }

    // Connect and registration pages have no scripts, external resources or third-party fonts.
    private static string PageStyle(HttpResponse response, string callbackOrigin)
    {
        string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        response.Headers["Content-Security-Policy"] =
            $"default-src 'none'; form-action 'self' {callbackOrigin}; style-src 'nonce-{nonce}'; base-uri 'none'; frame-ancestors 'none'";
        return $$"""
            <style nonce="{{nonce}}">
            * { box-sizing: border-box }
            body { background: #f4f7fa; color: #152b3f; font: 1rem/1.5 system-ui, sans-serif; margin: 0; padding: 4vh 1rem }
            main { max-width: 34rem; margin: auto; background: #fff; padding: clamp(1rem,5vw,2.25rem);
              border: 1px solid #d7e1e7; border-radius: 1rem; box-shadow: 0 .4rem 1.5rem #183e5710 }
            h1 { font-size: 1.6rem; line-height: 1.2; margin: .5rem 0 }
            .brand { font-weight: 700; color: #00665d; margin: 0 0 1rem }
            fieldset { border: 0; padding: 0; margin: 1.25rem 0; min-width: 0 }
            legend, summary { font-weight: 650; font-size: 1.05rem; padding: 0 }
            form + details { margin-top: 1.25rem }
            strong { overflow-wrap: anywhere }
            details { border-top: 1px solid #d7e1e7 }
            summary { padding: .85rem 0; cursor: pointer }
            label { display: block; font-weight: 550 }
            input, textarea, select, button { font: inherit; color: inherit; padding: .65rem .8rem;
              border: 1px solid #7891a3; border-radius: .5rem; width: 100%; min-height: 2.8rem; margin-top: .35rem }
            input, textarea, select { background: white }
            textarea { resize: vertical }
            button { background: #00665d; color: white; font-weight: 650; border: 0; cursor: pointer }
            button:hover { background: #004c45 }
            a.continue { display: block; text-align: center; text-decoration: none; background: #00665d;
              color: white; font-weight: 650; padding: .75rem .8rem; border-radius: .5rem }
            a.continue:hover { background: #004c45 }
            .destination { color: #435d70; font-size: .95rem }
            button[value=cancel] { background: transparent; color: #175365 }
            button[value=cancel]:hover { background: #edf4f7 }
            :focus-visible { outline: 3px solid #2162ca; outline-offset: 3px }
            [role=alert] { display: block; color: #a3222e; margin-top: .4rem }
            [aria-invalid=true] { border-color: #a3222e }
            </style>
            """;
    }
}
