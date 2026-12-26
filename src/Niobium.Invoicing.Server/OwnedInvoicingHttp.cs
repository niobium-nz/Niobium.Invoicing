using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Niobium.Platform.Identity;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Server;

/// <summary>One normal application bearer and bounded body boundary for owned queries and commands.</summary>
internal static class OwnedInvoicingHttp
{
    private const int MaximumBodyBytes = 4096;
    private static readonly JsonSerializerOptions QueryJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3,
    };
    // Complete Billee details are a nested typed object. Keep query depth
    // unchanged and bind a separate bounded command serializer to the descriptor.
    private static readonly JsonSerializerOptions CommandJson = new(QueryJson) { MaxDepth = 8 };
    private const int MaximumCommandBodyBytes = 8192;
    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static Task<IActionResult> ExecuteAsync<TQuery, TResult>(HttpRequest request,
        PrincipalParser parser, InvoiceIdentityOptions identity,
        Func<Guid, Guid, TQuery, Task<TResult>> action, CancellationToken cancellationToken)
        where TQuery : class
        => ExecuteCoreAsync(request, parser, identity, action, cancellationToken, QueryJson, MaximumBodyBytes);

    internal static Task<IActionResult> ExecuteCommandAsync<TCommand, TResult>(HttpRequest request,
        PrincipalParser parser, InvoiceIdentityOptions identity,
        Func<Guid, Guid, TCommand, Task<TResult>> action, CancellationToken cancellationToken)
        where TCommand : class
        => ExecuteCoreAsync(request, parser, identity, action, cancellationToken, CommandJson, MaximumCommandBodyBytes);

    private static async Task<IActionResult> ExecuteCoreAsync<TQuery, TResult>(HttpRequest request,
        PrincipalParser parser, InvoiceIdentityOptions identity,
        Func<Guid, Guid, TQuery, Task<TResult>> action, CancellationToken cancellationToken,
        JsonSerializerOptions inputJson, int maximumBodyBytes)
        where TQuery : class
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        // Both normal application query and command routes require the actual shared verified bearer,
        // not a pre-existing host principal or an MCP grant. Reuse the shared
        // parser and the same registered application/resource boundary as the
        // normal exchange, without requiring an operator entitlement.
        ClaimsPrincipal? principal = await parser.TryParseAsync(request, cancellationToken);
        if (principal == null || principal.Identities.Count(value => value.IsAuthenticated) != 1
            || String.Equals(principal.Identity?.AuthenticationType,
                InvoiceMcpOAuthTokenService.AuthenticationScheme, StringComparison.Ordinal))
            return new UnauthorizedResult();

        int authorization = InvoiceApplicationAuthorization.Resolve(principal, identity, out Guid biller, out Guid tenant);
        if (authorization != StatusCodes.Status200OK)
            return new StatusCodeResult(authorization);

        TQuery? query = await ReadBodyAsync<TQuery>(request, inputJson, maximumBodyBytes, cancellationToken);
        if (query == null)
            return new BadRequestResult();
        try
        {
            return new JsonResult(await action(biller, tenant, query), ResponseJson);
        }
        catch (ApplicationException failure)
        {
            InvoiceApplicationOutcome outcome = InvoiceApplicationFailure.Classify(failure);
            if (InvoiceApplicationFailure.IsUnavailable(outcome))
                return new NotFoundResult();
            if (outcome == InvoiceApplicationOutcome.InvalidInput)
                return new BadRequestResult();
            if (InvoiceApplicationFailure.IsConflict(outcome) || outcome == InvoiceApplicationOutcome.StaleVersion)
                return new ConflictResult();
            if (outcome == InvoiceApplicationOutcome.DependencyUnavailable)
                return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            throw;
        }
    }

    private static async Task<TQuery?> ReadBodyAsync<TQuery>(HttpRequest request, JsonSerializerOptions inputJson, int maximumBodyBytes,
        CancellationToken cancellationToken)
        where TQuery : class
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType() || (request.ContentLength is long length && length > maximumBodyBytes))
            return null;
        byte[] buffer = new byte[maximumBodyBytes + 1];
        int used = 0;
        try
        {
            while (used < buffer.Length)
            {
                int count = await request.Body.ReadAsync(buffer.AsMemory(used), cancellationToken);
                if (count == 0)
                    return JsonSerializer.Deserialize<TQuery>(buffer.AsSpan(0, used), inputJson);
                used += count;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
