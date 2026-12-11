using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Niobium.Invoicing.Server.Authentication;

public enum InvoiceIdentityLoginStatus
{
    Rejected,
    Challenge,
    Authenticated,
}

public sealed record InvoiceIdentityLoginResult(InvoiceIdentityLoginStatus Status, string? Assertion = null);

/// <summary>Calls the headless Identity authentication API without browser cookies or forwarded service bearer tokens.</summary>
public sealed class InvoiceIdentityAuthentication(HttpClient http, InvoiceOAuthPolicy policy)
{
    public async Task<InvoiceIdentityLoginResult> LoginAsync(string username, string credential, string credentialKind,
        bool sendCode, CancellationToken cancellationToken)
    {
        if (String.IsNullOrWhiteSpace(username) || username.Length > 320 || username.Any(Char.IsControl)
            || username.Contains(':') || username.Contains('|') || credential.Length > 1024 || credential.Contains(':')
            || (credentialKind != "password" && credentialKind != "code"))
            throw new InvoiceOAuthException("invalid_request");
        string presented = sendCode ? String.Empty : credentialKind == "code" ? "TOTP|" + credential : credential;
        if (!sendCode && (String.IsNullOrEmpty(credential) || (credentialKind == "code"
            && (credential.Length != 6 || !credential.All(Char.IsAsciiDigit)))))
            return new InvoiceIdentityLoginResult(InvoiceIdentityLoginStatus.Rejected);
        InvoiceOAuthOptions settings = policy.Settings;
        using HttpRequestMessage request = new(HttpMethod.Post, settings.IdentityAuthenticationEndpoint);
        string value = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.IdentityApplicationId:D}|{username.Trim()}:{presented}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", value);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            return new InvoiceIdentityLoginResult(InvoiceIdentityLoginStatus.Challenge);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new InvoiceIdentityLoginResult(InvoiceIdentityLoginStatus.Rejected);
        if (response.StatusCode != HttpStatusCode.OK || !response.Headers.TryGetValues("Authorization", out IEnumerable<string>? headers))
            throw new InvoiceOAuthException("temporarily_unavailable");
        string[] values = headers.ToArray();
        if (values.Length != 1 || values[0].Length > 65536 || !AuthenticationHeaderValue.TryParse(values[0], out AuthenticationHeaderValue? token)
            || !String.Equals(token.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || String.IsNullOrWhiteSpace(token.Parameter))
            throw new InvoiceOAuthException("temporarily_unavailable");
        // The caller must validate this assertion before assigning any business identity.
        return new InvoiceIdentityLoginResult(InvoiceIdentityLoginStatus.Authenticated, token.Parameter);
    }
}
