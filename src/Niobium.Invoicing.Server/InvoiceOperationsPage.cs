using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Niobium.Channel.Identity;
using Niobium.Platform.Identity;
using Niobium.Invoicing.Operations;
using OpenTelemetry;
using ChannelOptions = Niobium.Channel.Identity.IdentityServiceOptions;
using PlatformOptions = Niobium.Platform.Identity.IdentityServiceOptions;

namespace Niobium.Invoicing.Server;

/// <summary>Only the registered public exchange client and the deployed same-tier origins.</summary>
internal sealed record OperationsLoginSettings(string Origin, string IdentityOrigin, string Resource, string ClientId,
    Guid[] Applications, bool IsTest)
{
    internal static OperationsLoginSettings? Read(IConfiguration configuration, InvoiceIdentityOptions apps, PlatformOptions shared)
    {
        string? tier = configuration["INVOICING_DEPLOYMENT_ENVIRONMENT"];
        (string origin, string identity) = tier switch
        {
            "test" => ("https://test.api.invoicing.niobium.co.nz", "https://test.api.identity.niobium.co.nz"),
            "prod" => ("https://api.invoicing.niobium.co.nz", "https://api.identity.niobium.co.nz"),
            _ => (String.Empty, String.Empty)
        };
        if (origin.Length == 0 || !apps.IsValid() || apps.Applications.Length == 0 ||
            !Uri.TryCreate(apps.ExchangeResource, UriKind.Absolute, out Uri? resource) ||
            resource.GetLeftPart(UriPartial.Authority) != origin || resource.UserInfo.Length != 0 ||
            resource.Query.Length != 0 || resource.Fragment.Length != 0 ||
            configuration["ProfileOptions:ProfileServiceHost"]?.TrimEnd('/') != identity ||
            shared.AccessTokenEndpoint is not ("token" or "/token") ||
            shared.IDTokenEndpoint is not ("auth" or "/auth"))
            return null;

        // Use a single existing public exchange client by default. If multiple
        // clients are registered, explicitly identify the operations client.
        string[] clients = shared.TokenExchangeClientIds ?? [];
        string? selected = configuration["InvoiceOperations:PublicClientId"] ?? (clients.Length == 1 ? clients[0] : null);
        if (String.IsNullOrWhiteSpace(selected) || !clients.Contains(selected, StringComparer.Ordinal))
            return null;
        return new(origin, identity, apps.ExchangeResource!, selected, apps.Applications, tier == "test");
    }

    internal ChannelOptions Channel(Guid application, PlatformOptions shared)
    {
        ChannelOptions result = new()
        {
            App = application,
            IDTokenHost = IdentityOrigin,
            IDTokenEndpoint = shared.IDTokenEndpoint,
            IDTokenAudience = application.ToString("D"),
            IDTokenIssuer = shared.IDTokenIssuer,
            AccessTokenHost = Origin,
            AccessTokenEndpoint = shared.AccessTokenEndpoint,
            AccessTokenAudience = shared.AccessTokenAudience,
            AccessTokenIssuer = shared.AccessTokenIssuer,
            ResourceTokenHost = Origin,
            ResourceTokenEndpoint = shared.ResourceTokenEndpoint,
            TokenExchangeClientId = ClientId,
            TokenExchangeResource = Resource,
            TokenExchangeApplicationHeader = InvoiceIdentityResolver.ApplicationHeader
        };
        result.Validate();
        return result;
    }
}

internal sealed record OperationsChallenge(Guid Application, string Email);
internal sealed record OperationsVerification(Guid Application, string Email, Guid Challenge, string Code);
internal sealed record OperationsSessionReceipt([property: JsonPropertyName("accessToken")] string AccessToken);

