using Niobium.Invoicing.Drafts;

namespace Niobium.Invoicing.Flows;

public sealed class InvoiceDraftFlow(IDomainRepository<InvoiceDraftDomain, InvoiceDraft> drafts) : IFlow
{
    public async Task<SavedInvoiceDraft> CreateAsync(Guid biller, Guid group, Guid draftId, Guid actor,
        InvoiceDraftContent content, CancellationToken cancellationToken)
    {
        InvoiceDraftDomain draft = await LoadAsync(biller, group, draftId, cancellationToken);
        return await draft.CreateAsync(biller, group, draftId, actor, content, cancellationToken);
    }

    public async Task<SavedInvoiceDraft> GetAsync(Guid biller, Guid group, Guid draftId, CancellationToken cancellationToken)
    {
        InvoiceDraftDomain draft = await LoadAsync(biller, group, draftId, cancellationToken);
        return await draft.ReadAsync(biller, group, draftId, cancellationToken);
    }

    private Task<InvoiceDraftDomain> LoadAsync(Guid biller, Guid group, Guid draftId, CancellationToken cancellationToken)
    {
        if (biller == Guid.Empty || group == Guid.Empty || draftId == Guid.Empty)
            throw new ApplicationException(InternalError.BadRequest, "The biller, management group and draft ID are required.");
        StorageKey key = InvoiceDraft.Key(biller, draftId);
        return drafts.GetAsync(key.PartitionKey, key.RowKey, forceLoad: true, cancellationToken: cancellationToken);
    }
}
