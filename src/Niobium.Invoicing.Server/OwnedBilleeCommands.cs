using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Server;

/// <summary>Normal application-owned directory mutations. Reuses the same domain as reviewed MCP operations.</summary>
public sealed class OwnedBilleeCommands(BilleeDirectoryFlow billees, PrincipalParser parser,
    IOptions<InvoiceIdentityOptions> identity)
{
    [Function(nameof(CreateOwnedBillee))]
    public Task<IActionResult> CreateOwnedBillee(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "billees/create")] HttpRequest request,
        CancellationToken cancellationToken)
        => OwnedInvoicingHttp.ExecuteCommandAsync<BilleeCreateRequest, BilleeMutationReceipt>(request,
            parser, identity.Value,
            (owner, group, input) => billees.CreateAsync(owner, group, owner, input.BilleeId, input.Details, cancellationToken),
            cancellationToken);

    [Function(nameof(UpdateOwnedBillee))]
    public Task<IActionResult> UpdateOwnedBillee(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "billees/update")] HttpRequest request,
        CancellationToken cancellationToken)
        => OwnedInvoicingHttp.ExecuteCommandAsync<BilleeUpdateRequest, BilleeMutationReceipt>(request,
            parser, identity.Value,
            (owner, group, input) => billees.UpdateAsync(owner, group, owner, input.BilleeId, input.Version, input.Details, cancellationToken),
            cancellationToken);

    [Function(nameof(DisableOwnedBillee))]
    public Task<IActionResult> DisableOwnedBillee(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "billees/disable")] HttpRequest request,
        CancellationToken cancellationToken)
        => OwnedInvoicingHttp.ExecuteCommandAsync<BilleeDisableRequest, BilleeMutationReceipt>(request,
            parser, identity.Value,
            (owner, group, input) => billees.DisableAsync(owner, group, owner, input.BilleeId, input.Version, cancellationToken),
            cancellationToken);
}
