namespace Niobium.Invoicing.Domains;

/// <summary>
/// Formats stored line values for HTML and notification templates.
/// </summary>
internal static class InvoiceItemExtensions
{
    /// <summary>
    /// Formats stored subject, description, unit price, quantity and line total.
    /// </summary>
    /// <param name="invoiceItem">Line whose stored values are formatted.</param>
    /// <param name="exactAmounts">Use exact-cent formatting for this display.</param>
    /// <returns>The line template-key dictionary.</returns>
    /// <remarks>
    /// Uses stored LineTotalCents rather than recalculating it; unsupported display currencies can fail.
    /// </remarks>
    public static IReadOnlyDictionary<string, string> BuildTemplateParameters(this InvoiceItem invoiceItem, bool exactAmounts = true)
    {
        return new Dictionary<string, string>
        {
            { nameof(invoiceItem.Subject).ToSnakeCaseUpper(), invoiceItem.Subject },
            { nameof(invoiceItem.Description).ToSnakeCaseUpper(), invoiceItem.Description ?? string.Empty },
            { "UNIT_PRICE", InvoiceContent.DisplayAmount(invoiceItem.UnitPriceCents, invoiceItem.UnitPriceCurrency, exactAmounts) },
            { nameof(invoiceItem.Quantity).ToSnakeCaseUpper(), invoiceItem.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            { "LINE_TOTAL", InvoiceContent.DisplayAmount(invoiceItem.LineTotalCents, invoiceItem.LineTotalCurrency, exactAmounts) },
        };
    }
}
