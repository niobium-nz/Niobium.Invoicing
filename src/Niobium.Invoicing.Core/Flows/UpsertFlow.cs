using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Items;
using Niobium.Profile;
using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Flows;

/// <summary>
/// Preserves invoice snapshots and coordinates conditional invoice/item preparation.
/// </summary>
/// <param name="invoiceRepo">Repository for invoice domains.</param>
/// <param name="itemRepo">Repository for replacing persisted invoice lines.</param>
/// <param name="billeeRepo">Repository for biller-scoped billee records.</param>
/// <param name="profileService">External biller profile service.</param>
/// <param name="disablements">Server-private billee disablement evidence.</param>
public class UpsertFlow(
    IDomainRepository<InvoiceDomain, Invoice> invoiceRepo,
    InvoiceItemStore itemRepo,
    IRepository<Billee> billeeRepo,
    IProfileService<Biller> profileService, BilleeDisablementStore disablements) : IFlow
{
    /// <summary>
    /// Loads the current invoice, recognizes replays, and prepares changed content before replacing items.
    /// </summary>
    /// <param name="request">Invoice request to apply.</param>
    /// <param name="billee">Optional embedded billee snapshot; retrieved from storage when null.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>A task completing after the separate invoice and item operations.</returns>
    /// <remarks>
    /// Profiles are fetched for a new invoice; existing snapshots are preserved. Conditional checkpoints
    /// prevent overlapping writers. The parent selects the item store. Definite storage failures allow exact
    /// retries; interrupted or uncertain writes remain blocked for recovery. This is not a transaction.
    /// </remarks>
    /// <exception cref="Niobium.ApplicationException">The biller or billee cannot be found.</exception>
    public virtual Task RunAsync(IssueInvoiceRequest request, Billee? billee, CancellationToken cancellationToken)
        => RunAsync(request, billee, null, cancellationToken);

    public virtual async Task RunAsync(IssueInvoiceRequest request, Billee? billee, InvoiceChangeOrigin? origin,
        CancellationToken cancellationToken)
        => await PrepareAsync(request, billee, origin, null, null, cancellationToken);

    internal Task RunReviewedAsync(IssueInvoiceRequest request, Billee billee, Biller biller, Guid operationId,
        InvoiceChangeOrigin origin, CancellationToken cancellationToken)
        => PrepareAsync(request, billee, origin, operationId, biller, cancellationToken);

    private async Task PrepareAsync(IssueInvoiceRequest request, Billee? billee, InvoiceChangeOrigin? origin,
        Guid? mcpOperation, Biller? reviewedBiller, CancellationToken cancellationToken)
    {
        InvoiceValidation.ValidateRequest(request);
        InvoiceDomain domain = await invoiceRepo.GetAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID),
            forceLoad: true, cancellationToken: cancellationToken);
        Invoice? stored = await domain.TryGetEntityAsync(cancellationToken);
        if (stored != null && mcpOperation != null)
        {
            if (!stored.OwnedByMcpOperation(request.BillerID, request.Tenant, request.InvoiceID, mcpOperation.Value))
                throw new ApplicationException(InternalError.Conflict, "Invoice identifier is held by another operation.");
            if (InvoiceItemStore.GetLayout(stored) != InvoiceItemLayout.BillerScoped)
                throw new ApplicationException(InternalError.Conflict, "The MCP allocation does not select biller-scoped invoice items.");
            if (stored.GetPreparationStage() is InvoicePreparationStage.Ready or InvoicePreparationStage.Frozen)
                return;
            // An exact retry must keep the original billee snapshot and preparation fingerprint.
            billee = null;
        }
        Invoice parent;
        if (stored == null)
        {
            Biller biller = reviewedBiller
                ?? await profileService.RetrieveAsync(request.Tenant, request.BillerID, cancellationToken: cancellationToken)
                ?? throw new ApplicationException(InternalError.NotFound, "Biller does not exist.");
            Billee? directoryBillee = await billeeRepo.RetrieveAsync(Billee.BuildPartitionKey(request.BillerID),
                Billee.BuildRowKey(request.BilleeID), cancellationToken: cancellationToken);
            // Trusted imports can carry an unregistered billee, but cannot override a directory disable.
            await disablements.RequireNewUseAsync(request.BillerID, request.BilleeID, directoryBillee, cancellationToken);
            billee ??= directoryBillee ?? throw new ApplicationException(InternalError.NotFound, "Billee does not exist.");
            InvoiceValidation.ValidateParties(request, biller, billee);
            parent = Invoice.BuildNew(request.InvoiceID, biller, billee);
            if (mcpOperation.HasValue)
                parent.ClaimMcpOperation(mcpOperation.Value);
            domain = await invoiceRepo.BuildAsync(parent, cancellationToken);
        }
        else
        {
            parent = stored;
            if (stored.Tenant != request.Tenant)
            {
                throw new ApplicationException(InternalError.BadRequest, "Invoice tenant must match the request.");
            }
            bool frozen = InvoiceContent.IsFrozen(stored);
            if (frozen && stored.Billee != request.BilleeID)
            {
                throw new ApplicationException(InternalError.Conflict, "Notification content is frozen; the billee cannot change.");
            }
            bool changingBillee = stored.Billee != request.BilleeID;
            bool completingUnpreparedInvoice = !frozen && stored.GetPreparationStage() != InvoicePreparationStage.Ready;
            if (changingBillee || completingUnpreparedInvoice)
            {
                Billee? directoryBillee = await billeeRepo.RetrieveAsync(Billee.BuildPartitionKey(request.BillerID),
                    Billee.BuildRowKey(request.BilleeID), cancellationToken: cancellationToken);
                await disablements.RequireNewUseAsync(request.BillerID, request.BilleeID, directoryBillee, cancellationToken);
                if (changingBillee)
                    billee ??= directoryBillee
                        ?? throw new ApplicationException(InternalError.NotFound, "Billee does not exist.");
            }
            if (billee != null)
            {
                InvoiceValidation.ValidateBillee(request, billee, stored.GrandTotalCurrency);
            }
        }

        InvoiceChangeOrigin caller = origin ?? new(InvoiceChangeAuthority.UnattributedCoreCaller, nameof(UpsertFlow));
        domain.SetChangeOrigin(caller with
        {
            Reason = request.ChangeReason?.Trim() ?? caller.Reason
        });
        // MCP always claims isolated line storage from its first committed preparation.
        InvoiceItemCreationIntent creationIntent = mcpOperation.HasValue
            ? InvoiceItemCreationIntent.ReviewedOperation : InvoiceItemCreationIntent.Ordinary;
        bool initializeScopedItems = stored == null
            && itemRepo.LayoutForNewInvoice(creationIntent) == InvoiceItemLayout.BillerScoped;
        InvoiceItem[] existing;
        if (initializeScopedItems)
        {
            await itemRepo.RequireEmptyBillerPartitionAsync(parent, cancellationToken);
            existing = [];
        }
        else
        {
            existing = await itemRepo.ReadAsync(parent, cancellationToken).ToArrayAsync(cancellationToken);
        }
        bool changed = await domain.UpdateAsync(request, existing, billee,
            newInvoice: stored == null, initializeScopedItems: initializeScopedItems, cancellationToken);
        if (!changed)
        {
            return;
        }

        Invoice prepared = await domain.GetEntityAsync(cancellationToken);
        bool scopedItems = InvoiceItemStore.GetLayout(prepared) == InvoiceItemLayout.BillerScoped;
        try
        {
            await itemRepo.ReplaceAsync(prepared, existing, request.InvoiceItems, cancellationToken);
        }
        catch (Exception failure) when (CanReleasePreparation(failure, scopedItems))
        {
            // A timeout or scoped write collision requires recovery. An
            // ordinary retry can replace only lines held by this preparation.
            try
            {
                await domain.FailPreparationAsync(cancellationToken);
            }
            catch (Exception checkpointFailure)
            {
                throw new AggregateException("Item preparation failed and its recovery checkpoint could not be saved.", failure, checkpointFailure);
            }
            throw;
        }

        // A failure reading back lines or completing the parent after a
        // successful replacement is not evidence that line work did not commit.
        InvoiceItem[] persisted = await itemRepo.ReadAsync(prepared, cancellationToken).ToArrayAsync(cancellationToken);
        await domain.CompletePreparationAsync(persisted, cancellationToken);
    }

    private static bool CanReleasePreparation(Exception failure, bool scopedItems)
        => failure is RepositoryFailureException { WriteOutcome: RepositoryWriteOutcome.NotCommitted } repository
            && (repository.Kind is RepositoryFailureKind.Rejected or RepositoryFailureKind.Missing
                || (!scopedItems && repository.Kind is RepositoryFailureKind.AlreadyExists or RepositoryFailureKind.Conflict or RepositoryFailureKind.StaleVersion));
}