/// <summary>Stateless usage of the published shared native email and RFC 8693 client.</summary>
public sealed class InvoiceOperationsPage(
    IConfiguration configuration,
    IOptions<InvoiceIdentityOptions> invoiceIdentity,
    IOptions<PlatformOptions> sharedIdentity,
    IHttpClientFactory clients,
    PrincipalParser parser,
    InvoiceOperatorAdministrationMode? administration = null)
{
    internal const string HttpClientName = "invoice-operations-identity";
    private static readonly JsonSerializerOptions InputJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    [Function(nameof(InvoiceOperationsPageHtml))]
    public IActionResult InvoiceOperationsPageHtml([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "operations")] HttpRequest request)
        => Asset(request, "OperationsPage", "html", "text/html; charset=utf-8");

    [Function(nameof(InvoiceOperationsPageScript))]
    public IActionResult InvoiceOperationsPageScript([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "operations/page.js")] HttpRequest request)
        => Asset(request, "OperationsPage", "js", "text/javascript; charset=utf-8");

    [Function(nameof(InvoiceOperationsPageStyle))]
    public IActionResult InvoiceOperationsPageStyle([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "operations/page.css")] HttpRequest request)
        => Asset(request, "OperationsPage", "css", "text/css; charset=utf-8");

    [Function(nameof(InvoiceEntitlementsPageHtml))]
    public IActionResult InvoiceEntitlementsPageHtml([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "operations/entitlements")] HttpRequest request)
    {
        if (administration?.Enabled != true)
        {
            Protect(request.HttpContext.Response);
            return new NotFoundResult();
        }
        return Asset(request, "EntitlementsPage", "html", "text/html; charset=utf-8");
    }

    private static IActionResult Asset(HttpRequest request, string page, string suffix, string contentType)
    {
        Protect(request.HttpContext.Response);
        using Stream asset = typeof(InvoiceOperationsPage).Assembly.GetManifestResourceStream($"Niobium.Invoicing.{page}.{suffix}")
            ?? throw new InvalidOperationException("Missing packaged operations page.");
        using StreamReader reader = new(asset);
        return new ContentResult { Content = reader.ReadToEnd(), ContentType = contentType };
    }

    [Function(nameof(InvoiceOperationsPageConfiguration))]
    public IActionResult InvoiceOperationsPageConfiguration([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "operations/config")] HttpRequest request)
    {
        Protect(request.HttpContext.Response);
        OperationsLoginSettings? settings = Settings();
        return settings == null
            ? new StatusCodeResult(StatusCodes.Status503ServiceUnavailable)
            : new JsonResult(new
            {
                application = settings.Applications.Length == 1 ? (Guid?)settings.Applications[0] : null,
                isTest = settings.IsTest
            });
    }

    [Function(nameof(InvoiceOperationsPageChallenge))]
    public async Task<IActionResult> InvoiceOperationsPageChallenge(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/challenge")] HttpRequest request, CancellationToken cancellationToken)
    {
        Protect(request.HttpContext.Response);
        OperationsLoginSettings? settings = Settings();
        if (settings == null)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        if (!SameOrigin(request, settings.Origin))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        OperationsChallenge? input = await ReadInput<OperationsChallenge>(request, cancellationToken);
        if (input == null || !settings.Applications.Contains(input.Application) || !ValidEmail(input.Email))
            return new BadRequestResult();
        try
        {
            using IDisposable suppress = SuppressInstrumentationScope.Begin();
            using HttpClient client = clients.CreateClient(HttpClientName);
            var challenges = EmailClient(client, settings, input.Application);
            EmailChallengeResponse result = await challenges.BeginAsync(input.Email, cancellationToken);
            if (result.StatusCode == HttpStatusCode.Accepted && result.ChallengeId is Guid challenge && challenge != Guid.Empty)
                return new JsonResult(new { challengeId = challenge }) { StatusCode = 202 };
            return new StatusCodeResult(result.StatusCode == HttpStatusCode.TooManyRequests ? 429 : 503);
        }
        catch (Exception error) when (TransportFailure(error, cancellationToken))
        {
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }
    }

    [Function(nameof(InvoiceOperationsPageSession))]
    public Task<IActionResult> InvoiceOperationsPageSession(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/session")] HttpRequest request, CancellationToken cancellationToken)
        => SessionAsync(request, administerEntitlements: false, cancellationToken);

    [Function(nameof(InvoiceEntitlementsPageSession))]
    public Task<IActionResult> InvoiceEntitlementsPageSession(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/entitlements/session")] HttpRequest request, CancellationToken cancellationToken)
        => SessionAsync(request, administerEntitlements: true, cancellationToken);

    private async Task<IActionResult> SessionAsync(HttpRequest request, bool administerEntitlements,
        CancellationToken cancellationToken)
    {
        Protect(request.HttpContext.Response);
        if (administerEntitlements && administration?.Enabled != true)
            return new NotFoundResult();
        OperationsLoginSettings? settings = Settings();
        if (settings == null)
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        if (!SameOrigin(request, settings.Origin))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        OperationsVerification? input = await ReadInput<OperationsVerification>(request, cancellationToken);
        if (input == null || !settings.Applications.Contains(input.Application) || !ValidEmail(input.Email) ||
            input.Challenge == Guid.Empty || input.Code is not { Length: 8 } || !input.Code.All(Char.IsAsciiDigit))
            return new BadRequestResult();
        try
        {
            using IDisposable suppress = SuppressInstrumentationScope.Begin();
            using HttpClient client = clients.CreateClient(HttpClientName);
            var challenges = EmailClient(client, settings, input.Application);
            AccessTokenResponse assertion = await challenges.RedeemAsync(new VerifiedEmailCredential(input.Email, input.Challenge, input.Code), cancellationToken);
            if (assertion.Token is not { Length: > 0 and <= 8192 } subject)
                return new StatusCodeResult(assertion.StatusCode == HttpStatusCode.TooManyRequests ? 429 :
                    assertion.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest ? 401 : 503);
            IdentityService identity = Client(client, settings, input.Application);
            AccessTokenResponse exchange = await identity.RefreshAccessTokenAsync(subject, cancellationToken);
            if (exchange.Token is not { Length: > 0 and <= 32768 } bearer)
                return new StatusCodeResult(exchange.Error == Niobium.Identity.TokenExchangeErrorCodes.RegistrationRequired ? 403 :
                    exchange.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest ? 403 : 503);
            // The same shared parser/middleware validates this bearer again on
            // each subsequent operation. Do not return a token to an ordinary
            // biller or a different management group even when exchange succeeds.
            ClaimsPrincipal principal = await parser.ParseAsync(bearer, cancellationToken);
            if (administerEntitlements)
            {
                // This is the same shared token exchange. The issued admin
                // role only permits returning a session; every administration
                // request subsequently verifies current stored authority.
                if (InvoiceOperationsAuthorization.IdentifyApplicationActor(principal, invoiceIdentity.Value, out var actor) != 200
                    || actor?.Application != input.Application || !principal.IsInRole(InvoiceOperationsRoles.Admin))
                    return new StatusCodeResult(StatusCodes.Status403Forbidden);
            }
            else if (InvoiceOperationsAuthorization.Authorize(principal, invoiceIdentity.Value, out Guid group) != 200 || group != input.Application)
                return new StatusCodeResult(StatusCodes.Status403Forbidden);
            return new JsonResult(new OperationsSessionReceipt(bearer));
        }
        catch (Niobium.ApplicationException)
        {
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
        catch (Exception error) when (TransportFailure(error, cancellationToken))
        {
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private OperationsLoginSettings? Settings() => OperationsLoginSettings.Read(configuration, invoiceIdentity.Value, sharedIdentity.Value);
    private static VerifiedEmailChallengeClient EmailClient(HttpClient client, OperationsLoginSettings settings, Guid application)
        => new(client, new IdentityAssertionOptions(application, settings.IdentityOrigin, "/auth"));

    private IdentityService Client(HttpClient client, OperationsLoginSettings settings, Guid application)
        => new(client, Microsoft.Extensions.Options.Options.Create(settings.Channel(application, sharedIdentity.Value)), NullLogger<IdentityService>.Instance);

    internal static bool SameOrigin(HttpRequest request, string origin)
        => request.Headers.Origin.Count == 1 && request.Headers.Origin[0] == origin &&
            request.Headers["Sec-Fetch-Site"].Count <= 1 &&
            (!request.Headers.ContainsKey("Sec-Fetch-Site") || request.Headers["Sec-Fetch-Site"][0] == "same-origin");

    private static bool ValidEmail(string? email) => email is { Length: > 2 and <= 50 } && email.Contains('@') &&
        email.All(c => Char.IsAscii(c) && !Char.IsWhiteSpace(c) && !Char.IsControl(c) && c is not ('|' or ':'));

    private static bool TransportFailure(Exception error, CancellationToken cancellationToken) =>
        error is HttpRequestException or IOException or JsonException or InvalidOperationException or TimeoutException ||
        error is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    internal static async Task<T?> ReadInput<T>(HttpRequest request, CancellationToken cancellationToken) where T : class
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType() || request.ContentLength is > 1024)
            return null;
        try
        {
            using MemoryStream body = new();
            byte[] buffer = new byte[1024];
            while (true)
            {
                int count = await request.Body.ReadAsync(buffer, cancellationToken);
                if (count == 0)
                    break;
                if (body.Length + count > 1024)
                    return null;
                body.Write(buffer, 0, count);
            }
            return JsonSerializer.Deserialize<T>(body.ToArray(), InputJson);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return null;
        }
    }

    internal static void Protect(HttpResponse response)
    {
        InvoiceOperationsApi.NoStore(response);
        response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        response.Headers["X-Frame-Options"] = "DENY";
    }
}
