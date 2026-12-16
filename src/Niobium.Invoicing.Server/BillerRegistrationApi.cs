using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>Enroll with the original app-bound Identity assertion before obtaining any Invoicing token.</summary>
public sealed class BillerRegistrationApi(InvoiceIdentityResolver identity, IBillerRegistration registration)
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, MaxDepth = 3,
    };

    [Function(nameof(RegisterBiller))]
    public async Task<IActionResult> RegisterBiller(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "biller/registration")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (identity.Applications.Count == 0)
            return new NotFoundResult();
        if (request.Headers.Authorization.Count != 1
            || !AuthenticationHeaderValue.TryParse(request.Headers.Authorization[0], out var header)
            || !String.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || String.IsNullOrWhiteSpace(header.Parameter))
            return new UnauthorizedResult();
        BillerAccount? account = await identity.AuthenticateAsync(header.Parameter, identity.Select(request), cancellationToken);
        if (account == null)
            return new UnauthorizedResult();
        if (request.QueryString.HasValue || !request.HasJsonContentType() || request.ContentLength is > 16384)
            return new BadRequestResult();
        BillerRegistration? details;
        try
        {
            using MemoryStream body = new();
            byte[] buffer = new byte[4096];
            while (true)
            {
                int count = await request.Body.ReadAsync(buffer, cancellationToken);
                if (count == 0)
                    break;
                if (body.Length + count > 16384)
                    return new BadRequestResult();
                body.Write(buffer, 0, count);
            }
            details = JsonSerializer.Deserialize<BillerRegistration>(body.ToArray(), RequestJson);
        }
        catch (JsonException)
        {
            return new BadRequestResult();
        }
        if (details == null)
            return new BadRequestResult();
        Dictionary<string, string> errors = details.Validate();
        if (errors.Count != 0)
            return new BadRequestObjectResult(errors);
        RegistrationStatus result = await registration.RegisterAsync(account, details, cancellationToken);
        return result switch
        {
            RegistrationStatus.Created => new StatusCodeResult(StatusCodes.Status201Created),
            RegistrationStatus.Active => new OkResult(),
            RegistrationStatus.Conflict => new ConflictResult(),
            RegistrationStatus.Invalid => new BadRequestResult(),
            _ => new StatusCodeResult(StatusCodes.Status503ServiceUnavailable),
        };
    }
}
