using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Niobium.Invoicing.Server.Authentication;

public static class InvoiceOAuthHttp
{
    public static void NoStore(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    public static JsonResult Error(string error, int status = StatusCodes.Status400BadRequest)
        => new(new { error }) { StatusCode = status };

    public static string? Value(IEnumerable<KeyValuePair<string, StringValues>> values, string key)
    {
        KeyValuePair<string, StringValues>[] matches = values.Where(pair => pair.Key == key).ToArray();
        return matches.Length == 1 && matches[0].Value.Count == 1 ? matches[0].Value[0] : null;
    }

    public static string Required(IEnumerable<KeyValuePair<string, StringValues>> values, string key)
        => Value(values, key) is { Length: > 0 } value ? value : throw new InvoiceOAuthException("invalid_request");

    public static async Task<Dictionary<string, StringValues>> FormAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(request.Method) || request.Query.Count != 0 || request.ContentLength is > 65536
            || !MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? type)
            || !String.Equals(type.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || (type.CharSet != null && !String.Equals(type.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
            throw new InvoiceOAuthException("invalid_request");
        using MemoryStream body = new();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await request.Body.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            if (body.Length + read > 65536)
                throw new InvoiceOAuthException("invalid_request");
            body.Write(buffer, 0, read);
        }
        try
        {
            using FormReader reader = new(new UTF8Encoding(false, true).GetString(body.ToArray()))
            {
                KeyLengthLimit = 128,
                ValueCountLimit = 24,
                ValueLengthLimit = 65536,
            };
            Dictionary<string, StringValues> form = await reader.ReadFormAsync(cancellationToken);
            if (form.Any(pair => pair.Value.Count != 1))
                throw new InvoiceOAuthException("invalid_request");
            return form;
        }
        catch (InvalidDataException) { throw new InvoiceOAuthException("invalid_request"); }
        catch (DecoderFallbackException) { throw new InvoiceOAuthException("invalid_request"); }
    }

    public static InvoiceOAuthClient AuthenticateClient(HttpRequest request, Dictionary<string, StringValues> form,
        string grantType, InvoiceOAuthPolicy policy)
    {
        string? clientId = Value(form, "client_id");
        string? secret = Value(form, "client_secret");
        string method = secret == null ? "none" : "client_secret_post";
        if (request.Headers.ContainsKey("Authorization"))
        {
            if (request.Headers.Authorization.Count != 1 || secret != null
                || !AuthenticationHeaderValue.TryParse(request.Headers.Authorization[0], out AuthenticationHeaderValue? authorization)
                || !String.Equals(authorization.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
                || String.IsNullOrWhiteSpace(authorization.Parameter) || authorization.Parameter.Length > 4096)
                throw new InvoiceOAuthException("invalid_client");
            string decoded;
            try { decoded = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(authorization.Parameter)); }
            catch (Exception error) when (error is FormatException or DecoderFallbackException)
            { throw new InvoiceOAuthException("invalid_client"); }
            int separator = decoded.IndexOf(':');
            if (separator < 1)
                throw new InvoiceOAuthException("invalid_client");
            string headerClient = WebUtility.UrlDecode(decoded[..separator]);
            if (clientId != null && clientId != headerClient)
                throw new InvoiceOAuthException("invalid_client");
            clientId = headerClient;
            secret = WebUtility.UrlDecode(decoded[(separator + 1)..]);
            method = "client_secret_basic";
        }
        if (String.IsNullOrWhiteSpace(clientId) || Value(form, "client_assertion") != null || Value(form, "client_assertion_type") != null)
            throw new InvoiceOAuthException("invalid_client");
        InvoiceOAuthClient client = policy.Client(clientId, grantType);
        if (client.TokenEndpointAuthMethod != method || (method != "none" && !client.MatchesSecret(secret)))
            throw new InvoiceOAuthException("invalid_client");
        return client;
    }
}
