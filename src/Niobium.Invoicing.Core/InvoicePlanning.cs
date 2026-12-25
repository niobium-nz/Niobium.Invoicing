using Niobium.Profile;

namespace Niobium.Invoicing;

internal sealed record InvoiceCommercialPlan(IssueInvoiceRequest Request, Invoice Snapshot,
    InvoiceValidation.Totals Totals);

/// <summary>Commercial planning and party lookup shared by draft estimates and reviewed issuance.</summary>
internal static class InvoicePlanning
{
    internal const int MaximumLines = 100;

    // Reads only. Each caller retains its own actor, registration and disabled-party policy.
    internal static async Task<(Biller? Biller, Billee? Billee)> ReadPartiesAsync(IProfileService<Biller> profiles,
        IRepository<Billee> billees, Guid biller, Guid group, Guid billee, CancellationToken cancellationToken)
    {
        Biller? profile = await profiles.RetrieveAsync(group, biller, cancellationToken: cancellationToken);
        if (profile == null)
            return (null, null);
        Billee? recipient = await billees.RetrieveAsync(Billee.BuildPartitionKey(biller),
            Billee.BuildRowKey(billee), cancellationToken: cancellationToken);
        return (profile, recipient);
    }

    // No repository, operation allocation, rendering or notifications. Caller supplies its ordered
    // line identifiers so old operation codecs and durable retries retain their exact layout.
    internal static InvoiceCommercialPlan Build(long invoiceId, Guid biller, Guid group, InvoiceIssueInput input,
        Biller profile, Billee billee, Func<int, long> lineId)
    {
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
                ID = lineId(index),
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
        return new(request, snapshot, totals);
    }

    // Reviewed issuance requires complete, normalized commercial lines; draft estimates
    // deliberately pass through their separately validated incomplete-input representation.
    internal static InvoiceIssueInput NormalizeReviewed(Guid biller, Guid group, InvoiceIssueInput input)
    {
        if (biller == Guid.Empty || group == Guid.Empty || input == null || input.BilleeId == Guid.Empty
            || input.Lines == null || input.Lines.Count is < 1 or > MaximumLines
            || input.Lines.Any(line => line == null || String.IsNullOrWhiteSpace(line.Subject)
                || line.Subject.Length > 250 || line.Description?.Length > 2000 || line.Quantity < 1 || line.UnitPriceCents < 0)
            || input.Terms?.Length > 2000 || input.PaymentInstructions?.Length > 2000)
            throw new ApplicationException(InternalError.BadRequest, "Provide a billee, supported billing fields and 1–100 valid lines.");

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
}
