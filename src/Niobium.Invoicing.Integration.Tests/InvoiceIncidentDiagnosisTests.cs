using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Niobium.Invoicing.Delivery;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Operations;
using Niobium.Notification;

namespace Niobium.Invoicing.Integration.Tests;

public sealed partial class StorageFlowTests
{
    private static InvoiceIncidentDiagnosis IncidentDiagnosis(IRepository<Invoice>? parentReader = null)
    {
        IServiceProvider services = host!.Services;
        return new(parentReader ?? services.GetRequiredService<IRepository<Invoice>>(),
            services.GetRequiredService<IRepository<InvoiceIssueOperation>>(),
            services.GetRequiredService<InvoiceItemStore>(),
            services.GetRequiredService<IRepository<InvoiceNotificationDelivery>>());
    }

    [TestMethod]
    public async Task Incident_exact_owned_operation_receipt_and_lines_are_verified_without_writes()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        InvoiceMcpIssueFlow flow = NewMcpIssueFlow(host!.Services, new IssueTestClock(Invoice.ParseID(fixture.InvoiceID)));
        InvoiceIssueInput input = new(fixture.BilleeID, [new("Private fixture line", null, 123, 1)]);
        InvoiceIssueQuote quoted = await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
        Guid operationId = Guid.NewGuid();
        InvoiceIssueReceipt issue = await flow.IssueAsync(fixture.BillerID, fixture.Tenant, fixture.BillerID,
            operationId, input, quoted.DueBy, quoted.ReviewRevision, default);
        Invoice parent = (await ReadMcpInvoiceAsync(fixture.BillerID, issue.InvoiceId))!;
        var repository = host.Services.GetRequiredService<IRepository<InvoiceIssueOperation>>();
        StorageKey key = InvoiceIssueOperation.Key(fixture.BillerID, operationId);
        InvoiceIssueOperation before = (await repository.RetrieveAsync(key.PartitionKey, key.RowKey))!;

