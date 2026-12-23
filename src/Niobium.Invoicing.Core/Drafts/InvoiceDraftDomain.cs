using Azure;
using Niobium.Invoicing.Customers;
using Niobium.Invoicing.Flows;
using System.Net;

namespace Niobium.Invoicing.Drafts;

public sealed class InvoiceDraftDomain(Lazy<IRepository<InvoiceDraft>> repository,
    IEnumerable<IDomainEventHandler<IDomain<InvoiceDraft>>> handlers, Lazy<IRepository<Billee>> customers, TimeProvider clock,
    CustomerDisablementStore disablements)
    : GenericDomain<InvoiceDraft>(repository, handlers)
{
    internal async Task<SavedInvoiceDraft> ReadAsync(Guid biller, Guid group, Guid draftId, CancellationToken cancellationToken)
    {
        InvoiceDraft saved = await GetEntityAsync(cancellationToken);
        VerifyOwner(saved, biller, group, draftId);
        return saved.Read();
    }

    internal async Task<SavedInvoiceDraft> CreateAsync(Guid biller, Guid group, Guid draftId, Guid actor,
        InvoiceDraftContent content, CancellationToken cancellationToken)
    {
        if (actor == Guid.Empty || content == null || content.CustomerId == Guid.Empty || content.Lines == null
            || content.Lines.Count is < 1 or > InvoiceDraftPreviewFlow.MaximumLines
            || content.Lines.Any(item => item?.Subject == null))
            throw new ApplicationException(InternalError.BadRequest, "A customer and between 1 and 100 draft items are required.");

        InvoiceDraft proposed = InvoiceDraft.Capture(biller, group, draftId, actor, content, clock.GetUtcNow());
        InvoiceDraft? existing = await TryGetEntityAsync(cancellationToken);
        if (existing != null)
            return ReadReplay(existing, proposed);

        Billee? customer = await customers.Value.RetrieveAsync(Billee.BuildPartitionKey(biller),
            Billee.BuildRowKey(content.CustomerId), cancellationToken: cancellationToken);
        if (customer == null || customer.Biller != biller || customer.ID != content.CustomerId)
            throw new ApplicationException(InternalError.NotFound, "The draft customer is unavailable.");
        DateTimeOffset? disabledAt = await disablements.DisabledAtAsync(customer, cancellationToken);
        if (disabledAt.HasValue)
            throw new ApplicationException(InternalError.NotFound, "The draft customer is unavailable.");

        try
        {
            await SaveAsync([proposed], cancellationToken: cancellationToken);
            return proposed.Read();
        }
        catch (Exception conflict) when (conflict is RequestFailedException { Status: 409 }
            or HttpRequestException { StatusCode: HttpStatusCode.Conflict })
        {
            // A concurrent creation can win the same draft ID.
            await ReloadAsync(cancellationToken);
            InvoiceDraft winner = await GetEntityAsync(cancellationToken);
            return ReadReplay(winner, proposed);
        }
    }

    private static SavedInvoiceDraft ReadReplay(InvoiceDraft saved, InvoiceDraft proposed)
    {
        VerifyOwner(saved, proposed.Biller, proposed.ManagementGroup, proposed.DraftId);
        if (!saved.Matches(proposed))
            throw new ApplicationException(InternalError.Conflict, "This draft ID already belongs to different content.");
        return saved.Read();
    }

    private static void VerifyOwner(InvoiceDraft saved, Guid biller, Guid group, Guid draftId)
    {
        if (saved.Biller != biller || saved.ManagementGroup != group || saved.DraftId != draftId)
            throw new ApplicationException(InternalError.NotFound, "The draft is unavailable to this biller.");
    }
}
