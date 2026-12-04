namespace Niobium.Invoicing.Items;

/// <summary>A stored line in the biller-specific invoice partition.</summary>
internal sealed class BillerInvoiceItem
{
    [EntityKey(EntityKeyKind.PartitionKey)]
    public string InvoiceIdentity { get; private init; } = String.Empty;

    [EntityKey(EntityKeyKind.RowKey)]
    public long ID
    {
        get; private init;
    }

    [EntityKey(EntityKeyKind.Timestamp)]
    public DateTimeOffset? UpdatedAt
    {
        get; private init;
    }

    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get; private init;
    }

    public string Subject { get; private init; } = String.Empty;
    public string? Description
    {
        get; private init;
    }

    public string UnitPriceCurrency { get; private init; } = String.Empty;
    public long UnitPriceCents
    {
        get; private init;
    }

    public int Quantity
    {
        get; private init;
    }

    public string LineTotalCurrency { get; private init; } = String.Empty;
    public long LineTotalCents
    {
        get; private init;
    }

    internal static string BuildPartitionKey(Guid biller, long invoiceID)
        => $"{Invoice.BuildPartitionKey(biller)}_{Invoice.BuildRowKey(invoiceID)}";

    internal static BillerInvoiceItem ForInvoice(Invoice invoice, InvoiceItem line)
    {
        if (invoice.Created != line.Invoice)
            throw new ApplicationException(InternalError.Conflict, "The line does not describe the selected invoice.");

        return new()
        {
            InvoiceIdentity = BuildPartitionKey(invoice.Biller, invoice.GetID()),
            ID = line.ID,
            UpdatedAt = line.UpdatedAt,
            ETag = line.ETag,
            Subject = line.Subject,
            Description = line.Description,
            UnitPriceCurrency = line.UnitPriceCurrency,
            UnitPriceCents = line.UnitPriceCents,
            Quantity = line.Quantity,
            LineTotalCurrency = line.LineTotalCurrency,
            LineTotalCents = line.LineTotalCents
        };
    }

    internal InvoiceItem ReadLine(Invoice invoice)
    {
        if (InvoiceIdentity != BuildPartitionKey(invoice.Biller, invoice.GetID()))
            throw new ApplicationException(InternalError.Conflict, "The stored line belongs to a different invoice.");

        return new()
        {
            Invoice = invoice.Created,
            ID = ID,
            UpdatedAt = UpdatedAt,
            ETag = ETag,
            Subject = Subject,
            Description = Description,
            UnitPriceCurrency = UnitPriceCurrency,
            UnitPriceCents = UnitPriceCents,
            Quantity = Quantity,
            LineTotalCurrency = LineTotalCurrency,
            LineTotalCents = LineTotalCents
        };
    }
}
