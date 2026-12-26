using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Options;
using Niobium.Identity;
using Niobium.Invoicing.Operations;
using OpenTelemetry;

namespace Niobium.Invoicing.Server;

/// <summary>
/// Distinct administration surface. The incident diagnosis remains read-only.
/// The shared provisioning service independently authenticates the existing
/// application bearer and invokes the owning fresh stored-authority policy.
/// </summary>
public sealed class InvoiceOperationsEntitlementApi(IOptions<InvoiceIdentityOptions> identity,
    InvoiceOperatorAdministrationMode mode, IEntitlementProvisioningService? service = null)
{
    private sealed record Lookup(Guid Subject);
    private sealed record Mutation(Guid Subject, Guid OperationId, string Action, string? ExpectedVersion);
    private sealed record Reconciliation(Guid Subject, Guid OperationId);

    [Function(nameof(ReadInvoiceOperatorEntitlement))]
    public async Task<IActionResult> ReadInvoiceOperatorEntitlement(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/entitlements/read")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        int authorization = Authorize(request, out EntitlementProvisioningActor? actor);
        if (authorization != 200 || actor == null) return new StatusCodeResult(authorization);
        Lookup? input = await InvoiceOperationsPage.ReadInput<Lookup>(request, cancellationToken);
        if (input == null || !TryTarget(actor, input.Subject, out var target)) return new BadRequestResult();
        return await InvokeAsync(() => service!.ReadAsync(target!, cancellationToken), cancellationToken);
    }

    [Function(nameof(ChangeInvoiceOperatorEntitlement))]
    public async Task<IActionResult> ChangeInvoiceOperatorEntitlement(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/entitlements/change")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        int authorization = Authorize(request, out EntitlementProvisioningActor? actor);
        if (authorization != 200 || actor == null) return new StatusCodeResult(authorization);
        Mutation? input = await InvoiceOperationsPage.ReadInput<Mutation>(request, cancellationToken);
        if (input == null || !TryTarget(actor, input.Subject, out var target) || input.OperationId == Guid.Empty
            || input.Action is not ("grant" or "revoke") || input.ExpectedVersion is { Length: > 256 })
            return new BadRequestResult();
        EntitlementProvisioningAction action = input.Action == "grant"
            ? EntitlementProvisioningAction.Grant : EntitlementProvisioningAction.Revoke;
        return await InvokeAsync(() => service!.ApplyAsync(new(input.OperationId, target!, action, input.ExpectedVersion),
            cancellationToken), cancellationToken, input.OperationId);
    }

    [Function(nameof(ReconcileInvoiceOperatorEntitlement))]
    public async Task<IActionResult> ReconcileInvoiceOperatorEntitlement(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "operations/entitlements/reconcile")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        int authorization = Authorize(request, out EntitlementProvisioningActor? actor);
        if (authorization != 200 || actor == null) return new StatusCodeResult(authorization);
        Reconciliation? input = await InvoiceOperationsPage.ReadInput<Reconciliation>(request, cancellationToken);
        if (input == null || !TryTarget(actor, input.Subject, out var target) || input.OperationId == Guid.Empty)
            return new BadRequestResult();
        // The shared service can only repair the existing exact receipt. It
        // cannot invoke the membership mutator through this entry point.
        return await InvokeAsync(() => service!.ReconcileAsync(target!, input.OperationId, cancellationToken),
            cancellationToken, input.OperationId);
    }

    private int Authorize(HttpRequest request, out EntitlementProvisioningActor? actor)
    {
        InvoiceOperationsApi.NoStore(request.HttpContext.Response);
        actor = null;
        if (!mode.Enabled)
            return StatusCodes.Status404NotFound;
        int status = InvoiceOperationsAuthorization.IdentifyApplicationActor(
            request.HttpContext.User, identity.Value, out actor);
        if (status != 200) return status;
        if (actor == null || !request.HttpContext.User.IsInRole(InvoiceOperationsRoles.Admin)
            || !Uri.TryCreate(identity.Value.ExchangeResource, UriKind.Absolute, out Uri? resource)
            || !InvoiceOperationsPage.SameOrigin(request, resource.GetLeftPart(UriPartial.Authority)))
            return StatusCodes.Status403Forbidden;
        // The role claim is only a cheap channel admission check. It is not
        // the authority for grant, revoke, read, or reconcile.
        return service == null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK;
    }

    private static bool TryTarget(EntitlementProvisioningActor actor, Guid subject, out EntitlementProvisioningTarget? target)
    {
        target = subject == Guid.Empty || subject == actor.Subject
            ? null : new(actor.Application, subject, InvoiceOperationsRoles.Read);
        return target != null;
    }

    private static async Task<IActionResult> InvokeAsync(Func<Task<EntitlementProvisioningResult>> operation,
        CancellationToken cancellationToken, Guid? operationId = null)
    {
        // No raw subject, Role-row version, request body, credential or
        // cross-group identifiers are published in public logs/telemetry.
        EntitlementProvisioningResult result;
        try
        {
            using IDisposable suppress = SuppressInstrumentationScope.Begin();
            result = await operation();
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Lost response cannot be interpreted as no mutation. Preserve the
            // exact caller's operation ID for read-only reconciliation.
            result = operationId.HasValue
                ? new(EntitlementProvisioningOutcome.Uncertain, operationId)
                : new(EntitlementProvisioningOutcome.Unavailable);
        }
        int status = result.Outcome switch
        {
            EntitlementProvisioningOutcome.Read or EntitlementProvisioningOutcome.Applied
                or EntitlementProvisioningOutcome.AlreadyInState => 200,
            EntitlementProvisioningOutcome.Denied => 403,
            EntitlementProvisioningOutcome.Conflict => 409,
            _ => 503
        };
        return new JsonResult(new InvoiceOperatorEntitlementReceipt(result.Outcome.ToString(),
            result.OperationId, result.Assigned, result.Version)) { StatusCode = status };
    }
}

internal sealed record InvoiceOperatorEntitlementReceipt(
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("operationId")] Guid? OperationId,
    [property: JsonPropertyName("assigned")] bool? Assigned,
    [property: JsonPropertyName("version")] string? Version);
