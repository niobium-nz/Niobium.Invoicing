using System.Net;
using Azure;
using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Drafts;

internal readonly record struct InvoiceIssueIntent(Guid Biller, Guid Group, Guid Actor, Guid OperationId,
    string InputRevision, string ReviewRevision);

internal enum InvoiceIssueStep
{
    Review,
    Prepare,
    Completed,
}

internal sealed record InvoiceIssueDecision(InvoiceIssueStep Step, long InvoiceId, InvoiceIssueOperation? Allocation = null,
    InvoiceIssueReceipt? Receipt = null);

/// <summary>Owns allocation, retries and durable completion for the biller's one issue operation.</summary>
public sealed class InvoiceIssueOperationDomain(IRepository<InvoiceIssueOperation> operations, IRepository<Invoice> invoices,
    TimeProvider clock)
{
    private const int MaximumSlots = 64;

    internal async Task<InvoiceIssueDecision> ResolveAsync(InvoiceIssueIntent intent, CancellationToken cancellationToken)
    {
        InvoiceIssueOperation? existing = await ReadAsync(intent, cancellationToken);
        if (existing != null)
            return await ResolveAllocationAsync(intent, existing, cancellationToken);

        return new(InvoiceIssueStep.Review, Invoice.ParseID(clock.GetUtcNow()));
    }

    internal async Task<InvoiceIssueDecision> ReserveAsync(InvoiceIssueIntent intent, long candidate,
        InvoiceIssueQuote reviewed, CancellationToken cancellationToken)
    {
        RequireReviewedQuote(intent, reviewed);
        InvoiceIssueOperation proposed = InvoiceIssueOperation.Begin(intent.Biller, intent.Group, intent.Actor,
            intent.OperationId, candidate, intent.InputRevision, reviewed);
        InvoiceIssueOperation saved = await WriteAsync(intent, proposed, create: true, cancellationToken);
        return await ResolveAllocationAsync(intent, saved, cancellationToken);
    }

    internal async Task<InvoiceIssueDecision> AfterPreparationAsync(InvoiceIssueIntent intent, InvoiceIssueOperation allocation,
        ApplicationException? preparationConflict, CancellationToken cancellationToken)
    {
        VerifyOperation(intent, allocation);
        // A successful IssueFlow return already acknowledges prepared content. Do not reallocate
        // a successful operation based on a later mutable parent read.
        if (preparationConflict == null)
            return await CompleteAsync(intent, allocation, cancellationToken);

        Invoice? parent = await ReadParentAsync(allocation, cancellationToken);
        if (parent != null)
        {
            if (!OwnsInvoice(parent, allocation))
            {
                InvoiceIssueOperation moved = await AdvanceAsync(intent, allocation, cancellationToken);
                return await ResolveAllocationAsync(intent, moved, cancellationToken);
            }
            if (IsPrepared(parent))
                return await CompleteAsync(intent, allocation, cancellationToken);
        }
        // Retain the original preparation conflict when storage gives no evidence to resolve it.
        return await Task.FromException<InvoiceIssueDecision>(preparationConflict);
    }

    internal static void RequireReviewedQuote(InvoiceIssueIntent intent, InvoiceIssueQuote quote)
    {
        if (!String.Equals(quote.ReviewRevision, intent.ReviewRevision, StringComparison.Ordinal))
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.StaleReview, "The invoice changed since it was reviewed. Preview again before issuing.");
    }

    private async Task<InvoiceIssueDecision> ResolveAllocationAsync(InvoiceIssueIntent intent, InvoiceIssueOperation operation,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaximumSlots; attempt++)
        {
            VerifyOperation(intent, operation);
            if (operation.Completed)
                return Receipt(operation);

            Invoice? parent = await ReadParentAsync(operation, cancellationToken);
            if (parent == null)
                return Prepare(operation);

            if (OwnsInvoice(parent, operation))
            {
                return IsPrepared(parent)
                    ? await CompleteAsync(intent, operation, cancellationToken)
                    : Prepare(operation);
            }
            operation = await AdvanceAsync(intent, operation, cancellationToken);
        }

        throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.RetryOriginalOperation, "Invoice allocation is busy. Retry with the same operation ID.");
    }

    private async Task<InvoiceIssueDecision> CompleteAsync(InvoiceIssueIntent intent, InvoiceIssueOperation operation,
        CancellationToken cancellationToken)
    {
        InvoiceIssueOperation completed = await WriteAsync(intent, operation.MarkCompleted(), create: false, cancellationToken);
        VerifyOperation(intent, completed);
        if (!completed.Completed || !SameAllocation(completed, operation))
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.RetryOriginalOperation, "The issuance checkpoint changed; retry with the same operation ID.");
        return Receipt(completed);
    }

    private Task<InvoiceIssueOperation> AdvanceAsync(InvoiceIssueIntent intent, InvoiceIssueOperation operation,
        CancellationToken cancellationToken)
    {
        if (operation.Completed || operation.Attempt >= MaximumSlots - 1 || operation.InvoiceId <= 1)
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "This operation has no free invoice slot.");

        InvoiceIssueOperation next = operation.WithAllocation(operation.InvoiceId - 1, operation.Attempt + 1);
        return WriteAsync(intent, next, create: false, cancellationToken);
    }

    private Task<InvoiceIssueOperation?> ReadAsync(InvoiceIssueIntent intent, CancellationToken cancellationToken)
    {
        StorageKey key = InvoiceIssueOperation.Key(intent.Biller, intent.OperationId);
        return operations.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
    }

    private async Task<Invoice?> ReadParentAsync(InvoiceIssueOperation operation, CancellationToken cancellationToken)
    {
        Invoice? parent = await invoices.RetrieveAsync(Invoice.BuildPartitionKey(operation.Biller),
            Invoice.BuildRowKey(operation.InvoiceId), cancellationToken: cancellationToken);
        if (parent != null && (parent.Biller != operation.Biller || parent.GetID() != operation.InvoiceId))
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "The invoice allocation could not be verified.");
        if (parent != null && OwnsInvoice(parent, operation) && InvoiceItemStore.GetLayout(parent) != InvoiceItemLayout.BillerScoped)
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "The MCP allocation does not select biller-scoped invoice items.");
        return parent;
    }

    private async Task<InvoiceIssueOperation> WriteAsync(InvoiceIssueIntent intent, InvoiceIssueOperation entry,
        bool create, CancellationToken cancellationToken)
    {
        try
        {
            if (create)
                await operations.CreateAsync([entry], replaceIfExist: false, cancellationToken: cancellationToken);
            else
            {
                if (String.IsNullOrWhiteSpace(entry.ETag) || entry.ETag == "*")
                    throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "Cannot change the operation checkpoint without its saved version.");
                await operations.UpdateAsync([entry], preconditionCheck: true, mergeIfExists: false, cancellationToken: cancellationToken);
            }
        }
        catch (Exception failure) when (failure is RequestFailedException { Status: 409 or 412 }
            or HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed })
        {
            // A conditional writer can lose to a concurrent exact retry. Never trust a write-response copy.
        }

        InvoiceIssueOperation? latest = await ReadAsync(intent, cancellationToken);
        return latest ?? throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.RetryOriginalOperation, "The issuance checkpoint is unavailable; retry with the same operation ID.");
    }

    private static void VerifyOperation(InvoiceIssueIntent intent, InvoiceIssueOperation operation)
    {
        if (operation.Biller != intent.Biller || operation.ManagementGroup != intent.Group
            || operation.Actor != intent.Actor || operation.OperationId != intent.OperationId)
            throw new ApplicationException(InternalError.NotFound, "This issue operation is unavailable.");
        if (!operation.SupportsLineEncoding() || operation.InvoiceId <= 0 || operation.Attempt < 0
            || operation.InputRevision != intent.InputRevision)
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.OperationIdInUse, "This operation ID is already assigned to another request or is not supported.");
    }

    private static InvoiceIssueDecision Prepare(InvoiceIssueOperation operation)
    {
        return new(InvoiceIssueStep.Prepare, operation.InvoiceId, operation);
    }

    private static InvoiceIssueDecision Receipt(InvoiceIssueOperation operation)
        => new(InvoiceIssueStep.Completed, operation.InvoiceId, Receipt: operation.ReadReceipt());

    private static bool OwnsInvoice(Invoice invoice, InvoiceIssueOperation operation)
        => invoice.OwnedByMcpOperation(operation.Biller, operation.ManagementGroup, operation.InvoiceId, operation.OperationId);

    private static bool IsPrepared(Invoice invoice)
        => invoice.GetPreparationStage() is InvoicePreparationStage.Ready or InvoicePreparationStage.Frozen;

    private static bool SameAllocation(InvoiceIssueOperation left, InvoiceIssueOperation right)
        => left.Biller == right.Biller && left.ManagementGroup == right.ManagementGroup && left.Actor == right.Actor
            && left.OperationId == right.OperationId && left.InvoiceId == right.InvoiceId && left.Attempt == right.Attempt
            && left.InputRevision == right.InputRevision && left.ReviewedQuote == right.ReviewedQuote && left.Version == right.Version;
}
