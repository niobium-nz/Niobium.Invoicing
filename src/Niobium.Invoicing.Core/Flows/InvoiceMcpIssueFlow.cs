using Niobium.Invoicing.Customers;
using Niobium.Invoicing.Drafts;

using Niobium.Invoicing.Domains;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Profile;

namespace Niobium.Invoicing.Flows;

public sealed record InvoiceIssueInput(Guid CustomerId, IReadOnlyList<InvoiceDraftItem> Lines,
    DateTimeOffset? DueBy = null, int InvoiceCycle = 0, DateTimeOffset? BillingPeriodStart = null,
    DateTimeOffset? BillingPeriodEnd = null, string? Terms = null, string? PaymentInstructions = null);

public sealed record InvoiceIssueQuote(Guid CustomerId, string CustomerName, string Currency, long SubtotalCents,
    long TaxCents, long GrandTotalCents, DateTimeOffset DueBy, string? PaymentInstructions, string ReviewRevision);

public sealed record InvoiceIssueReceipt(long InvoiceId, InvoiceIssueQuote Quote);

/// <summary>Prepare or issue a new standalone invoice without notification, using a durable operation identity.</summary>
public sealed class InvoiceMcpIssueFlow(IRepository<InvoiceIssueOperation> operations, IRepository<Invoice> invoices,
    IRepository<Billee> customers, IProfileService<Biller> profiles, CustomerDirectoryFlow directory, InvoiceItemStore items,
    IssueFlow issuer,
    TimeProvider clock) : IFlow
{
    private const int MaximumSlots = 64;

    public async Task<InvoiceIssueQuote> PreviewAsync(Guid biller, Guid group, InvoiceIssueInput input,
        CancellationToken cancellationToken)
    {
        InvoiceIssueInput normalized = Normalize(biller, group, input);
        long candidate = Invoice.ParseID(clock.GetUtcNow());
        InvoiceIssuePlan plan = await PlanAsync(biller, group, candidate, normalized, cancellationToken);
        return plan.Quote;
    }

    public async Task<InvoiceIssueReceipt> IssueAsync(Guid biller, Guid group, Guid actor, Guid operationId,
        InvoiceIssueInput input, DateTimeOffset reviewedDueBy, string reviewRevision, CancellationToken cancellationToken)
    {
        InvoiceIssueInput normalized = Normalize(biller, group, input);
        if (actor == Guid.Empty || actor != biller || operationId == Guid.Empty || reviewedDueBy == default
            || !InvoiceIssueOperation.IsReviewRevision(reviewRevision))
            throw BadRequest("The actor, operation ID and reviewed quote are required.");
        if (normalized.DueBy != null && normalized.DueBy != reviewedDueBy)
            throw BadRequest("The input due date must match the reviewed quote.");
        normalized = normalized with
        {
            DueBy = reviewedDueBy.ToUniversalTime()
        };

        string inputRevision = InvoiceIssueOperation.ContentRevision(normalized, reviewRevision);
        InvoiceIssueOperation? operation = await LoadAsync(biller, operationId, cancellationToken);
        if (operation == null)
        {
            RequireScopedItems();
            long candidate = Invoice.ParseID(clock.GetUtcNow());
            InvoiceIssuePlan plan = await PlanAsync(biller, group, candidate, normalized, cancellationToken);
            VerifyQuote(plan.Quote, reviewRevision);
            InvoiceIssueOperation proposed = InvoiceIssueOperation.Begin(biller, group, actor, operationId, candidate,
                inputRevision, plan.Quote);
            operation = await TryWriteAsync(proposed, create: true, cancellationToken);
        }

        for (int attempt = 0; attempt < MaximumSlots; attempt++)
        {
            operation.Verify(biller, group, actor, operationId, inputRevision);
            if (operation.Completed)
                return operation.ReadReceipt();

            Invoice? saved = await ReadInvoiceAsync(biller, operation.InvoiceId, cancellationToken);
            if (saved != null && !OwnsInvoice(saved, operation))
            {
                operation = await TryWriteAsync(operation.NextCandidate(MaximumSlots), create: false, cancellationToken);
                continue;
            }
            if (saved != null && IsPrepared(saved))
                return await CompleteAsync(operation, cancellationToken);

            RequireScopedItems();
            InvoiceIssuePlan plan = await PlanAsync(biller, group, operation.InvoiceId, normalized, cancellationToken, operation);
            VerifyQuote(plan.Quote, reviewRevision);
            InvoiceChangeOrigin origin = new(InvoiceChangeAuthority.AuthenticatedBiller, actor.ToString(),
                "Issued through Invoicing MCP");
            try
            {
                await issuer.RunMcpAsync(plan.Request, plan.Customer, plan.Biller, operationId, origin, cancellationToken);
            }
            catch (ApplicationException conflict) when (conflict.ErrorCode == 409)
            {
                // Another operation can occupy this slot, or an exact retry can race a worker.
                // Move only after reading affirmative proof that another operation owns the slot.
                Invoice? winner = await ReadInvoiceAsync(biller, operation.InvoiceId, cancellationToken);
                if (winner == null)
                    throw;
                if (!OwnsInvoice(winner, operation))
                {
                    operation = await TryWriteAsync(operation.NextCandidate(MaximumSlots), create: false, cancellationToken);
                    continue;
                }
                if (!IsPrepared(winner))
                    throw;
            }

            return await CompleteAsync(operation, cancellationToken);
        }
        throw Conflict("Invoice allocation is busy. Retry with the same operation ID.");
    }

    private async Task<InvoiceIssueReceipt> CompleteAsync(InvoiceIssueOperation operation, CancellationToken cancellationToken)
    {
        InvoiceIssueOperation completed = await TryWriteAsync(operation.MarkCompleted(), create: false, cancellationToken);
        if (!completed.Completed || !completed.IsSameAllocation(operation))
            throw Conflict("The issuance checkpoint changed; retry with the same operation ID.");
        return completed.ReadReceipt();
    }

    private static bool OwnsInvoice(Invoice invoice, InvoiceIssueOperation operation)
        => invoice.Biller == operation.Biller && invoice.Tenant == operation.ManagementGroup
            && invoice.GetID() == operation.InvoiceId && invoice.McpIssueOperation == operation.OperationId.ToString("D");

    private static bool IsPrepared(Invoice invoice)
        => invoice.GetPreparationStage() is InvoicePreparationStage.Ready or InvoicePreparationStage.Frozen;

    private Task<InvoiceIssueOperation?> LoadAsync(Guid biller, Guid id, CancellationToken cancellationToken)
    {
        StorageKey key = InvoiceIssueOperation.Key(biller, id);
        return operations.RetrieveAsync(key.PartitionKey, key.RowKey, cancellationToken: cancellationToken);
    }

    private Task<Invoice?> ReadInvoiceAsync(Guid biller, long invoiceId, CancellationToken cancellationToken)
        => invoices.RetrieveAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceId), cancellationToken: cancellationToken);

    private async Task<InvoiceIssueOperation> TryWriteAsync(InvoiceIssueOperation entry, bool create,
        CancellationToken cancellationToken)
    {
        try
        {
            if (create)
                await operations.CreateAsync([entry], replaceIfExist: false, cancellationToken: cancellationToken);
            else
            {
                entry.RequireVersion();
                await operations.UpdateAsync([entry], preconditionCheck: true, mergeIfExists: false, cancellationToken: cancellationToken);
            }
        }
        catch (Exception failure) when (InvoiceIssueOperation.IsWriteConflict(failure))
        {
            // Use the conditional winner (not the response copy) on the next decision.
        }
        InvoiceIssueOperation? latest = await LoadAsync(entry.Biller, entry.OperationId, cancellationToken);
        return latest ?? throw Conflict("The issuance checkpoint is unavailable; retry with the same operation ID.");
    }

    private async Task<InvoiceIssuePlan> PlanAsync(Guid biller, Guid group, long invoiceId, InvoiceIssueInput input,
        CancellationToken cancellationToken, InvoiceIssueOperation? operation = null)
    {
        await directory.RequireHomeAsync(biller, group, cancellationToken);
        Biller profile = await profiles.RetrieveAsync(group, biller, cancellationToken: cancellationToken)
            ?? throw new ApplicationException(InternalError.NotFound, "Billing profile is unavailable.");
        Billee customer = await customers.RetrieveAsync(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(input.CustomerId),
            cancellationToken: cancellationToken)
            ?? throw new ApplicationException(InternalError.NotFound, "Customer is unavailable.");
        await directory.RequireNewUseAsync(biller, input.CustomerId, customer, cancellationToken);
        DateTimeOffset issuedAt = Invoice.ParseID(invoiceId);
        IssueInvoiceRequest request = new()
        {
            InvoiceID = invoiceId,
            BillerID = biller,
            Tenant = group,
            BilleeID = input.CustomerId,
            DueBy = input.DueBy ?? issuedAt.AddDays(7),
            Terms = input.Terms,
            PaymentInstructions = input.PaymentInstructions,
            InvoiceCycle = input.InvoiceCycle,
            BillingPeriodStartDay = input.BillingPeriodStart,
            BillingPeriodEndDay = input.BillingPeriodEnd,
            InvoiceItems = [.. input.Lines.Select((line, index) => new InvoiceItem
            {
                Invoice = issuedAt,
                ID = operation?.LineId(index, input.Lines.Count)
                    ?? InvoiceIssueOperation.OrderedLineId(index, input.Lines.Count),
                Subject = line.Subject,
                Description = line.Description,
                UnitPriceCents = line.UnitPriceCents,
                Quantity = line.Quantity,
                UnitPriceCurrency = customer.Currency,
                LineTotalCurrency = customer.Currency,
            })],
            NotifyBillee = false,
        };
        InvoiceValidation.ValidateParties(request, profile, customer);
        Invoice snapshot = Invoice.BuildNew(invoiceId, profile, customer);
        InvoiceValidation.Totals totals = InvoiceValidation.ValidateAndCalculate(request, snapshot, request.InvoiceItems);
        string? instructions = input.PaymentInstructions ?? snapshot.PaymentInstructions;
        InvoiceIssueQuote quote = new(input.CustomerId, customer.Name, snapshot.GrandTotalCurrency,
            totals.Subtotal, totals.Tax, totals.GrandTotal, totals.DueBy.ToUniversalTime(), instructions, "");
        string revision = InvoiceIssueOperation.ReviewRevision(biller, group, input with
        {
            DueBy = quote.DueBy
        },
            quote, snapshot);
        return new(request, profile, customer, quote with
        {
            ReviewRevision = revision
        });
    }

    private static InvoiceIssueInput Normalize(Guid biller, Guid group, InvoiceIssueInput input)
    {
        if (biller == Guid.Empty || group == Guid.Empty || input == null || input.CustomerId == Guid.Empty
            || input.Lines == null || input.Lines.Count is < 1 or > InvoiceDraftPreviewFlow.MaximumLines
            || input.Lines.Any(line => line == null || String.IsNullOrWhiteSpace(line.Subject)
                || line.Subject.Length > 250 || line.Description?.Length > 2000 || line.Quantity < 1 || line.UnitPriceCents < 0)
            || input.Terms?.Length > 2000 || input.PaymentInstructions?.Length > 2000)
            throw BadRequest("Provide a customer, supported billing fields and 1–100 valid lines.");

        return input with
        {
            Lines = [.. input.Lines.Select(line => line with { Subject = line.Subject.Trim(), Description = line.Description?.Trim() })],
            DueBy = input.DueBy?.ToUniversalTime(),
            BillingPeriodStart = input.BillingPeriodStart?.ToUniversalTime(),
            BillingPeriodEnd = input.BillingPeriodEnd?.ToUniversalTime(),
            Terms = input.Terms?.Trim(),
            PaymentInstructions = input.PaymentInstructions?.Trim(),
        };
    }

    private static void VerifyQuote(InvoiceIssueQuote quote, string reviewRevision)
    {
        if (!String.Equals(quote.ReviewRevision, reviewRevision, StringComparison.Ordinal))
            throw Conflict("The invoice changed since it was reviewed. Preview again before issuing.");
    }

    private void RequireScopedItems()
    {
        if (!items.UseBillerScopedItemsForNewInvoices)
            throw new ApplicationException(InternalError.Forbidden, "New MCP issuance is not enabled in this environment.");
    }

    private static ApplicationException BadRequest(string message) => new(InternalError.BadRequest, message);
    private static ApplicationException Conflict(string message) => new(InternalError.Conflict, message);
    private sealed record InvoiceIssuePlan(IssueInvoiceRequest Request, Biller Biller, Billee Customer, InvoiceIssueQuote Quote);
}
