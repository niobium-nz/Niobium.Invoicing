using System.Text.Json.Serialization;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.History;
using Niobium.Profile;

namespace Niobium.Invoicing.Flows;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceIssueInput(Guid BilleeId, IReadOnlyList<InvoiceDraftItem> Lines,
    DateTimeOffset? DueBy = null, int InvoiceCycle = 0, DateTimeOffset? BillingPeriodStart = null,
    DateTimeOffset? BillingPeriodEnd = null, string? Terms = null, string? PaymentInstructions = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceIssueQuote(Guid BilleeId, string BilleeName, string Currency, long SubtotalCents,
    long TaxCents, long GrandTotalCents, DateTimeOffset DueBy, string? PaymentInstructions, string ReviewRevision)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InvoiceHtmlLink? HtmlPreview
    {
        get;
        init;
    }
}

public sealed record InvoiceIssueReceipt(long InvoiceId, InvoiceIssueQuote Quote);

public sealed record InvoiceRenderedPreview(InvoiceIssueQuote Quote, string Html);

/// <summary>Prepare or issue a new standalone invoice without notification, using a durable operation identity.</summary>
public sealed class InvoiceMcpIssueFlow(InvoiceIssueOperationDomain operations,
    IRepository<Billee> billees, IProfileService<Biller> profiles, BilleeDirectoryFlow directory,
    Func<IssueFlow> createIssuer,
    TimeProvider clock) : IFlow
{
    public async Task<InvoiceIssueQuote> PreviewAsync(Guid biller, Guid group, InvoiceIssueInput input,
        CancellationToken cancellationToken)
    {
        InvoiceIssueInput normalized = Normalize(biller, group, input);
        long candidate = Invoice.ParseID(clock.GetUtcNow());
        InvoiceIssuePlan plan = await PlanAsync(biller, group, candidate, normalized, cancellationToken);
        return plan.Quote;
    }

    /// <summary>Render the exact validated preview plan without allocating or persisting an invoice.</summary>
    public async Task<InvoiceRenderedPreview> RenderPreviewAsync(Guid biller, Guid group, InvoiceIssueInput input,
        CancellationToken cancellationToken)
    {
        InvoiceIssueInput normalized = Normalize(biller, group, input);
        long candidate = Invoice.ParseID(clock.GetUtcNow());
        InvoiceIssuePlan plan = await PlanAsync(biller, group, candidate, normalized, cancellationToken);
        InvoiceDomain.InitializeDraftDefaults(plan.Snapshot);
        InvoiceItem[] items = plan.Request.InvoiceItems.ToArray();
        InvoiceDomain.ApplyPreparedCommercialContent(plan.Snapshot, plan.Request, plan.Totals, items);
        string parent = await InvoiceDomain.RenderHTMLAsync(plan.Snapshot,
            InvoiceLifecycleSnapshot.Create(InvoicePreparationStage.Draft), cancellationToken, preview: true);
        string html = await HTMLFlow.RenderItemsAsync(parent, items.ToAsyncEnumerable(), cancellationToken);
        return new(plan.Quote, html);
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

        InvoiceIssueIntent intent = new(biller, group, actor, operationId,
            InvoiceIssueOperation.ContentRevision(normalized, reviewRevision), reviewRevision);
        InvoiceIssueDecision next = await operations.ResolveAsync(intent, cancellationToken);
        if (next.Step == InvoiceIssueStep.Review)
        {
            InvoiceIssuePlan plan = await PlanAsync(biller, group, next.InvoiceId, normalized, cancellationToken);
            next = await operations.ReserveAsync(intent, next.InvoiceId, plan.Quote, cancellationToken);
        }

        while (next is { Step: InvoiceIssueStep.Prepare, Allocation: { } allocation })
        {
            InvoiceIssuePlan plan = await PlanAsync(biller, group, next.InvoiceId, normalized, cancellationToken, allocation);
            InvoiceIssueOperationDomain.RequireReviewedQuote(intent, plan.Quote);
            InvoiceChangeOrigin origin = new(InvoiceChangeAuthority.AuthenticatedBiller, actor.ToString(),
                "Issued through Invoicing MCP");
            // The shared domain repository has a per-flow instance/partition cache.
            // Obtain a fresh transient IssueFlow for each preparation attempt, so
            // simultaneous requests or slot retries cannot see another attempt's
            // uncommitted domain before the conditional Table write.
            IssueFlow issuer = createIssuer();
            ApplicationException? conflict = null;
            try
            {
                await issuer.RunMcpAsync(plan.Request, plan.Billee, plan.Biller, operationId, origin, cancellationToken);
            }
            catch (ApplicationException failure) when (failure.ErrorCode == 409)
            {
                conflict = failure;
            }
            next = await operations.AfterPreparationAsync(intent, allocation, conflict, cancellationToken);
        }

        return next.Receipt ?? throw new InvalidOperationException("A completed issuance receipt is required.");
    }

    private async Task<InvoiceIssuePlan> PlanAsync(Guid biller, Guid group, long invoiceId, InvoiceIssueInput input,
        CancellationToken cancellationToken, InvoiceIssueOperation? operation = null)
    {
        await directory.RequireHomeAsync(biller, group, cancellationToken);
        Biller profile = await profiles.RetrieveAsync(group, biller, cancellationToken: cancellationToken)
            ?? throw new ApplicationException(InternalError.NotFound, "Billing profile is unavailable.");
        Billee billee = await billees.RetrieveAsync(Billee.BuildPartitionKey(biller), Billee.BuildRowKey(input.BilleeId),
            cancellationToken: cancellationToken)
            ?? throw new ApplicationException(InternalError.NotFound, "Billee is unavailable.");
        await directory.RequireNewUseAsync(biller, input.BilleeId, billee, cancellationToken);
        DateTimeOffset issuedAt = Invoice.ParseID(invoiceId);
        IssueInvoiceRequest request = new()
        {
            InvoiceID = invoiceId,
            BillerID = biller,
            Tenant = group,
            BilleeID = input.BilleeId,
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
                UnitPriceCurrency = billee.Currency,
                LineTotalCurrency = billee.Currency,
            })],
            NotifyBillee = false,
        };
        InvoiceValidation.ValidateParties(request, profile, billee);
        Invoice snapshot = Invoice.BuildNew(invoiceId, profile, billee);
        InvoiceValidation.Totals totals = InvoiceValidation.ValidateAndCalculate(request, snapshot, request.InvoiceItems);
        string? instructions = input.PaymentInstructions ?? snapshot.PaymentInstructions;
        InvoiceIssueQuote quote = new(input.BilleeId, billee.Name, snapshot.GrandTotalCurrency,
            totals.Subtotal, totals.Tax, totals.GrandTotal, totals.DueBy.ToUniversalTime(), instructions, "");
        string revision = InvoiceIssueOperation.ReviewRevision(biller, group, input with
        {
            DueBy = quote.DueBy
        },
            quote, snapshot);
        return new(request, profile, billee, snapshot, totals, quote with
        {
            ReviewRevision = revision
        });
    }

    private static InvoiceIssueInput Normalize(Guid biller, Guid group, InvoiceIssueInput input)
    {
        if (biller == Guid.Empty || group == Guid.Empty || input == null || input.BilleeId == Guid.Empty
            || input.Lines == null || input.Lines.Count is < 1 or > InvoiceDraftPreviewFlow.MaximumLines
            || input.Lines.Any(line => line == null || String.IsNullOrWhiteSpace(line.Subject)
                || line.Subject.Length > 250 || line.Description?.Length > 2000 || line.Quantity < 1 || line.UnitPriceCents < 0)
            || input.Terms?.Length > 2000 || input.PaymentInstructions?.Length > 2000)
            throw BadRequest("Provide a billee, supported billing fields and 1–100 valid lines.");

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

    private static ApplicationException BadRequest(string message) => new(InternalError.BadRequest, message);
    private sealed record InvoiceIssuePlan(IssueInvoiceRequest Request, Biller Biller, Billee Billee, Invoice Snapshot,
        InvoiceValidation.Totals Totals, InvoiceIssueQuote Quote);
}