        InvoiceIncidentDiagnosis diagnosis = IncidentDiagnosis();
        InvoiceIncidentReport report = await diagnosis.InspectAsync(new(fixture.BillerID, fixture.Tenant, null, operationId));
        Assert.AreEqual(IncidentObservation.Stable, report.Observation);
        Assert.AreEqual(InvoicePreparationStage.Ready, report.Preparation);
        Assert.AreEqual(IncidentOperationEvidence.Completed, report.Operation);
        Assert.AreEqual(IncidentLineEvidence.Verified, report.Lines);
        Assert.AreEqual(IncidentDeliveryEvidence.NotRequested, report.Delivery);
        Assert.AreEqual(IncidentNextAction.None, report.NextAction);
        Assert.AreEqual(report, await diagnosis.InspectAsync(new(fixture.BillerID, fixture.Tenant, issue.InvoiceId, null)));
        Assert.AreEqual(IncidentObservation.NotFoundOrOutOfScope,
            (await diagnosis.InspectAsync(new(fixture.BillerID, Guid.NewGuid(), null, operationId))).Observation);
        Assert.AreEqual(IncidentObservation.InvalidCheckpoint,
            (await diagnosis.InspectAsync(new(fixture.BillerID, fixture.Tenant, issue.InvoiceId - 1, operationId))).Observation);
        Assert.AreEqual(parent.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, issue.InvoiceId))!.ETag);
        Assert.AreEqual(before.ETag, (await repository.RetrieveAsync(key.PartitionKey, key.RowKey))!.ETag);
        Assert.IsEmpty(messages);
        string sanitized = System.Text.Json.JsonSerializer.Serialize(report);
        Assert.IsFalse(sanitized.Contains(fixture.BillerID.ToString("D"), StringComparison.Ordinal));
        Assert.IsFalse(sanitized.Contains(operationId.ToString("D"), StringComparison.Ordinal));
        Assert.IsFalse(sanitized.Contains("Private fixture line", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Incident_reserved_missing_parent_never_invents_an_invoice_or_completed_receipt()
    {
        IssueInvoiceRequest fixture = await IssueFixtureAsync();
        InvoiceMcpIssueFlow flow = NewMcpIssueFlow(host!.Services, new IssueTestClock(Invoice.ParseID(fixture.InvoiceID)));
        InvoiceIssueInput input = new(fixture.BilleeID, [new("Synthetic reservation", null, 100, 1)]);
        InvoiceIssueQuote quote = await flow.PreviewAsync(fixture.BillerID, fixture.Tenant, input, default);
        Guid operationId = Guid.NewGuid();
        InvoiceIssueOperation reserved = InvoiceIssueOperation.Begin(fixture.BillerID, fixture.Tenant,
            fixture.BillerID, operationId, fixture.InvoiceID, InvoiceIssueOperation.ContentRevision(input, quote.ReviewRevision), quote);
        var repo = host.Services.GetRequiredService<IRepository<InvoiceIssueOperation>>();
        await repo.CreateAsync([reserved], replaceIfExist: false);
        StorageKey key = InvoiceIssueOperation.Key(fixture.BillerID, operationId);
        InvoiceIssueOperation stored = (await repo.RetrieveAsync(key.PartitionKey, key.RowKey))!;

        InvoiceIncidentDiagnosis diagnosis = IncidentDiagnosis();
        InvoiceIncidentTarget target = new(fixture.BillerID, fixture.Tenant, null, operationId);
        InvoiceIncidentReport result = await diagnosis.InspectAsync(target);
        Assert.AreEqual(IncidentObservation.ReservedWithoutParent, result.Observation);
        Assert.AreEqual(IncidentNextAction.OriginalExactRequestRequired, result.NextAction);
        Assert.IsNull(await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID));
        Assert.AreEqual(stored.ETag, (await repo.RetrieveAsync(key.PartitionKey, key.RowKey))!.ETag);

        // An operation version changing during the missing-parent inspection
        // short-circuits before a second invoice read, just as before the refactor.
        Mock<IRepository<InvoiceIssueOperation>> racingOperation = new(MockBehavior.Strict);
        racingOperation.SetupSequence(r => r.RetrieveAsync(key.PartitionKey, key.RowKey,
            null, It.IsAny<CancellationToken>())).ReturnsAsync(stored).ReturnsAsync((InvoiceIssueOperation?)null);
        Mock<IRepository<Invoice>> absentParent = new(MockBehavior.Strict);
        absentParent.Setup(r => r.RetrieveAsync(Invoice.BuildPartitionKey(fixture.BillerID),
            Invoice.BuildRowKey(fixture.InvoiceID), null, It.IsAny<CancellationToken>())).ReturnsAsync((Invoice?)null);
        InvoiceIncidentDiagnosis racing = new(absentParent.Object, racingOperation.Object,
            host.Services.GetRequiredService<InvoiceItemStore>(),
            host.Services.GetRequiredService<IRepository<InvoiceNotificationDelivery>>());
        InvoiceIncidentReport changed = await racing.InspectAsync(target);
        Assert.AreEqual(IncidentObservation.ConcurrentChange, changed.Observation);
        Assert.AreEqual(IncidentNextAction.RecheckReadOnly, changed.NextAction);
        absentParent.Verify(r => r.RetrieveAsync(Invoice.BuildPartitionKey(fixture.BillerID),
            Invoice.BuildRowKey(fixture.InvoiceID), null, It.IsAny<CancellationToken>()), Times.Once);
        racingOperation.Verify(r => r.RetrieveAsync(key.PartitionKey, key.RowKey,
            null, It.IsAny<CancellationToken>()), Times.Exactly(2));

        // Deliberately malformed synthetic evidence: a receipt with no durable parent.
        await repo.UpdateAsync([stored.MarkCompleted()], preconditionCheck: true, mergeIfExists: false);
        result = await diagnosis.InspectAsync(target);
        Assert.AreEqual(IncidentObservation.CompletedParentMissing, result.Observation);
        Assert.AreEqual(IncidentNextAction.InvestigateIntegrity, result.NextAction);

        // A reserved row with invalid stored approved-quote JSON is an invalid
        // checkpoint, not evidence from which to submit the original request.
        TableClient table = tableService!.GetTableClient(prefix + nameof(InvoiceIssueOperation));
        TableEntity malformed = (await table.GetEntityAsync<TableEntity>(key.PartitionKey, key.RowKey)).Value;
        malformed["Completed"] = false;
        malformed["ReviewedQuote"] = "{";
        await table.UpdateEntityAsync(malformed, malformed.ETag, TableUpdateMode.Replace);
        result = await diagnosis.InspectAsync(target);
        Assert.AreEqual(IncidentObservation.InvalidCheckpoint, result.Observation);
        Assert.AreEqual(IncidentNextAction.InvestigateIntegrity, result.NextAction);
        Assert.IsNull(await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID));
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Incident_legacy_layout_does_not_read_a_shared_line_partition()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await host!.Services.GetRequiredService<IssueFlow>().RunAsync(fixture, null, default);
        Assert.AreEqual(InvoiceItemLayout.Legacy, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.GetItemLayout());
        Mock<IRepository<InvoiceItem>> legacy = new(MockBehavior.Strict);
        Mock<IRepository<BillerInvoiceItem>> scoped = new(MockBehavior.Strict);
        InvoiceIncidentDiagnosis diagnosis = new(host.Services.GetRequiredService<IRepository<Invoice>>(),
            host.Services.GetRequiredService<IRepository<InvoiceIssueOperation>>(), new(legacy.Object, scoped.Object),
            host.Services.GetRequiredService<IRepository<InvoiceNotificationDelivery>>());
        InvoiceIncidentReport result = await diagnosis.InspectAsync(new(fixture.BillerID, fixture.Tenant, fixture.InvoiceID, null));
        Assert.AreEqual(IncidentLineEvidence.SharedLegacyPartition, result.Lines);
        Assert.AreEqual(IncidentNextAction.InvestigateIntegrity, result.NextAction);
        legacy.VerifyNoOtherCalls();
        scoped.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(InvoicePreparationStage.Preparing, IncidentNextAction.HoldUntilWriterFenced)]
    [DataRow(InvoicePreparationStage.Retryable, IncidentNextAction.OriginalExactRequestRequired)]
    public async Task Incident_preparing_and_definitive_retryable_checkpoint_have_different_recovery_requirements(
        InvoicePreparationStage stage, IncidentNextAction action)
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => host!.Services.GetRequiredService<IssueFlow>().RunAsync(fixture, null, default));
        IRepository<Invoice> repository = host!.Services.GetRequiredService<IRepository<Invoice>>();
        Invoice row = (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!;
        row.SetPreparationStage(stage);
        row.IssuanceOperation = stage == InvoicePreparationStage.Preparing ? Guid.NewGuid().ToString("N") : null;
        await repository.UpdateAsync([row], preconditionCheck: true, mergeIfExists: false);
        Invoice stored = (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!;
        InvoiceIncidentReport result = await IncidentDiagnosis().InspectAsync(new(fixture.BillerID, fixture.Tenant, fixture.InvoiceID, null));
        Assert.AreEqual(IncidentObservation.Stable, result.Observation);
        Assert.AreEqual(stage, result.Preparation);
        Assert.AreEqual(action, result.NextAction);
        Assert.AreEqual(stored.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.ETag);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Incident_mismatched_line_and_changed_parent_are_never_a_recovery_receipt()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => host!.Services.GetRequiredService<IssueFlow>().RunAsync(fixture, null, default));
        Invoice parent = (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!;
        string partition = BillerInvoiceItem.BuildPartitionKey(fixture.BillerID, fixture.InvoiceID);
        TableClient table = tableService!.GetTableClient(prefix + nameof(BillerInvoiceItem));
        TableEntity line = (await table.QueryAsync<TableEntity>(e => e.PartitionKey == partition).ToArrayAsync()).Single();
        line["Subject"] = "Malformed synthetic different line";
        await table.UpdateEntityAsync(line, line.ETag, TableUpdateMode.Replace);
        InvoiceIncidentTarget target = new(fixture.BillerID, fixture.Tenant, fixture.InvoiceID, null);
        InvoiceIncidentReport mismatch = await IncidentDiagnosis().InspectAsync(target);
        Assert.AreEqual(IncidentLineEvidence.PartialOrMismatched, mismatch.Lines);
        Assert.AreEqual(IncidentNextAction.InvestigateIntegrity, mismatch.NextAction);

        Mock<IRepository<Invoice>> racing = new(MockBehavior.Strict);
        Invoice changed = InvoiceContent.Copy(parent);
        changed.ETag = parent.ETag + "-newer";
        racing.SetupSequence(r => r.RetrieveAsync(Invoice.BuildPartitionKey(fixture.BillerID), Invoice.BuildRowKey(fixture.InvoiceID),
            null, It.IsAny<CancellationToken>())).ReturnsAsync(parent).ReturnsAsync(changed);
        InvoiceIncidentReport conflict = await IncidentDiagnosis(racing.Object).InspectAsync(target);
        Assert.AreEqual(IncidentObservation.ConcurrentChange, conflict.Observation);
        Assert.AreEqual(IncidentNextAction.RecheckReadOnly, conflict.NextAction);
        Assert.AreEqual(IncidentLineEvidence.Unchecked, conflict.Lines);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task Incident_queue_acceptance_and_duplicate_provider_receipt_never_mean_duplicate_send()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => host!.Services.GetRequiredService<IssueFlow>().RunAsync(fixture, null, default));
        // Existing test host has a strictly in-memory broker, never real Service Bus or mail.
        await host!.Services.GetRequiredService<EmailFlow>().RunAsync(fixture.BillerID, fixture.InvoiceID, default);
        Assert.HasCount(1, messages);
        Invoice parent = (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!;
        InvoiceIncidentTarget target = new(fixture.BillerID, fixture.Tenant, fixture.InvoiceID, null);
        InvoiceIncidentDiagnosis diagnosis = IncidentDiagnosis();
        InvoiceIncidentReport queued = await diagnosis.InspectAsync(target);
        Assert.AreEqual(IncidentDeliveryEvidence.QueueAcceptedWithoutReceipt, queued.Delivery);
        Assert.AreEqual(IncidentNextAction.NotificationOwnerReview, queued.NextAction);

        InvoiceNotificationDeliveryFlow delivery = host.Services.GetRequiredService<InvoiceNotificationDeliveryFlow>();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        NotificationDeliveryEvent submitted = Receipt(fixture, NotificationDeliveryKind.Submitted, "submitted", now);
        await delivery.RunAsync(submitted);
        await delivery.RunAsync(submitted);
        Assert.AreEqual(IncidentDeliveryEvidence.SubmittedNotDelivered, (await diagnosis.InspectAsync(target)).Delivery);
        NotificationDeliveryEvent delivered = Receipt(fixture, NotificationDeliveryKind.Delivered, "delivered", now.AddSeconds(1));
        await delivery.RunAsync(delivered);
        await delivery.RunAsync(delivered);
        InvoiceIncidentReport confirmed = await diagnosis.InspectAsync(target);
        Assert.AreEqual(IncidentDeliveryEvidence.ConfirmedDelivered, confirmed.Delivery);
        Assert.AreEqual(IncidentNextAction.None, confirmed.NextAction);
        Assert.AreEqual(parent.ETag, (await ReadMcpInvoiceAsync(fixture.BillerID, fixture.InvoiceID))!.ETag);
        Assert.HasCount(1, messages, "Diagnosis and receipt redelivery must not enqueue any notification.");
    }

    [TestMethod]
    public async Task Incident_known_submission_failure_belongs_to_notification_owner_not_a_blind_resend()
    {
        IssueInvoiceRequest fixture = await NewRequest();
        await RunWithOrdinaryPlacement(InvoiceItemLayout.BillerScoped, () => host!.Services.GetRequiredService<IssueFlow>().RunAsync(fixture, null, default));
        var domains = host!.Services.GetRequiredService<IDomainRepository<InvoiceDomain, Invoice>>();
        InvoiceDomain owner = await domains.GetAsync(Invoice.BuildPartitionKey(fixture.BillerID), Invoice.BuildRowKey(fixture.InvoiceID), forceLoad: true);
        await owner.FreezeAsync(fixture.InvoiceItems.ToArray(), "synthetic-integration-salt", default);
        InvoiceIncidentTarget target = new(fixture.BillerID, fixture.Tenant, fixture.InvoiceID, null);
        InvoiceIncidentDiagnosis diagnosis = IncidentDiagnosis();
        Assert.AreEqual(IncidentDeliveryEvidence.RequestedWithoutReceipt, (await diagnosis.InspectAsync(target)).Delivery);
        await host.Services.GetRequiredService<InvoiceNotificationDeliveryFlow>().RunAsync(
            FailureEvent(fixture, NotificationSubmissionFailureKind.ProviderRejected, DateTimeOffset.UtcNow));
        InvoiceIncidentReport result = await diagnosis.InspectAsync(target);
        Assert.AreEqual(IncidentDeliveryEvidence.DefiniteSubmissionFailure, result.Delivery);
        Assert.AreEqual(IncidentNextAction.NotificationOwnerReview, result.NextAction);
        Assert.IsEmpty(messages);
    }
}

