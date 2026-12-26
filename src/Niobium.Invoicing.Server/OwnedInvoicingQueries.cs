using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Server;

/// <summary>
/// Normal application bearer queries. No storage coordinates, redirected access,
/// caller-selected owner or raw repository entities are returned. POST keeps
/// filter values and opaque continuation tokens out of URLs.
/// </summary>
public sealed class OwnedInvoicingQueries(BilleeDirectoryFlow billees, InvoiceBrowseFlow invoices)
{
    private const int MaximumBodyBytes = 4096;
    private static readonly JsonSerializerOptions QueryJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3,
    };
    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Function(nameof(QueryOwnedBillees))]
    public Task<IActionResult> QueryOwnedBillees(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "billees/query")] HttpRequest request,
        CancellationToken cancellationToken)
        => ExecuteAsync<BilleeDirectoryQuery, BilleeApplicationPage>(request,
            (owner, group, query) => billees.ListApplicationAsync(owner, group, query.Limit, query.Cursor,
                query.Name, query.IncludeDisabled, cancellationToken), cancellationToken);

    [Function(nameof(LookupOwnedBillee))]
    public Task<IActionResult> LookupOwnedBillee(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "billees/get")] HttpRequest request,
        CancellationToken cancellationToken)
        => ExecuteAsync<BilleeLookupQuery, BilleeRecord>(request,
            (owner, group, query) => billees.GetAsync(owner, group, query.BilleeId, cancellationToken),
            cancellationToken);

    [Function(nameof(QueryOwnedInvoices))]
    public Task<IActionResult> QueryOwnedInvoices(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "invoices/query")] HttpRequest request,
        CancellationToken cancellationToken)
        => ExecuteAsync<InvoiceDirectoryQuery, InvoiceApplicationPage>(request,
            (owner, group, query) => invoices.ListApplicationAsync(owner, group, query.BilleeId, query.PageSize,
                query.Continuation, cancellationToken), cancellationToken);

    [Function(nameof(LookupOwnedInvoice))]
    public Task<IActionResult> LookupOwnedInvoice(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "invoices/get")] HttpRequest request,
        CancellationToken cancellationToken)
        => ExecuteAsync<InvoiceLookupQuery, InvoiceApplicationDetails>(request,
            (owner, group, query) => invoices.GetApplicationAsync(owner, group, query.InvoiceId, cancellationToken),
            cancellationToken);

    private static async Task<IActionResult> ExecuteAsync<TQuery, TResult>(HttpRequest request,
        Func<Guid, Guid, TQuery, Task<TResult>> action, CancellationToken cancellationToken)
        where TQuery : class
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        // Application middleware is responsible for authenticating the signed
        // token. MCP-only permissions never authorize a different channel.
        ClaimsPrincipal principal = request.HttpContext.User;
        ClaimsIdentity[] authenticated = principal.Identities.Where(identity => identity.IsAuthenticated).Take(2).ToArray();
        if (authenticated.Length != 1
            || String.Equals(authenticated[0].AuthenticationType,
                InvoiceMcpOAuthTokenService.AuthenticationScheme, StringComparison.Ordinal)
            || !ReadSingleGuid(authenticated[0], ClaimTypes.Sid, out Guid biller)
            || !ReadSingleGuid(authenticated[0], ClaimTypes.GroupSid, out Guid tenant))
            return new UnauthorizedResult();

        TQuery? query = await ReadQueryAsync<TQuery>(request, cancellationToken);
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

    private static bool ReadSingleGuid(ClaimsIdentity identity, string claimType, out Guid value)
    {
        Claim[] claims = identity.FindAll(claimType).Take(2).ToArray();
        value = Guid.Empty;
        return claims.Length == 1 && Guid.TryParse(claims[0].Value, out value) && value != Guid.Empty;
    }

    private static async Task<TQuery?> ReadQueryAsync<TQuery>(HttpRequest request, CancellationToken cancellationToken)
        where TQuery : class
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType() || request.ContentLength is > MaximumBodyBytes)
            return null;
        byte[] buffer = new byte[MaximumBodyBytes + 1];
        int used = 0;
        try
        {
            while (used < buffer.Length)
            {
                int count = await request.Body.ReadAsync(buffer.AsMemory(used), cancellationToken);
                if (count == 0)
                    return JsonSerializer.Deserialize<TQuery>(buffer.AsSpan(0, used), QueryJson);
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
