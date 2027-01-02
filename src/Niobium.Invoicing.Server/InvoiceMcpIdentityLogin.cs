using System.Net;
using Niobium.Channel.Identity;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server;

/// <summary>Resolves a selected registered Invoicing application, acquires a shared verified Identity assertion,
/// and validates the resulting biller account. This adapter neither issues an access token nor owns credentials' HTTP protocol.</summary>
public sealed class InvoiceMcpIdentityLogin(HttpClient identity, InvoiceIdentityResolver resolver, PrincipalParser parser) : IInvoiceMcpLogin
{
    public async Task<BillerAccount?> AuthenticateAsync(Guid application, string account, string password, CancellationToken cancellationToken)
    {
        if (!Registered(application) || String.IsNullOrWhiteSpace(account) || account.Any(c => Char.IsControl(c) || c is '|' or ':')
            || String.IsNullOrEmpty(password) || password.Any(Char.IsControl))
            return null;
        AppLoginResponse result;
        try
        {
            // Preserve the existing submitted password string; the shared typed
            // request rejects structurally blank credentials. No legacy fallback.
            result = await Client(application).AuthenticateAsync(
                AppLoginRequest.Create(AppLoginEntry.Username(account, password)), cancellationToken);
        }
        catch (ArgumentException)
        {
            return null;
        }
        return await ResolveAsync(result, application, cancellationToken);
    }

    public async Task<BillerAccount?> VerifyEmailAsync(Guid application, string email, string code, CancellationToken cancellationToken)
    {
        if (!Registered(application) || !ValidEmail(email) || code is not { Length: 6 } || !code.All(Char.IsAsciiDigit))
            return null;
        AppLoginResponse result;
        try
        {
            result = await Client(application).AuthenticateAsync(
                AppLoginRequest.Create(AppLoginEntry.EmailVerification(email, code)), cancellationToken);
        }
        catch (ArgumentException)
        {
            return null;
        }
        return await ResolveAsync(result, application, cancellationToken);
    }

    public async Task<EmailRequest> RequestEmailAsync(Guid application, string email, CancellationToken cancellationToken)
    {
        if (!Registered(application))
            return new(HttpStatusCode.NotFound);
        if (!ValidEmail(email))
            return new(HttpStatusCode.BadRequest);
        try
        {
            AppLoginResponse result = await Client(application).AuthenticateAsync(
                AppLoginRequest.Create(AppLoginEntry.EmailDelivery(email)), cancellationToken);
            if (result.Outcome == AppLoginOutcome.DeliveryAccepted && result.StatusCode == HttpStatusCode.Accepted
                && result.RequestedMethod == AuthenticationKind.Email)
                return new(result.StatusCode, true);
            return new(result.Outcome == AppLoginOutcome.InvalidProtocolResponse ? HttpStatusCode.BadGateway : result.StatusCode);
        }
        catch (ArgumentException)
        {
            return new(HttpStatusCode.BadRequest);
        }
        catch (InvalidDataException)
        {
            return new(HttpStatusCode.BadGateway);
        }
    }

    private bool Registered(Guid application) => resolver.Select(application.ToString("D")) == application;

    private static bool ValidEmail(string? email) => email is { Length: > 0 and <= 50 }
        && email.All(c => Char.IsAscii(c) && !Char.IsWhiteSpace(c) && !Char.IsControl(c) && c is not ('|' or ':'));

    private Task<BillerAccount?> ResolveAsync(AppLoginResponse result, Guid application, CancellationToken cancellationToken)
        => result.Outcome == AppLoginOutcome.InteractiveAssertionVerified && result.StatusCode == HttpStatusCode.OK
            && result.AssertionResponse?.Token is { Length: > 0 and <= 8192 } token
            ? resolver.AuthenticateAsync(token, application, cancellationToken) : Task.FromResult<BillerAccount?>(null);

    private AppLoginClient Client(Guid application)
    {
        // Keep the existing host-validated, configured same-tier Identity origin
        // and independently validate the original assertion with the shared parser.
        Uri? origin = identity.BaseAddress;
        if (origin == null || origin.Scheme != Uri.UriSchemeHttps || origin.AbsolutePath != "/"
            || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("The same-environment HTTPS Identity origin must be configured for browser sign-in.");
        var selected = new IdentityAssertionOptions(application, origin.GetLeftPart(UriPartial.Authority), "/auth");
        return new AppLoginClient(identity, selected, parser.ParseIdentityAssertionAsync);
    }
}
