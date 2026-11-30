using Azure;
using Azure.Data.Tables;

namespace Niobium.Invoicing.Testing;

internal static class InvoiceDeliveryFixture
{
    internal const string Table = "InvoiceNotificationDelivery";

    internal static async Task RequireUnclaimedAsync(TableClient table, string billerKey, string invoiceKey)
    {
        TableEntity? existing = await ReadAsync(table, billerKey, invoiceKey);
        if (existing != null)
            throw new InvalidOperationException("Generated invoice ID collides with existing delivery evidence; refusing to claim it.");
    }

    internal static async Task RemoveAsync(TableClient table, string billerKey, string invoiceKey,
        bool notificationAttempted, bool listenerIndexed, Func<Func<Task<bool>>, Task> waitForFacts, Func<Task> removeOwnedInvoice)
    {
        TableEntity? receipt = await ReadAsync(table, billerKey, invoiceKey);
        if (notificationAttempted && (listenerIndexed || receipt != null))
        {
            await waitForFacts(async () =>
            {
                receipt = await ReadAsync(table, billerKey, invoiceKey);
                return HasExpectedFacts(receipt);
            });
            if (!HasExpectedFacts(receipt))
                throw new InvalidOperationException("The owned notification did not record both expected provider facts before cleanup.");
        }
        if (receipt != null && (receipt.PartitionKey != billerKey || receipt.RowKey != invoiceKey
            || receipt.GetInt32("Version") != 1 || receipt.ETag == ETag.All || String.IsNullOrWhiteSpace(receipt.ETag.ToString())))
            throw new InvalidOperationException("Refusing to remove delivery evidence without the owned invoice key and an observed version.");

        await removeOwnedInvoice();
        if (receipt != null)
            await table.DeleteEntityAsync(billerKey, invoiceKey, receipt.ETag);
        TableEntity? remaining = await ReadAsync(table, billerKey, invoiceKey);
        if (remaining != null)
            throw new InvalidOperationException("The owned invoice delivery projection must be absent after fixture cleanup.");
    }

    private static bool HasExpectedFacts(TableEntity? receipt)
        => receipt != null && receipt.GetDateTimeOffset("SubmittedAt") != null && receipt.GetDateTimeOffset("DeliveredAt") != null;

    private static async Task<TableEntity?> ReadAsync(TableClient table, string billerKey, string invoiceKey)
    {
        try
        {
            NullableResponse<TableEntity> evidence = await table.GetEntityIfExistsAsync<TableEntity>(
                billerKey, invoiceKey, ["PartitionKey", "RowKey", "Version", "SubmittedAt", "DeliveredAt"]);
            return evidence.HasValue ? evidence.Value : null;
        }
        catch (RequestFailedException failure) when (failure.Status == 404 && failure.ErrorCode == "TableNotFound")
        {
            return null;
        }
    }
}
