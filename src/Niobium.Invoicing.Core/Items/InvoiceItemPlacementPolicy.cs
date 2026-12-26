namespace Niobium.Invoicing.Items;

internal enum InvoiceItemCreationIntent
{
    Ordinary,
    ReviewedOperation,
}

/// <summary>Policy for selecting new invoice line placement, independent of host or transport.</summary>
public sealed class InvoiceItemPlacementPolicy(Func<bool> useScopedForOrdinary)
{
    internal static InvoiceItemPlacementPolicy LegacyOrdinary { get; } = new(() => false);

    internal InvoiceItemLayout SelectNew(InvoiceItemCreationIntent intent)
        => intent switch
        {
            InvoiceItemCreationIntent.ReviewedOperation => InvoiceItemLayout.BillerScoped,
            InvoiceItemCreationIntent.Ordinary => useScopedForOrdinary()
                ? InvoiceItemLayout.BillerScoped : InvoiceItemLayout.Legacy,
            _ => throw new ArgumentOutOfRangeException(nameof(intent)),
        };
}
