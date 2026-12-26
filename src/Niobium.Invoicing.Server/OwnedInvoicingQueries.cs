using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Options;
using Niobium.Platform.Identity;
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
public sealed class OwnedInvoicingQueries(BilleeDirectoryFlow billees, InvoiceBrowseFlow invoices,
    PrincipalParser parser, IOptions<InvoiceIdentityOptions> identity)
{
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

    private Task<IActionResult> ExecuteAsync<TQuery, TResult>(HttpRequest request,
        Func<Guid, Guid, TQuery, Task<TResult>> action, CancellationToken cancellationToken)
        where TQuery : class
        => OwnedInvoicingHttp.ExecuteAsync(request, parser, identity.Value, action, cancellationToken);
}
