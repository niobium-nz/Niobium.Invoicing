using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Authenticates the registered Invoicing integration through Identity's password and verified email contracts.</summary>
public sealed class InvoiceMcpIdentityLogin(HttpClient identity, InvoiceIdentityResolver resolver) : IInvoiceMcpLogin
{
    public Task<BillerAccount?> AuthenticateAsync(Guid application, string account, string password, CancellationToken cancellationToken)
        => String.IsNullOrEmpty(password) ? Task.FromResult<BillerAccount?>(null)
            : SignInAsync(application, account, "PIN:" + password, cancellationToken);

    public Task<BillerAccount?> VerifyEmailAsync(Guid application, string email, Guid challenge, string code, CancellationToken cancellationToken)
        => challenge != Guid.Empty && code.Length == 8 && code.All(Char.IsAsciiDigit)
            ? SignInAsync(application, email, $"EMAIL:{challenge:N}:{code}", cancellationToken)
            : Task.FromResult<BillerAccount?>(null);

    private async Task<BillerAccount?> SignInAsync(Guid application, string account, string credential, CancellationToken cancellationToken)
    {
        if (resolver.Select(application.ToString("D")) != application
            || String.IsNullOrWhiteSpace(account) || account.Any(value => Char.IsControl(value) || value is '|' or ':')
            || credential.Any(Char.IsControl))
            return null;
        Uri origin = IdentityOrigin();
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(origin, "/auth"));
        request.Headers.CacheControl = new CacheControlHeaderValue
        {
            NoStore = true,
        };
        byte[] credentials = Encoding.UTF8.GetBytes(IdentityHelper.BuildIdentity(application, account) + ":" + credential);
        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credentials));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credentials);
        }

        using HttpResponseMessage response = await identity.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK || !response.Headers.TryGetValues("Authorization", out IEnumerable<string>? headers))
            return null;
        string[] assertions = headers.Take(2).ToArray();
        if (assertions.Length != 1 || !AuthenticationHeaderValue.TryParse(assertions[0], out AuthenticationHeaderValue? assertion)
            || !String.Equals(assertion.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || assertion.Parameter is not { Length: > 0 and <= 8192 } token)
            return null;

        return await resolver.AuthenticateAsync(token, application, cancellationToken);
    }

    public async Task<EmailRequest> RequestEmailAsync(Guid application, string email, CancellationToken cancellationToken)
    {
        if (resolver.Select(application.ToString("D")) != application)
            return new(HttpStatusCode.NotFound);
        Uri origin = IdentityOrigin();
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(origin, $"/applications/{application:D}/email-challenges"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        request.Content = JsonContent.Create(new { email });
        using HttpResponseMessage response = await identity.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Accepted)
            return new(response.StatusCode);
        if (response.Content.Headers.ContentLength > 1024 || response.Content.Headers.ContentType?.MediaType != "application/json")
            return new(HttpStatusCode.BadGateway);
        try
        {
            await response.Content.LoadIntoBufferAsync(1024, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.ValueKind == JsonValueKind.Object && body.EnumerateObject().Count() == 1
                && body.TryGetProperty("challengeId", out var id) && id.ValueKind == JsonValueKind.String
                && id.TryGetGuid(out Guid value) && value != Guid.Empty)
                return new(HttpStatusCode.Accepted, value);
        }
        catch (JsonException)
        {
            return new(HttpStatusCode.BadGateway);
        }
        return new(HttpStatusCode.BadGateway);
    }

    private Uri IdentityOrigin()
    {
        Uri? origin = identity.BaseAddress;
        if (origin == null || origin.Scheme != Uri.UriSchemeHttps || origin.AbsolutePath != "/"
            || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("The same-environment HTTPS Identity origin must be configured for browser sign-in.");
        return origin;
    }
}
