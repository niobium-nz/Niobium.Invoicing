using Microsoft.Extensions.Configuration;
using System.Text.Json;

namespace Niobium.Invoicing.Server;

/// <summary>Checks the Profile destination before starting an Invoicing Functions worker.</summary>
public static class IdentityProfileEnvironment
{
    private const string SitePrefix = "niobiuminvoicing-func-";
    private static readonly IReadOnlyDictionary<string, string> Origins = LoadOrigins();

    /// <summary>Reject a missing or mismatched cloud destination. Local mocks need no configuration.</summary>
    public static void Validate(IConfiguration configuration)
    {
        string? marker = configuration["INVOICING_DEPLOYMENT_ENVIRONMENT"];
        string? site = configuration["WEBSITE_SITE_NAME"];
        string? host = configuration["ProfileOptions:ProfileServiceHost"];
        string? endpoint = configuration["ProfileOptions:ProfileServiceEndpoint"];
        string? advertised = configuration["WEBSITE_HOSTNAME"];
        // Core Tools can advertise localhost:port; only accept loopback here when no deployment/site stamp exists.
        bool localAlias = Uri.TryCreate("http://" + advertised, UriKind.Absolute, out Uri? localAuthority)
            && localAuthority.IsLoopback && localAuthority.UserInfo.Length == 0 && localAuthority.AbsolutePath == "/"
            && localAuthority.Query.Length == 0 && localAuthority.Fragment.Length == 0;
        bool azure = marker is not null || site is not null || configuration["WEBSITE_INSTANCE_ID"] is not null
            || (advertised is not null && !localAlias);
        if (!azure)
        {
            if (host is null) return; // Dependency-injected mocks and tooling need no live Profile service.
            if (!Uri.TryCreate(host, UriKind.Absolute, out Uri? local) || !local.IsLoopback
                || (local.Scheme != Uri.UriSchemeHttp && local.Scheme != Uri.UriSchemeHttps)
                || local.AbsolutePath != "/" || local.UserInfo.Length != 0 || local.Query.Length != 0 || local.Fragment.Length != 0)
                throw new InvalidOperationException("Local Profile must be a loopback origin or an injected mock.");
        }
        else
        {
            string? siteEnvironment = site?.StartsWith(SitePrefix, StringComparison.OrdinalIgnoreCase) == true
                ? site[SitePrefix.Length..].ToLowerInvariant() : null;
            if (site is not null && siteEnvironment is null
                || marker is not null && siteEnvironment is not null && marker != siteEnvironment
                || (marker ?? siteEnvironment) is not string environment || !Origins.TryGetValue(environment, out string? expected)
                || (host != expected && host != expected + "/"))
                throw new InvalidOperationException("An approved same-environment Identity Profile origin is required.");
        }
        if (endpoint is not null && endpoint is not ("profile" or "/profile"))
            throw new InvalidOperationException("The Identity Profile endpoint must be the relative profile route.");
    }

    private static IReadOnlyDictionary<string, string> LoadOrigins()
    {
        using Stream input = typeof(IdentityProfileEnvironment).Assembly.GetManifestResourceStream("Niobium.Invoicing.ProfileEnvironments")
            ?? throw new InvalidOperationException("Missing Identity Profile environment policy.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(input)
            ?? throw new InvalidOperationException("Empty Identity Profile environment policy.");
    }
}
