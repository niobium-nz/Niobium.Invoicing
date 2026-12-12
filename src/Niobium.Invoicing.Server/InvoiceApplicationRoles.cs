using Azure;
using Azure.Data.Tables;
using Niobium.Database.StorageTable;

namespace Niobium.Invoicing.Server;

/// <summary>Reads assigned roles for one mapped Invoicing business identity.</summary>
public interface IInvoiceApplicationRoles
{
    Task<IReadOnlyList<string>> ForBillerAsync(Guid group, Guid biller, CancellationToken cancellationToken);
}

/// <summary>Read-only projection of Platform.Identity 5.0.0's private Role row. No table or permission writes.</summary>
public sealed class InvoiceApplicationRoles(IAzureTableClientFactory factory) : IInvoiceApplicationRoles
{
    public async Task<IReadOnlyList<string>> ForBillerAsync(Guid group, Guid biller, CancellationToken cancellationToken)
    {
        const string table = "Role";
        string partition = group.ToString("D");
        TableServiceClient service = await factory.CreateClientAsync([DatabasePermissions.Query], table, partition, cancellationToken);
        NullableResponse<TableEntity> row = await service.GetTableClient(table).GetEntityIfExistsAsync<TableEntity>(
            partition, biller.ToString("D"), select: ["Roles"], cancellationToken: cancellationToken);
        return row.HasValue && row.Value?.GetString("Roles") is string roles
            ? roles.Split(',', StringSplitOptions.RemoveEmptyEntries)
            : [];
    }
}
