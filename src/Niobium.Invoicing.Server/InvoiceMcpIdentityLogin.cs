using System.Net;
using Niobium.Channel.Identity;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Resolves a selected registered Invoicing application, acquires a shared Identity assertion,
/// and validates the resulting biller account. This adapter neither issues an access token nor owns credentials' HTTP protocol.</summary>
public sealed class InvoiceMcpIdentityLogin(HttpClient identity, InvoiceIdentityResolver resolver) : IInvoiceMcpLogin
{
    public async Task<BillerAccount?> AuthenticateAsync(Guid application, string account, string password, CancellationToken cancellationToken)
    {
        if (!Registered(application) || String.IsNullOrEmpty(password))
            return null;
        IdentityAssertionOptions selected = AssertionOptions(application);
        AccessTokenResponse result;
        try
        {
            result = await new PasswordIdentityAssertionClient(identity, selected).AuthenticateAsync(
                new PasswordIdentityCredential(account, password), cancellationToken);
        }
        catch (ArgumentException)
        {
            return null;
        }
        return await ResolveAsync(result, application, cancellationToken);
    }

    public async Task<BillerAccount?> VerifyEmailAsync(Guid application, string email, Guid challenge, string code, CancellationToken cancellationToken)
    {
        if (!Registered(application) || challenge == Guid.Empty || code is not { Length: 8 } || !code.All(Char.IsAsciiDigit))
            return null;
        IdentityAssertionOptions selected = AssertionOptions(application);
        AccessTokenResponse result;
        try
        {
            result = await new VerifiedEmailChallengeClient(identity, selected).RedeemAsync(
                new VerifiedEmailCredential(email, challenge, code), cancellationToken);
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
        IdentityAssertionOptions selected = AssertionOptions(application);
        try
        {
            EmailChallengeResponse result = await new VerifiedEmailChallengeClient(identity, selected).BeginAsync(email, cancellationToken);
            return result.StatusCode == HttpStatusCode.Accepted && result.ChallengeId is Guid challenge && challenge != Guid.Empty
                ? new EmailRequest(result.StatusCode, challenge) : new EmailRequest(result.StatusCode);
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

    private Task<BillerAccount?> ResolveAsync(AccessTokenResponse result, Guid application, CancellationToken cancellationToken)
        => result.StatusCode == HttpStatusCode.OK && result.Token is { Length: > 0 } token
            ? resolver.AuthenticateAsync(token, application, cancellationToken) : Task.FromResult<BillerAccount?>(null);

    private IdentityAssertionOptions AssertionOptions(Guid application)
    {
        // Keep the existing host-validated, configured same-tier Identity origin.
        // Narrow per-request options are immutable; no access/resource-token settings
        // are needed to acquire a signed assertion for the selected application.
        Uri? origin = identity.BaseAddress;
        if (origin == null || origin.Scheme != Uri.UriSchemeHttps || origin.AbsolutePath != "/"
            || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("The same-environment HTTPS Identity origin must be configured for browser sign-in.");
        return new IdentityAssertionOptions(application, origin.GetLeftPart(UriPartial.Authority), "/auth");
    }
}
