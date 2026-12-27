using Niobium.Finance;

namespace Niobium.Invoicing;

/// <summary>
/// Input for issuing or reissuing an invoice; transport-specific checks are applied by its caller.
/// </summary>
public class IssueInvoiceRequest
{
    /// <summary>
    /// Optional explanation retained when invoice content changes. Omitted reasons
    /// retain compatibility and record the domain operation's description instead.
    /// </summary>
    public string? ChangeReason
    {
        get; set;
    }

    /// <summary>
    /// Consumer-supplied reverse Unix millisecond identifier; HTTP issuance checks its decoded issue time
    /// against a 30-minute age limit.
    /// </summary>
    public long InvoiceID
    {
        get; set;
    }

    /// <summary>
    /// Invoicing management group; HTTP issuance requires equality with the GroupSid claim.
    /// </summary>
    public required Guid Tenant
    {
        get; set;
    }

    /// <summary>
    /// Issuing business; HTTP issuance requires equality with the Sid claim.
    /// </summary>
    public required Guid BillerID
    {
        get; set;
    }

    /// <summary>
    /// Billee row identifier used when no embedded billee is supplied.
    /// </summary>
    public required Guid BilleeID
    {
        get; set;
    }

    /// <summary>
    /// Optional payment particulars. Null inherits the snapshot default. A blank override clears it.
    /// </summary>
    public string? Particulars
    {
        get; set;
    }

    /// <summary>
    /// Optional payment reference. Null inherits the snapshot default. A blank override clears it.
    /// </summary>
    public string? Reference
    {
        get; set;
    }

    /// <summary>
    /// Numeric InvoiceCycle used for billing-period display, not scheduling.
    /// </summary>
    public int InvoiceCycle
    {
        get; set;
    }

    /// <summary>
    /// Optional billing-period start instant copied to the invoice.
    /// </summary>
    public DateTimeOffset? BillingPeriodStartDay
    {
        get; set;
    }

    /// <summary>
    /// Optional custom-range end instant copied to the invoice.
    /// </summary>
    public DateTimeOffset? BillingPeriodEndDay
    {
        get; set;
    }

    /// <summary>
    /// Requested due instant. Null preserves the stored due date or uses the seven-day default.
    /// Core rejects a supplied date before issue.
    /// </summary>
    public DateTimeOffset? DueBy
    {
        get; set;
    }

    /// <summary>
    /// Optional invoice terms trimmed on update.
    /// </summary>
    public string? Terms
    {
        get; set;
    }

    /// <summary>
    /// Optional payment instructions. Null inherits the snapshot default. A blank override clears it.
    /// </summary>
    public string? PaymentInstructions
    {
        get; set;
    }

    /// <summary>
    /// Replacement lines. Each parent identifier must match InvoiceID and each line ID must be unique.
    /// </summary>
    public required List<InvoiceItem> InvoiceItems
    {
        get; set;
    }

    /// <summary>
    /// Reported settlement. Zero is currency-neutral. Nonzero amounts must use the invoice currency.
    /// </summary>
    public Amount Settled { get; set; } = Amount.Zero;

    /// <summary>
    /// Whether IssueFlow should enqueue notification after persistence; the HTTP endpoint always resets
    /// this to false.
    /// </summary>
    public bool NotifyBillee
    {
        get; set;
    }
}
