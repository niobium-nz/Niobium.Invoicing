using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Niobium.Identity;
using Niobium.Invoicing.Authentication;
using Niobium.Platform.Identity;
using Niobium.Invoicing.Operations;
using OpenTelemetry;

namespace Niobium.Invoicing.Server;

/// <summary>
/// Issued only by the existing shared Role/entitlement token exchange. The
/// role is application/group-scoped, never an Azure table SAS or MCP grant.
/// </summary>
public sealed class InvoiceOperationsEntitlementDescriptor : IEntitlementDescriptor
{
    public const string Role = InvoiceOperationsRoles.Read;
    internal const string Resource = "invoicing-operations";
    internal const string Permission = "READ";

    public bool IsHighOverhead => false;
    public bool CanDescribe(Guid tenant, Guid user, string role)
        => tenant != Guid.Empty && user != Guid.Empty && role == Role;
    public Task<IEnumerable<EntitlementDescription>> DescribeAsync(Guid tenant, Guid user, string role)
        => Task.FromResult<IEnumerable<EntitlementDescription>>(CanDescribe(tenant, user, role)
            ? [new() { Type = ResourceType.Custom, Resource = $"{Resource}/{tenant:D}", Permission = Permission }]
            : []);

    internal static string ClaimType(Guid group)
        => $"{Niobium.Constants.CustomClaimPrefix}{(int)ResourceType.Custom}://{Resource}/{group:D}";
}

/// <summary>Product-specific binding for principals already verified by the shared application bearer parser.</summary>
internal static class InvoiceApplicationAuthorization
{
    internal static int Resolve(ClaimsPrincipal? principal, InvoiceIdentityOptions configured, out Guid actor, out Guid group)
    {
        actor = group = Guid.Empty;
        if (principal?.Identity?.IsAuthenticated != true)
            return StatusCodes.Status401Unauthorized;
        Claim[] subjects = principal.FindAll(ClaimTypes.Sid).Take(2).ToArray();
        Claim[] groups = principal.FindAll(ClaimTypes.GroupSid).Take(2).ToArray();
        Claim[] resources = principal.FindAll(Niobium.Identity.Constants.ApplicationExchangeResourceClaim).Take(2).ToArray();
        if (subjects.Length != 1 || groups.Length != 1 || !Guid.TryParse(subjects[0].Value, out Guid subject) ||
            subject == Guid.Empty || !Guid.TryParse(groups[0].Value, out Guid tenant) || tenant == Guid.Empty ||
            resources.Length != 1 || String.IsNullOrWhiteSpace(configured.ExchangeResource) ||
            resources[0].Value != configured.ExchangeResource || !configured.IsValid() || !configured.Applications.Contains(tenant))
            return StatusCodes.Status403Forbidden;

        actor = subject;
        group = tenant;
        return StatusCodes.Status200OK;
    }
}

internal static class InvoiceOperationsAuthorization
{
    internal static int IdentifyApplicationActor(ClaimsPrincipal principal, InvoiceIdentityOptions configured, out EntitlementProvisioningActor? actor)
    {
        int status = InvoiceApplicationAuthorization.Resolve(principal, configured, out Guid subject, out Guid group);
        actor = status == StatusCodes.Status200OK ? new EntitlementProvisioningActor(group, subject) : null;
        return status;
    }

    internal static int Authorize(ClaimsPrincipal principal, InvoiceIdentityOptions configured, out Guid group)
    {
        group = Guid.Empty;
        int status = InvoiceApplicationAuthorization.Resolve(principal, configured, out _, out Guid tenant);
        if (status != StatusCodes.Status200OK)
            return status;

        Claim[] grants = principal.FindAll(InvoiceOperationsEntitlementDescriptor.ClaimType(tenant)).Take(2).ToArray();
        if (!principal.IsInRole(InvoiceOperationsEntitlementDescriptor.Role) || grants.Length != 1 ||
            !grants[0].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(
                InvoiceOperationsEntitlementDescriptor.Permission, StringComparer.Ordinal))
            return StatusCodes.Status403Forbidden;

        group = tenant;
        return StatusCodes.Status200OK;
    }
}

/// <summary>Immutable per-host optional operator administration; read-only operations are independent.</summary>
public sealed record InvoiceOperatorAdministrationMode(bool Enabled)
{
    public const string ConfigurationKey = "InvoiceOperations:OperatorAdministrationEnabled";

