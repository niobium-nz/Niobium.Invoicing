using Moq;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Drafts;

namespace Niobium.Invoicing.Core.Tests.Drafts;

[TestClass]
public sealed class InvoiceIssueOperationDomainTests
{
    [TestMethod]
    public async Task Reservation_returns_the_current_conditional_winner_and_refuses_different_content()
    {
        Scenario f = new();
        InvoiceIssueOperation winner = f.Operation(f.Id - 1);
        f.MockCheckpointReads(winner);
        f.Operations.Setup(repository => repository.CreateAsync(It.IsAny<IEnumerable<InvoiceIssueOperation>>(),
            false, null, It.IsAny<CancellationToken>())).ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.AlreadyExists, RepositoryWriteOutcome.NotCommitted));
        f.MockParent(winner.InvoiceId, null);

        InvoiceIssueDecision decision = await f.Domain.ReserveAsync(f.Intent, f.Id, f.Review, default);
        Assert.AreEqual(InvoiceIssueStep.Prepare, decision.Step);
        Assert.AreEqual(winner.InvoiceId, decision.InvoiceId);
        Assert.AreSame(winner, decision.Allocation);
        var changed = f.Intent with { InputRevision = "different input" };
        ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(() => f.Domain.ResolveAsync(changed, default));
        Assert.AreEqual(InternalError.Conflict, rejected.ErrorCode);
        Assert.AreEqual(InvoiceApplicationOutcome.OperationIdInUse, InvoiceApplicationFailure.Classify(rejected));
        f.Invoices.Verify(repository => repository.RetrieveAsync(Invoice.BuildPartitionKey(f.Intent.Biller), Invoice.BuildRowKey(winner.InvoiceId),
            null, It.IsAny<CancellationToken>()), Times.Once);
        f.Invoices.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Occupied_slot_loses_compare_and_swap_then_uses_only_the_newer_winner()
    {
        Scenario f = new();
        InvoiceIssueOperation reservation = f.Operation(f.Id);
        InvoiceIssueOperation winner = f.Operation(f.Id - 2);
        StorageKey key = InvoiceIssueOperation.Key(f.Intent.Biller, f.Intent.OperationId);
        f.Operations.SetupSequence(repository => repository.RetrieveAsync(key.PartitionKey, key.RowKey, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(reservation).ReturnsAsync(winner);
        f.MockParent(f.Id, f.Parent(f.Id, Guid.NewGuid()));
        f.MockParent(winner.InvoiceId, null);
        f.Operations.Setup(repository => repository.UpdateAsync(It.IsAny<IEnumerable<InvoiceIssueOperation>>(),
            true, false, It.IsAny<CancellationToken>())).Callback<IEnumerable<InvoiceIssueOperation>, bool, bool, CancellationToken>(
            (values, _, _, _) =>
            {
                InvoiceIssueOperation next = values.Single();
                Assert.AreEqual(f.Id - 1, next.InvoiceId);
                Assert.AreEqual(1, next.Attempt);
                Assert.AreEqual(reservation.ETag, next.ETag);
            }).ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.StaleVersion, RepositoryWriteOutcome.NotCommitted));

        InvoiceIssueDecision result = await f.Domain.ResolveAsync(f.Intent, default);
        Assert.AreEqual(InvoiceIssueStep.Prepare, result.Step);
        Assert.AreEqual(winner.InvoiceId, result.InvoiceId);
        Assert.AreSame(winner, result.Allocation);
    }

    [TestMethod]
    public async Task A_conflicted_preparation_cannot_complete_or_advance_without_persisted_parent_evidence()
    {
        Scenario f = new();
        InvoiceIssueOperation allocation = f.Operation(f.Id);
        f.MockParent(f.Id, null);
        ApplicationException original = new(InternalError.Conflict, "Preparation still in progress");
        ApplicationException result = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            f.Domain.AfterPreparationAsync(f.Intent, allocation, original, default));
        Assert.AreEqual(409, result.ErrorCode);
        Assert.AreSame(original, result);
        f.Operations.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Conditional_completion_cannot_acknowledge_a_different_allocation()
    {
        Scenario f = new();
        InvoiceIssueOperation allocation = f.Operation(f.Id);
        f.MockCheckpointReads(f.Operation(f.Id - 1).MarkCompleted());
        f.Operations.Setup(repository => repository.UpdateAsync(It.IsAny<IEnumerable<InvoiceIssueOperation>>(),
            true, false, It.IsAny<CancellationToken>())).ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.StaleVersion, RepositoryWriteOutcome.NotCommitted));

        ApplicationException conflict = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            f.Domain.AfterPreparationAsync(f.Intent, allocation, null, default));
        Assert.AreEqual(InternalError.Conflict, conflict.ErrorCode);
        Assert.AreEqual(InvoiceApplicationOutcome.RetryOriginalOperation, InvoiceApplicationFailure.Classify(conflict));
        f.Invoices.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Matching_marker_on_a_legacy_parent_cannot_be_completed_or_reallocated()
    {
        Scenario f = new();
        InvoiceIssueOperation original = f.Operation(f.Id);
        f.MockCheckpointReads(original);
        Invoice legacy = f.Parent(f.Id, f.Intent.OperationId);
        legacy.SetPreparationStage(InvoicePreparationStage.Ready);
        f.MockParent(f.Id, legacy);
        ApplicationException denied = await Assert.ThrowsExactlyAsync<ApplicationException>(() => f.Domain.ResolveAsync(f.Intent, default));
        Assert.AreEqual(InternalError.Conflict, denied.ErrorCode);
        Assert.AreEqual(InvoiceApplicationOutcome.UncertainOperation, InvoiceApplicationFailure.Classify(denied));
        f.Operations.Verify(r => r.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Once);
        f.Operations.VerifyNoOtherCalls();
    }

    [TestMethod]
    public void A_changed_review_has_a_specific_outcome_before_allocation()
    {
        Scenario f = new();
        InvoiceIssueQuote changed = f.Review with { ReviewRevision = "v1:" + new string('B', 64) };
        ApplicationException failure = Assert.ThrowsExactly<ApplicationException>(() =>
            InvoiceIssueOperationDomain.RequireReviewedQuote(f.Intent, changed));
        Assert.AreEqual(InternalError.Conflict, failure.ErrorCode);
        Assert.AreEqual(InvoiceApplicationOutcome.StaleReview, InvoiceApplicationFailure.Classify(failure));
        Assert.IsNull(failure.Reference);
        f.Operations.VerifyNoOtherCalls();
        f.Invoices.VerifyNoOtherCalls();
    }

    private sealed class Scenario
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
        private readonly IssuanceScenario fixtures = new();
        internal long Id => Invoice.ParseID(Now);
        internal Mock<IRepository<InvoiceIssueOperation>> Operations { get; } = new(MockBehavior.Strict);
        internal Mock<IRepository<Invoice>> Invoices { get; } = new(MockBehavior.Strict);
        internal InvoiceIssueIntent Intent { get; }
        internal InvoiceIssueQuote Review { get; }
        internal InvoiceIssueOperationDomain Domain { get; }

        internal Scenario()
        {
            Guid biller = fixtures.Request.BillerID;
            string quoteRevision = "v1:" + new string('A', 64);
            Intent = new(biller, fixtures.Request.Tenant, biller, Guid.NewGuid(), "input", quoteRevision);
            Review = new(fixtures.Request.BilleeID, fixtures.Billee.Name, "NZD", 100, 15, 115, Now.AddDays(7),
                null, quoteRevision);
            Mock<TimeProvider> clock = new();
            clock.Setup(c => c.GetUtcNow()).Returns(Now);
            Domain = new(Operations.Object, Invoices.Object, clock.Object);
        }

        internal InvoiceIssueOperation Operation(long id)
        {
            InvoiceIssueOperation operation = InvoiceIssueOperation.Begin(Intent.Biller, Intent.Group, Intent.Actor,
                Intent.OperationId, id, Intent.InputRevision, Review);
            typeof(InvoiceIssueOperation).GetProperty(nameof(InvoiceIssueOperation.ETag))!.SetValue(operation, "synthetic-etag");
            return operation;
        }

        internal Invoice Parent(long id, Guid operation)
        {
            Invoice parent = Invoice.BuildNew(id, fixtures.Biller, fixtures.Billee);
            parent.ClaimMcpOperation(operation);
            return parent;
        }

        internal void MockCheckpointReads(InvoiceIssueOperation operation)
        {
            StorageKey key = InvoiceIssueOperation.Key(Intent.Biller, Intent.OperationId);
            Operations.Setup(repository => repository.RetrieveAsync(key.PartitionKey, key.RowKey, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(operation);
        }

        internal void MockParent(long id, Invoice? invoice)
            => Invoices.Setup(repository => repository.RetrieveAsync(Invoice.BuildPartitionKey(Intent.Biller), Invoice.BuildRowKey(id),
                null, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);
    }
}
