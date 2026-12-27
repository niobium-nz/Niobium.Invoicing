using Azure;
using Azure.Data.Tables;
using Niobium.Invoicing.Delivery;

namespace Niobium.Invoicing.Testing;

internal static class InvoiceDeliveryFixture
{
    internal const string Table = nameof(InvoiceNotificationDelivery);
    private const int SubmissionFailureVersion = 2;

    internal static async Task RequireUnclaimedAsync(TableClient table, string billerKey, string invoiceKey)
    {
        TableEntity? existing = await ReadAsync(table, billerKey, invoiceKey);
        if (existing != null)
            throw new InvalidOperationException("Generated invoice ID collides with existing delivery evidence; refusing to claim it.");
    }

    internal static async Task RemoveAsync(TableClient table, string billerKey, string invoiceKey,
        bool notificationAttempted, bool listenerIndexed, Func<Func<Task<bool>>, Task> waitForFacts, Func<Task> removeOwnedInvoice, Func<Task>? verifyRelease = null)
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

        await RemoveObservedAsync(table, billerKey, invoiceKey, receipt, expectedVersion: 1, removeOwnedInvoice, verifyRelease);
    }

    internal static async Task RemoveAfterMissingTemplateAsync(TableClient table, string billerKey, string invoiceKey,
        DateTimeOffset failedAt, Func<Func<Task<bool>>, Task> waitForFacts, Func<Task> removeOwnedInvoice, Func<Task>? verifyRelease = null)
    {
        TableEntity? evidence = null;
        await waitForFacts(async () =>
        {
            evidence = await ReadAsync(table, billerKey, invoiceKey);
            return HasExpectedMissingTemplate(evidence, failedAt);
        });
        if (!HasExpectedMissingTemplate(evidence, failedAt))
            throw new InvalidOperationException("The owned notification did not record the expected missing-template failure before cleanup.");

        await RemoveObservedAsync(table, billerKey, invoiceKey, evidence, SubmissionFailureVersion, removeOwnedInvoice, verifyRelease);
    }

    private static async Task RemoveObservedAsync(TableClient table, string billerKey, string invoiceKey,
        TableEntity? evidence, int expectedVersion, Func<Task> removeOwnedInvoice, Func<Task>? verifyRelease)
    {
        if (evidence != null && (evidence.PartitionKey != billerKey || evidence.RowKey != invoiceKey
            || evidence.GetInt32(nameof(InvoiceNotificationDelivery.Version)) != expectedVersion
            || evidence.ETag == ETag.All || String.IsNullOrWhiteSpace(evidence.ETag.ToString())))
            throw new InvalidOperationException("Refusing to remove delivery evidence without the owned invoice key and an observed version.");

        if (verifyRelease is not null) await verifyRelease();
        await removeOwnedInvoice();
        if (evidence != null)
        {
            if (verifyRelease is not null) await verifyRelease();
            await table.DeleteEntityAsync(billerKey, invoiceKey, evidence.ETag);
        }
        TableEntity? remaining = await ReadAsync(table, billerKey, invoiceKey);
        if (remaining != null)
            throw new InvalidOperationException("The owned invoice delivery projection must be absent after fixture cleanup.");
    }

    private static bool HasExpectedFacts(TableEntity? receipt)
        => receipt != null && receipt.GetDateTimeOffset(nameof(InvoiceNotificationDelivery.SubmittedAt)) != null
            && receipt.GetDateTimeOffset(nameof(InvoiceNotificationDelivery.DeliveredAt)) != null;

    private static bool HasExpectedMissingTemplate(TableEntity? evidence, DateTimeOffset failedAt)
        => evidence != null && evidence.GetInt32(nameof(InvoiceNotificationDelivery.Version)) == SubmissionFailureVersion
            && failedAt != default
            && evidence.GetInt32(nameof(InvoiceNotificationDelivery.SubmissionFailureCode)) == (int)InvoiceNotificationFailure.TemplateMissing
            && evidence.GetDateTimeOffset(nameof(InvoiceNotificationDelivery.SubmissionFailedAt)) == failedAt
            && !String.IsNullOrWhiteSpace(evidence.GetString(nameof(InvoiceNotificationDelivery.SubmissionID)))
            && !String.IsNullOrWhiteSpace(evidence.GetString(nameof(InvoiceNotificationDelivery.SubmissionFailureEventID)))
            && String.IsNullOrEmpty(evidence.GetString(nameof(InvoiceNotificationDelivery.ProviderMessageID)))
            && evidence.GetDateTimeOffset(nameof(InvoiceNotificationDelivery.SubmittedAt)) == null
            && evidence.GetDateTimeOffset(nameof(InvoiceNotificationDelivery.DeliveredAt)) == null;

    private static async Task<TableEntity?> ReadAsync(TableClient table, string billerKey, string invoiceKey)
    {
        try
        {
            NullableResponse<TableEntity> evidence = await table.GetEntityIfExistsAsync<TableEntity>(
                billerKey, invoiceKey,
                [
                    "PartitionKey", "RowKey", nameof(InvoiceNotificationDelivery.Version), nameof(InvoiceNotificationDelivery.SubmittedAt),
                    nameof(InvoiceNotificationDelivery.DeliveredAt), nameof(InvoiceNotificationDelivery.ProviderMessageID),
                    nameof(InvoiceNotificationDelivery.SubmissionID), nameof(InvoiceNotificationDelivery.SubmissionFailureEventID),
                    nameof(InvoiceNotificationDelivery.SubmissionFailedAt), nameof(InvoiceNotificationDelivery.SubmissionFailureCode),
                ]);
            return evidence.HasValue ? evidence.Value : null;
        }
        catch (RequestFailedException failure) when (failure.Status == 404 && failure.ErrorCode == "TableNotFound")
        {
            return null;
        }
    }
}
