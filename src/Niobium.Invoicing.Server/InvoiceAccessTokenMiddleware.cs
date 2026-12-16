using System.Net.Http.Headers;
using Niobium.Invoicing.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Niobium.Identity;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server;

/// <summary>
/// Owns Invoicing's application-token exchange, before the generic framework exchange.
/// MCP authorization codes and scoped grants use the separate OAuth token endpoint.
/// </summary>
public sealed class InvoiceAccessTokenMiddleware(
    IInvoiceApplicationRoles rolesReader,
    Lazy<IEnumerable<IEntitlementDescriptor>> descriptors,
    ITokenBuilder tokenBuilder,
    IBillerRegistration registration,
    InvoiceIdentityResolver identityResolver,
    IOptions<InvoiceIdentityOptions> applications,
    IOptions<IdentityServiceOptions> options) : IMiddleware
{
    private static readonly HashSet<string> OwnershipFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "biller", "billerId", "tenant", "tenantId", "managementGroup", "managementGroupId",
        "subject", "userId", "appId", "application", "applicationId",
    };

    private const string ExchangeResourceClaimName = "InvoicingExchangeResource";
    internal const string ExchangeResourceClaim = Niobium.Identity.Constants.ClaimKeyPrefix + ExchangeResourceClaimName;

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        HttpRequest request = context.Request;
        IdentityServiceOptions configured = options.Value;
        if (!request.Path.Equals(new PathString($"/{configured.AccessTokenEndpoint.TrimStart('/')}"), StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        // A failed Invoicing exchange must never fall through to the generic exchange.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        if (!HttpMethods.IsPost(request.Method))
        {
            context.Response.Headers.Allow = HttpMethods.Post;
            await ErrorAsync(context, "invalid_request", StatusCodes.Status405MethodNotAllowed);
            return;
        }
        if (request.Query.Count != 0 || request.ContentLength is > 65536
            || !MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? contentType)
            || !String.Equals(contentType.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || (!String.IsNullOrEmpty(contentType.CharSet) && !String.Equals(contentType.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
        {
            await ErrorAsync(context, "invalid_request");
            return;
        }
        if (request.Headers.ContainsKey("Authorization"))
        {
            await ErrorAsync(context, "invalid_client");
            return;
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(new FormOptions
            {
                BufferBody = true, BufferBodyLengthLimit = 65536,
                ValueCountLimit = 16, KeyLengthLimit = 128, ValueLengthLimit = 65536,
            }, context.RequestAborted);
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            await ErrorAsync(context, "invalid_request");
            return;
        }
        // The registered application is selected by the header. Ownership comes from the signed assertion.
        if (form.Keys.Any(OwnershipFields.Contains))
        {
            await ErrorAsync(context, "invalid_request");
            return;
        }
        if (!TokenExchangeRequest.TryParse(form, out TokenExchangeRequest? exchange, out string error))
        {
            await ErrorAsync(context, error);
            return;
        }
        if (configured.TokenExchangeClientIds == null || !configured.TokenExchangeClientIds.Contains(exchange.ClientId, StringComparer.Ordinal))
        {
            await ErrorAsync(context, "invalid_client");
            return;
        }
        // The registered external resource identifies this API; its existing bearer validator
        // requires the internal audience for this deployment. Never use a caller-supplied audience.
        string? resource = applications.Value.ExchangeResource;
        if (resource == null || !TokenExchangeProtocol.IsResourceIdentifier(resource) || String.IsNullOrWhiteSpace(configured.AccessTokenAudience)
            || !String.Equals(exchange.Resource, resource, StringComparison.Ordinal))
        {
            await ErrorAsync(context, "invalid_target");
            return;
        }
        // Never turn a requested MCP scope into an unrestricted application grant.
        if (exchange.Scope != null)
        {
            await ErrorAsync(context, "invalid_scope");
            return;
        }

        Guid? selected = identityResolver.Select(request);
        BillerAccount? account = await identityResolver.AuthenticateAsync(exchange.SubjectToken, selected, context.RequestAborted);
        if (account == null)
        {
            await ErrorAsync(context, "invalid_grant");
            return;
        }
        RegistrationStatus status = await registration.CheckAsync(account, context.RequestAborted);
        if (status != RegistrationStatus.Active)
        {
            if (status == RegistrationStatus.Unavailable)
                await ErrorAsync(context, "temporarily_unavailable", StatusCodes.Status503ServiceUnavailable);
            else
                await ErrorAsync(context, status == RegistrationStatus.Missing ? "registration_required" : "invalid_grant");
            return;
        }

        // Roles and entitlements use only the verified app and the registered user's own biller.
        List<string> roles = [configured.DefaultRole];
        roles.AddRange(await rolesReader.ForBillerAsync(account.ApplicationId, account.UserId, context.RequestAborted));
        List<EntitlementDescription> entitlements = [];
        foreach (IEntitlementDescriptor descriptor in descriptors.Value.OrderBy(d => d.IsHighOverhead))
        {
            foreach (string role in roles)
            {
                if (descriptor.CanDescribe(account.ApplicationId, account.UserId, role))
                {
                    IEnumerable<EntitlementDescription> grants = await descriptor.DescribeAsync(account.ApplicationId, account.UserId, role);
                    entitlements.AddRange(grants);
                }
            }
        }
        List<KeyValuePair<string, string>> claims = [.. entitlements
            .GroupBy(e => $"{Niobium.Platform.Identity.Constants.CustomClaimPrefix}{(int)e.Type}://{e.Resource}")
            .Select(g => new KeyValuePair<string, string>(g.Key, String.Join(Entitlements.ValueSplitor[0], g.Select(e => e.Permission))))];
        claims.Add(new("IdentitySubject", account.UserId.ToString("D")));
        claims.Add(new("IdentityApplication", account.ApplicationId.ToString("D")));
        claims.Add(new(ExchangeResourceClaimName, resource));
        string token = await tokenBuilder.BuildAsync(account.ApplicationId, account.UserId.ToKey(), claims,
            audience: configured.AccessTokenAudience, roles: roles);
        long expires = (long)Math.Floor((new JsonWebToken(token).ValidTo - DateTime.UtcNow).TotalSeconds);
        if (expires <= 0)
            throw new InvalidOperationException("The issued Invoicing token is already expired.");
        await context.Response.WriteAsJsonAsync(new TokenExchangeResponse
        {
            AccessToken = token, IssuedTokenType = TokenExchangeProtocol.AccessTokenType,
            TokenType = "Bearer", ExpiresIn = expires,
        }, context.RequestAborted);
    }

    private static Task ErrorAsync(HttpContext context, string error, int status = StatusCodes.Status400BadRequest)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new TokenExchangeError { Error = error }, context.RequestAborted);
    }
}
