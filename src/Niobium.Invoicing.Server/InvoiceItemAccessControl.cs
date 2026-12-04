using System.Globalization;
using System.Security.Claims;
using Niobium.Invoicing.Items;
using Niobium.Platform;

namespace Niobium.Invoicing.Server;

internal sealed class InvoiceItemAccessControl(Lazy<IRepository<Invoice>> invoices) : IResourceControl
{
    public bool Grantable(ResourceType type, string resource) =>
        type == ResourceType.AzureStorageTable
        && (resource.Equals(nameof(InvoiceItem), StringComparison.OrdinalIgnoreCase) || IsScoped(resource));

    public async Task<StorageControl?> GrantAsync(ClaimsPrincipal principal, ResourceType type, string resource,
        string? partition, string? row, CancellationToken cancellationToken = default)
    {
        if (!Grantable(type, resource))
            return null;

        bool scoped = IsScoped(resource);
        bool hasBiller = principal.TryGetClaim<Guid>(ClaimTypes.Sid, out Guid biller) && biller != Guid.Empty;
        bool hasInvoice = long.TryParse(partition, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id)
            && partition == Invoice.BuildRowKey(id);
        if (!hasBiller || !hasInvoice)
        {
            if (scoped)
                throw Denied();
            return null;
        }

        Guid group = Guid.Empty;
        if (scoped && (!principal.TryGetClaim<Guid>(ClaimTypes.GroupSid, out group) || group == Guid.Empty))
            throw Denied();

        Invoice? invoice = await invoices.Value.RetrieveAsync(Invoice.BuildPartitionKey(biller), partition!,
            cancellationToken: cancellationToken);
        if (invoice == null)
        {
            if (scoped)
                throw Denied();
            return null;
        }

        InvoiceItemLayout layout;
        try { layout = invoice.GetItemLayout(); }
        catch (InvalidOperationException) { throw Denied(); }

        if (scoped)
        {
            if (layout != InvoiceItemLayout.BillerScoped || invoice.Biller != biller || invoice.Tenant != group)
                throw Denied();
            return Query(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(invoice.Biller, invoice.GetID()));
        }

        if (layout != InvoiceItemLayout.Legacy)
            throw Denied();
        return Query(nameof(InvoiceItem), partition!);
    }

    private static bool IsScoped(string resource) => resource.Equals(nameof(BillerInvoiceItem), StringComparison.OrdinalIgnoreCase);

    private static StorageControl Query(string table, string partition) => new((int)DatabasePermissions.Query, table)
    {
        StartPartitionKey = partition,
        EndPartitionKey = partition
    };

    private static ApplicationException Denied() => new(InternalError.Forbidden, "The requested invoice item layout is unavailable.");
}
