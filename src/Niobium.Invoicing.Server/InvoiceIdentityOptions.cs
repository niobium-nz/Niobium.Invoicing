using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server;

public sealed class InvoiceIdentityOptions
{
    public string? ExchangeResource { get; set; }
    public Guid[] Applications { get; set; } = [];

    public bool IsValid() => Applications != null && Applications.All(id => id != Guid.Empty)
        && Applications.Distinct().Count() == Applications.Length
        && (String.IsNullOrEmpty(ExchangeResource) || Applications.Length > 0);
}

/// <summary>Each registered application is one management group. Caller input selects only from this registry.</summary>
public sealed class InvoiceIdentityResolver(IOptions<InvoiceIdentityOptions> options, PrincipalParser parser)
{
    public const string ApplicationHeader = "X-Invoicing-Application";
    public IReadOnlyList<Guid> Applications => options.Value.Applications;

    public Guid? Select(string? selected)
    {
        if (!options.Value.IsValid())
            return null;
        if (selected == null)
            return Applications.Count == 1 ? Applications[0] : null;
        return Guid.TryParseExact(selected, "D", out Guid app) && Applications.Contains(app) ? app : null;
    }

    public Guid? Select(HttpRequest request)
        => request.Headers.TryGetValue(ApplicationHeader, out var selected) ? Select(selected.ToString()) : Select((string?)null);

    public async Task<BillerAccount?> AuthenticateAsync(string assertion, Guid? application, CancellationToken cancellationToken)
    {
        if (application is not Guid expected || !options.Value.IsValid() || !Applications.Contains(expected)
            || String.IsNullOrWhiteSpace(assertion) || assertion.Length > 8192)
            return null;
        try
        {
            ClaimsPrincipal principal = await parser.ParseIdentityAssertionAsync(assertion, expected.ToString("D"), cancellationToken);
            Claim[] subjects = principal.FindAll(ClaimTypes.Sid).Take(2).ToArray();
            Claim[] apps = principal.FindAll(ClaimTypes.GroupSid).Take(2).ToArray();
            if (principal.Identity?.IsAuthenticated != true || subjects.Length != 1 || apps.Length != 1
                || !Guid.TryParse(subjects[0].Value, out Guid user) || user == Guid.Empty
                || !Guid.TryParse(apps[0].Value, out Guid app) || app != expected)
                return null;
            return new BillerAccount(app, user);
        }
        catch (Niobium.ApplicationException)
        {
            return null;
        }
    }
}
