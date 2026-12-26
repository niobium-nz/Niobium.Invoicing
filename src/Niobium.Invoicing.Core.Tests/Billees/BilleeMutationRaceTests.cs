using System.Reflection;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Core.Tests.Billees;

[TestClass]
public sealed class BilleeMutationRaceTests
{
    private const string OriginalVersion = "profile-etag-0";
    private const string OriginalName = "Synthetic billee";
    private const string RevisedName = "Revised synthetic billee";
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Update_and_disable_on_the_same_observed_version_have_one_winner(bool disableWins)
    {
        Fixture fixture = new();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        MutationGate updateGate = new();
        MutationGate disableGate = new();

        Task<BilleeMutationReceipt> edit = fixture.WithGateAsync(updateGate, () => fixture.UpdateAsync(OriginalVersion, deadline.Token));
        Task<BilleeMutationReceipt> disable = fixture.WithGateAsync(disableGate, () => fixture.DisableAsync(deadline.Token));
        try
        {
            // Both have already selected the original profile version. Neither can reach storage first by timing alone.
            await Task.WhenAll(updateGate.Arrived.Task, disableGate.Arrived.Task).WaitAsync(deadline.Token);
            Assert.AreEqual(OriginalVersion, fixture.Profile.ETag);
            Assert.IsNull(fixture.Marker);

            MutationGate first = disableWins ? disableGate : updateGate;
            MutationGate second = disableWins ? updateGate : disableGate;
            Task<BilleeMutationReceipt> winner = disableWins ? disable : edit;
            Task<BilleeMutationReceipt> loser = disableWins ? edit : disable;
            first.Release.TrySetResult();
            BilleeMutationReceipt receipt = await winner.WaitAsync(deadline.Token);
            second.Release.TrySetResult();
            ApplicationException stale = await Assert.ThrowsExactlyAsync<ApplicationException>(() => loser.WaitAsync(deadline.Token));
            Assert.AreEqual(409, stale.ErrorCode);
            Assert.AreEqual(fixture.BilleeId, receipt.BilleeId);
            Assert.AreEqual(1, fixture.ProfileWrites, "Only one operation may commit against the observed profile version.");
            Assert.AreNotEqual(OriginalVersion, fixture.Profile.ETag);

            if (disableWins)
            {
                Assert.AreEqual(OriginalName, fixture.Profile.Name);
                Assert.AreEqual(Now, receipt.DisabledAt);
                Assert.AreEqual(Now, fixture.Profile.DisabledAt);
                Assert.IsNotNull(fixture.Marker);
                Assert.AreEqual(Now, fixture.Marker.DisabledAt);
                Assert.AreEqual(OriginalVersion, fixture.Marker.BilleeVersion);
                Assert.AreEqual(1, fixture.MarkerWrites);
            }
            else
            {
                Assert.AreEqual(RevisedName, fixture.Profile.Name);
                Assert.IsNull(receipt.DisabledAt);
                Assert.IsNull(fixture.Profile.DisabledAt);
                Assert.IsNull(fixture.Marker, "The losing disable must not leave a permanent private marker.");
                Assert.AreEqual(0, fixture.MarkerWrites);
            }
        }
        finally
        {
            updateGate.Release.TrySetResult();
            disableGate.Release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(Interruption.ProfileAcknowledgement, false)]
    [DataRow(Interruption.BeforeMarker, false)]
    [DataRow(Interruption.MarkerAcknowledgement, true)]
    public async Task Interrupted_disable_is_fail_closed_and_the_exact_retry_finishes_without_rewriting_the_profile(
        Interruption interrupted, bool markerWasCommitted)
    {
        Fixture fixture = new(interrupted);
        RepositoryFailureException failed = await Assert.ThrowsExactlyAsync<RepositoryFailureException>(() => fixture.DisableAsync());
        Assert.AreEqual(RepositoryFailureKind.Unavailable, failed.Kind);
        Assert.AreEqual(Now, fixture.Profile.DisabledAt, "The public CAS must already have committed.");
        Assert.AreEqual(1, fixture.ProfileWrites);
        Assert.AreEqual(markerWasCommitted, fixture.Marker != null);
        string afterCas = fixture.Profile.ETag!;
        fixture.AdvanceClock(TimeSpan.FromMinutes(5));

        // A newer version cannot be used to edit around a pending or completed disable.
        ApplicationException stale = await Assert.ThrowsExactlyAsync<ApplicationException>(() => fixture.UpdateAsync(afterCas));
        Assert.AreEqual(409, stale.ErrorCode);
        Assert.AreEqual(OriginalName, fixture.Profile.Name);
        Assert.AreEqual(Now, (await fixture.ReadAsync()).DisabledAt);
        if (!markerWasCommitted)
        {
            ApplicationException unrelated = await Assert.ThrowsExactlyAsync<ApplicationException>(
                () => fixture.DisableWithVersionAsync("unrelated-etag"));
            Assert.AreEqual(409, unrelated.ErrorCode);
            Assert.IsNull(fixture.Marker, "A guessed version must not complete an interrupted disablement.");
        }

        BilleeMutationReceipt recovered = await fixture.DisableAsync();
        Assert.IsNotNull(fixture.Marker);
        Assert.AreEqual(fixture.Biller, fixture.Marker.Biller);
        Assert.AreEqual(fixture.BilleeId, fixture.Marker.BilleeId);
        Assert.AreEqual(fixture.Tenant, fixture.Marker.ManagementGroup);
        Assert.AreEqual(fixture.Biller, fixture.Marker.Actor);
        Assert.AreEqual(OriginalVersion, fixture.Marker.BilleeVersion);
        Assert.AreEqual(Now, fixture.Marker.DisabledAt);
        Assert.AreEqual(fixture.BilleeId, recovered.BilleeId);
        Assert.AreEqual(Now, recovered.DisabledAt);
        Assert.AreEqual(recovered, await fixture.DisableAsync());
        Assert.AreEqual(1, fixture.ProfileWrites, "Recovery must resume the marker step, not overwrite the profile.");
        Assert.AreEqual(1, fixture.MarkerWrites);
        Assert.AreEqual(afterCas, fixture.Profile.ETag);
    }

    [TestMethod]
    public async Task Legacy_replacement_between_an_interruption_and_retry_requires_a_new_version_before_disabling()
    {
        Fixture fixture = new(Interruption.BeforeMarker);
        _ = await Assert.ThrowsExactlyAsync<RepositoryFailureException>(() => fixture.DisableAsync());
        Assert.IsNull(fixture.Marker);
        // A legacy full-row writer is outside the service's profile protocol. Its new version is
        // independent and the caller never received an acknowledged private stop for the old one.
        fixture.Profile.DisabledAt = null;
        fixture.Profile.DisableRequestVersion = null;
        fixture.Profile.DirectoryActor = null;
        fixture.Profile.ETag = "legacy-replacement-etag";
        BilleeRecord replacement = await fixture.ReadAsync();
        Assert.IsNull(replacement.DisabledAt);
        ApplicationException old = await Assert.ThrowsExactlyAsync<ApplicationException>(() => fixture.DisableAsync());
        Assert.AreEqual(409, old.ErrorCode);
        Assert.IsNull(fixture.Marker);

        BilleeMutationReceipt verified = await fixture.DisableWithVersionAsync(replacement.Version);
        Assert.AreEqual(replacement.Version, verified.Version);
        Assert.AreEqual(verified.DisabledAt, fixture.Marker?.DisabledAt);
        Assert.AreEqual(1, fixture.MarkerWrites);
    }

    public enum Interruption
    {
        None,
        ProfileAcknowledgement,
        BeforeMarker,
        MarkerAcknowledgement,
    }

    private sealed class MutationGate
    {
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task WaitAsync(CancellationToken cancellationToken)
        {
            Arrived.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    // The fake applies Table CAS before emulating lost acknowledgements. Detached entity snapshots
    // model independent requests and retain all Table properties (including JSON-ignored markers).
    private sealed class Fixture
    {
        private static readonly MethodInfo ShallowClone = typeof(Billee).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private readonly object gate = new();
        private readonly AsyncLocal<MutationGate?> firstWriteGate = new();
        private readonly BilleeDirectoryFlow flow;
        private readonly FixedClock clock = new();
        private Interruption nextInterruption;

        internal Guid Biller { get; } = Guid.NewGuid();
        internal Guid Tenant { get; } = Guid.NewGuid();
        internal Guid BilleeId { get; } = Guid.NewGuid();
        internal Billee Profile { get; private set; }
        internal BilleeDisablement? Marker { get; private set; }
        internal int ProfileWrites { get; private set; }
        internal int MarkerWrites { get; private set; }

        internal Fixture(Interruption interrupted = Interruption.None)
        {
            nextInterruption = interrupted;
            Profile = new()
            {
                Biller = Biller,
                ID = BilleeId,
                ETag = OriginalVersion,
                Name = OriginalName,
                Culture = "en-NZ",
                TimeZone = "Pacific/Auckland",
                Currency = "NZD",
                Country = "NZ",
            };
            string partition = Billee.BuildPartitionKey(Biller), row = Billee.BuildRowKey(BilleeId);
            Mock<IRepository<Billee>> profiles = new(MockBehavior.Strict);
            profiles.Setup(repository => repository.RetrieveAsync(partition, row, null, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    lock (gate)
                        return Task.FromResult<Billee?>(Clone(Profile));
                });
            profiles.Setup(repository => repository.UpdateAsync(It.IsAny<IEnumerable<Billee>>(), true, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns<IEnumerable<Billee>, bool, bool, CancellationToken>(WriteProfileAsync);

            BillerHome home = BillerHome.For(new(Tenant, Biller));
            Mock<IRepository<BillerHome>> homes = new(MockBehavior.Strict);
            homes.Setup(repository => repository.RetrieveAsync(home.UserPrefix, BillerHome.BuildRowKey(Biller), null,
                It.IsAny<CancellationToken>())).ReturnsAsync(home);

            Mock<IRepository<BilleeDisablement>> markers = new(MockBehavior.Strict);
            markers.Setup(repository => repository.RetrieveAsync(partition, row, null, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    lock (gate)
                        return Task.FromResult(Marker);
                });
            markers.Setup(repository => repository.CreateAsync(It.IsAny<IEnumerable<BilleeDisablement>>(), false, null, It.IsAny<CancellationToken>()))
                .Returns<IEnumerable<BilleeDisablement>, bool, DateTimeOffset?, CancellationToken>(InsertMarkerAsync);

            BillingOptions settings = new()
            {
                InvoiceTokenSecretSalt = "synthetic-test-only-salt",
                GetInvoiceEndpoint = "https://invoices.example.invalid",
            };
            flow = new(profiles.Object, homes.Object, clock, Microsoft.Extensions.Options.Options.Create(settings), new BilleeDisablementStore(markers.Object));
        }

        internal async Task<BilleeMutationReceipt> WithGateAsync(MutationGate mutation, Func<Task<BilleeMutationReceipt>> action)
        {
            firstWriteGate.Value = mutation;
            try
            {
                return await action();
            }
            finally
            {
                firstWriteGate.Value = null;
            }
        }

        internal Task<BilleeMutationReceipt> UpdateAsync(string version, CancellationToken cancellationToken = default)
            => flow.UpdateAsync(Biller, Tenant, Biller, BilleeId, version, new(RevisedName, "NZD", "en-NZ", "Pacific/Auckland"), cancellationToken);

        internal Task<BilleeMutationReceipt> DisableAsync(CancellationToken cancellationToken = default)
            => DisableWithVersionAsync(OriginalVersion, cancellationToken);

        internal Task<BilleeMutationReceipt> DisableWithVersionAsync(string version, CancellationToken cancellationToken = default)
            => flow.DisableAsync(Biller, Tenant, Biller, BilleeId, version, cancellationToken);

        internal void AdvanceClock(TimeSpan elapsed) => clock.UtcNow += elapsed;

        internal Task<BilleeRecord> ReadAsync() => flow.GetAsync(Biller, Tenant, BilleeId, default);

        private async Task<IEnumerable<Billee>> WriteProfileAsync(IEnumerable<Billee> rows, bool precondition,
            bool merge, CancellationToken cancellationToken)
        {
            await WaitForReleaseAsync(cancellationToken);
            lock (gate)
            {
                Billee candidate = rows.Single();
                Assert.IsTrue(precondition);
                Assert.AreEqual(Biller, candidate.Biller);
                Assert.AreEqual(BilleeId, candidate.ID);
                if (candidate.ETag != Profile.ETag)
                    throw new RepositoryFailureException(RepositoryFailureKind.StaleVersion, RepositoryWriteOutcome.NotCommitted);
                Profile = Clone(candidate);
                ProfileWrites++;
                Profile.ETag = "profile-etag-" + ProfileWrites;
                ThrowIfInterrupted(Interruption.ProfileAcknowledgement);
                return [Clone(Profile)];
            }
        }

        private async Task<IEnumerable<BilleeDisablement>> InsertMarkerAsync(IEnumerable<BilleeDisablement> rows, bool replace,
            DateTimeOffset? expiry, CancellationToken cancellationToken)
        {
            await WaitForReleaseAsync(cancellationToken);
            lock (gate)
            {
                Assert.IsFalse(replace);
                Assert.IsNull(expiry);
                ThrowIfInterrupted(Interruption.BeforeMarker);
                if (Marker != null)
                    throw new RepositoryFailureException(RepositoryFailureKind.AlreadyExists, RepositoryWriteOutcome.NotCommitted);
                Marker = rows.Single();
                MarkerWrites++;
                ThrowIfInterrupted(Interruption.MarkerAcknowledgement);
                return [Marker];
            }
        }

        private Task WaitForReleaseAsync(CancellationToken cancellationToken)
            => firstWriteGate.Value?.WaitAsync(cancellationToken) ?? Task.CompletedTask;

        private void ThrowIfInterrupted(Interruption point)
        {
            if (nextInterruption != point)
                return;
            nextInterruption = Interruption.None;
            throw new RepositoryFailureException(RepositoryFailureKind.Unavailable, RepositoryWriteOutcome.PossiblyCommitted);
        }

        private static Billee Clone(Billee row) => (Billee)ShallowClone.Invoke(row, null)!;
    }

    private sealed class FixedClock : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
