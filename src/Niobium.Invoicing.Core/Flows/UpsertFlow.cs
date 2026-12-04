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
/// <param name="billeeRepo">Repository for biller-scoped customer records.</param>
/// <param name="profileService">External biller profile service.</param>
public class UpsertFlow(
    IDomainRepository<InvoiceDomain, Invoice> invoiceRepo,
    InvoiceItemStore itemRepo,
    IRepository<Billee> billeeRepo,
    IProfileService<Biller> profileService) : IFlow
{
    /// <summary>
    /// Loads the current invoice, recognizes replays, and prepares changed content before replacing items.
    /// </summary>
    /// <param name="request">Invoice request to apply.</param>
    /// <param name="billee">Optional embedded customer snapshot; retrieved from storage when null.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>A task completing after the separate invoice and item operations.</returns>
    /// <remarks>
    /// Profiles are fetched for a new invoice; existing snapshots are preserved. Conditional checkpoints
    /// prevent overlapping writers. The parent selects the item store. Definite storage failures allow exact
    /// retries; interrupted or uncertain writes remain blocked for recovery. This is not a transaction.
    /// </remarks>
    /// <exception cref="Niobium.ApplicationException">The biller or customer cannot be found.</exception>
    public virtual Task RunAsync(IssueInvoiceRequest request, Billee? billee, CancellationToken cancellationToken)
        => RunAsync(request, billee, null, cancellationToken);

    public virtual async Task RunAsync(IssueInvoiceRequest request, Billee? billee, InvoiceChangeOrigin? origin,
        CancellationToken cancellationToken)
    {
        InvoiceValidation.ValidateRequest(request);
        InvoiceDomain domain = await invoiceRepo.GetAsync(
            Invoice.BuildPartitionKey(request.BillerID), Invoice.BuildRowKey(request.InvoiceID),
            forceLoad: true, cancellationToken: cancellationToken);
        Invoice? stored = await domain.TryGetEntityAsync(cancellationToken);
        Invoice parent;
        if (stored == null)
        {
            Biller biller = await profileService.RetrieveAsync(request.Tenant, request.BillerID, cancellationToken: cancellationToken)
                ?? throw new ApplicationException(InternalError.NotFound, "Biller does not exist.");
            billee ??= await billeeRepo.RetrieveAsync(Billee.BuildPartitionKey(request.BillerID),
                Billee.BuildRowKey(request.BilleeID), cancellationToken: cancellationToken)
                ?? throw new ApplicationException(InternalError.NotFound, "Billee does not exist.");
            InvoiceValidation.ValidateParties(request, biller, billee);
            parent = Invoice.BuildNew(request.InvoiceID, biller, billee);
            domain = await invoiceRepo.BuildAsync(parent, cancellationToken);
        }
        else
        {
            parent = stored;
            if (stored.Tenant != request.Tenant)
            {
                throw new ApplicationException(InternalError.BadRequest, "Invoice tenant must match the request.");
            }
            if (InvoiceContent.IsFrozen(stored) && stored.Billee != request.BilleeID)
            {
                throw new ApplicationException(InternalError.Conflict, "Notification content is frozen; the customer cannot change.");
            }
            if (billee == null && stored.Billee != request.BilleeID)
            {
                billee = await billeeRepo.RetrieveAsync(Billee.BuildPartitionKey(request.BillerID),
                    Billee.BuildRowKey(request.BilleeID), cancellationToken: cancellationToken)
                    ?? throw new ApplicationException(InternalError.NotFound, "Billee does not exist.");
            }
            if (billee != null)
            {
                InvoiceValidation.ValidateCustomer(request, billee, stored.GrandTotalCurrency);
            }
        }

        InvoiceChangeOrigin caller = origin ?? new(InvoiceChangeAuthority.UnattributedCoreCaller, nameof(UpsertFlow));
        domain.SetChangeOrigin(caller with
        {
            Reason = request.ChangeReason?.Trim() ?? caller.Reason
        });
        bool initializeScopedItems = stored == null && itemRepo.UseBillerScopedItemsForNewInvoices;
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
            InvoiceItem[] persisted = await itemRepo.ReadAsync(prepared, cancellationToken).ToArrayAsync(cancellationToken);
            await domain.CompletePreparationAsync(persisted, cancellationToken);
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
    }

    private static bool CanReleasePreparation(Exception failure, bool scopedItems)
    {
        int? status = failure switch
        {
            Azure.RequestFailedException error => error.Status,
            HttpRequestException error => (int?)error.StatusCode,
            _ => null
        };
        return status is 400 or 404 or 413 or 422
            || (!scopedItems && status is 409 or 412);
    }
}