    internal static InvoiceOperatorAdministrationMode Read(IConfiguration? configuration)
    {
        string? raw = configuration?[ConfigurationKey];
        if (raw == null || String.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            return new(false);
        if (String.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
            return new(true);
        throw new InvalidOperationException("Invalid operator administration configuration.");
    }
}

public static class InvoiceOperationsComposition
{
    private sealed class OperationsRegistration
    {
    }

    public static IServiceCollection AddInvoiceOperations(this IServiceCollection services, IConfiguration? configuration = null)
    {
        InvoiceOperatorAdministrationMode mode = InvoiceOperatorAdministrationMode.Read(configuration);
        if (!services.TryBeginModuleRegistration<OperationsRegistration>())
        {
            var previous = services.SingleOrDefault(item => item.ServiceType == typeof(InvoiceOperatorAdministrationMode))?.ImplementationInstance;
            if (previous is not InvoiceOperatorAdministrationMode registered || registered != mode)
                throw new InvalidOperationException("Conflicting operator administration composition.");
            return services;
        }

        services.AddSingleton(mode);
        services.TryAddTransient<IInvoiceIncidentReader, InvoiceIncidentReader>();
        services.AddHttpClient(InvoiceOperationsPage.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 65536;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.TryAddEnumerable(ServiceDescriptor.Transient<IEntitlementDescriptor, InvoiceOperationsEntitlementDescriptor>());
        if (mode.Enabled)
        {
            services.AddTransient<IEntitlementProvisioningPolicy>(provider => new InvoiceOperationsRolePolicy(
                provider.GetRequiredService<ICurrentActorStoredRoleMembership>(), provider.GetRequiredService<IRepository<BillerHome>>(),
                provider.GetRequiredService<IBillingProfiles>(), provider.GetRequiredService<IOptions<InvoiceIdentityOptions>>().Value.Applications));
            services.AddEntitlementProvisioning([InvoiceOperationsRoles.Read], [InvoiceOperationsRoles.Admin]);
        }
        return services;
    }
}

/// <summary>
/// One same-group operational diagnosis through the existing application
/// access token. The body never supplies the trusted group or any write action.
/// </summary>
public sealed class InvoiceOperationsApi(IOptions<InvoiceIdentityOptions> identity, IInvoiceIncidentReader reader, ILogger<InvoiceOperationsApi>? audit = null)
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    [Function(nameof(InvoiceOperationsAccess))]
    public IActionResult InvoiceOperationsAccess(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "operations/access")] HttpRequest request)
    {
        NoStore(request.HttpContext.Response);
        int authorized = InvoiceOperationsAuthorization.Authorize(request.HttpContext.User, identity.Value, out _);
        return authorized == 200 ? new OkResult() : new StatusCodeResult(authorized);
    }

    [Function(nameof(InspectInvoiceIncident))]
    public async Task<IActionResult> InspectInvoiceIncident(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/incident")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        NoStore(request.HttpContext.Response);
        int authorized = InvoiceOperationsAuthorization.Authorize(request.HttpContext.User, identity.Value, out Guid group);
        if (authorized != 200)
        {
            audit?.LogInformation(new EventId(14001, "OperationsAccessDenied"), "Incident diagnostic access denied ({Status})", authorized);
            return new StatusCodeResult(authorized);
        }
        if (request.QueryString.HasValue || !request.HasJsonContentType() || request.ContentLength is > 1024)
            return new BadRequestResult();
        IncidentRequest? input;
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
                    return new BadRequestResult();
                body.Write(buffer, 0, count);
            }
            input = JsonSerializer.Deserialize<IncidentRequest>(body.ToArray(), RequestJson);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return new BadRequestResult();
        }
        if (!TryTarget(input?.Reference, group, out InvoiceIncidentTarget? target))
            return new BadRequestResult();

        try
        {
            // Do not export dependency spans carrying exact partition/row keys.
            // Underlying repository also uses the normal shared mapper with a
            // NullLogger and an immutable read-only partition guard.
            InvoiceIncidentReport report;
            using (SuppressInstrumentationScope.Begin())
                report = await reader.InspectAsync(target!, cancellationToken);
            AuditOutcome(request.HttpContext.User, group, report.Observation.ToString());
            // Enum strings are a deliberately finite sanitized response. There
            // are no invoice, contact, provider or storage values in this DTO.
            return new JsonResult(new
            {
                observation = report.Observation.ToString(),
                preparation = report.Preparation?.ToString(),
                operation = report.Operation.ToString(),
                lines = report.Lines.ToString(),
                delivery = report.Delivery.ToString(),
                nextAction = report.NextAction.ToString()
            });
        }
        catch (Exception error) when (error is RequestFailedException or HttpRequestException or IOException or TimeoutException or Niobium.ApplicationException)
        {
            // Installed Table error messages can embed row identifiers; never
            // let a diagnostic failure fall through to platform error logging.
            AuditOutcome(request.HttpContext.User, group, "Unavailable");
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private void AuditOutcome(ClaimsPrincipal principal, Guid group, string outcome)
    {
        // The actor and signed group are auditable in the private application logs
        // without sending raw identity or any selected incident reference into telemetry.
        Guid actor = Guid.Parse(principal.FindFirstValue(ClaimTypes.Sid)!);
        string actorContext = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"invoice-operations-audit-v1:{group:D}:{actor:D}")));
        audit?.LogInformation(new EventId(14002, "OperationsIncidentDiagnosis"),
            "Read-only incident diagnosis by operator context {OperatorContext}: {Outcome}", actorContext, outcome);
    }

    internal static bool TryTarget(string? reference, Guid group, out InvoiceIncidentTarget? target)
    {
        target = null;
        if (reference is not { Length: >= 38 and <= 80 } || group == Guid.Empty)
            return false;
        int split = reference.IndexOf('@');
        if (split <= 0 || !Guid.TryParseExact(reference.AsSpan(split + 1), "D", out Guid biller) || biller == Guid.Empty)
            return false;
        string left = reference[..split];
        if (long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out long invoice) &&
            invoice > 0 && invoice.ToString(CultureInfo.InvariantCulture) == left)
            target = new(biller, group, invoice, null);
        else if (Guid.TryParseExact(left, "D", out Guid operation) && operation != Guid.Empty)
            target = new(biller, group, null, operation);
        return target != null;
    }

    internal static void NoStore(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private sealed record IncidentRequest(string Reference);
}

