using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server;

/// <summary>Authenticates the registered Invoicing integration through Identity's password contract.</summary>
public sealed class InvoiceMcpIdentityLogin(HttpClient identity, PrincipalParser parser, InvoiceIdentityResolver resolver,
    IOptions<IdentityServiceOptions> options) : IInvoiceMcpLogin
{
    public async Task<OAuthBusinessGrant?> AuthenticateAsync(string account, string password, string scope, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(options.Value.IDTokenAudience, "D", out Guid application) || application == Guid.Empty
            || String.IsNullOrWhiteSpace(account) || account.Any(value => Char.IsControl(value) || value is '|' or ':')
            || String.IsNullOrEmpty(password) || password.Any(Char.IsControl))
            return null;
        string[] requestedScopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!requestedScopes.Contains(InvoiceMcpTools.ReadRole, StringComparer.Ordinal)
            || requestedScopes.Any(value => value != InvoiceMcpTools.ReadRole && value != InvoiceMcpTools.DraftRole))
            return null;

        Uri? origin = identity.BaseAddress;
        if (origin == null || origin.Scheme != Uri.UriSchemeHttps || origin.AbsolutePath != "/"
            || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("The same-environment HTTPS Identity origin must be configured for browser sign-in.");
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(origin, "/auth"));
        request.Headers.CacheControl = new CacheControlHeaderValue
        {
            NoStore = true,
        };
        byte[] credentials = Encoding.UTF8.GetBytes(IdentityHelper.BuildIdentity(application, account) + ":PIN:" + password);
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

        ClaimsPrincipal authenticated;
        try
        {
            authenticated = await parser.ParseIdentityAssertionAsync(token, application.ToString("D"), cancellationToken);
        }
        catch (Niobium.ApplicationException)
        {
            return null;
        }

        InvoiceIdentityBinding? binding = resolver.Resolve(authenticated);
        if (binding?.MayReadMcp != true)
            return null;
        string granted = binding.MayCreateMcpDrafts && requestedScopes.Contains(InvoiceMcpTools.DraftRole, StringComparer.Ordinal)
            ? InvoiceMcpTools.ReadRole + " " + InvoiceMcpTools.DraftRole : InvoiceMcpTools.ReadRole;
        return new OAuthBusinessGrant(binding.IdentitySubjectId, binding.BillerId, binding.ManagementGroupId, granted);
    }
}
