using Moq;
using Niobium.Invoicing.Billees;

namespace Niobium.Invoicing.Core.Tests.Billees;

[TestClass]
public sealed class BilleeDisablementTests
{
    [TestMethod]
    public async Task Insert_response_without_private_readback_is_not_a_successful_disable()
    {
        BilleeDisablement marker = NewMarker();
        Mock<IRepository<BilleeDisablement>> repository = new(MockBehavior.Strict);
        repository.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<BilleeDisablement>>(), false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([marker]);
        StorageKey key = BilleeDisablement.Key(marker.Biller, marker.BilleeId);
        repository.Setup(r => r.RetrieveAsync(key.PartitionKey, key.RowKey, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((BilleeDisablement?)null);

        BilleeDisablementStore store = new(repository.Object);
        ApplicationException failed = await Assert.ThrowsExactlyAsync<ApplicationException>(() => store.DisableAsync(marker, default));
        Assert.AreEqual(409, failed.ErrorCode);
    }

    [TestMethod]
    public async Task Private_store_outage_does_not_establish_active_status()
    {
        BilleeDisablement marker = NewMarker();
        Mock<IRepository<BilleeDisablement>> repository = new(MockBehavior.Strict);
        StorageKey key = BilleeDisablement.Key(marker.Biller, marker.BilleeId);
        repository.Setup(r => r.RetrieveAsync(key.PartitionKey, key.RowKey, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.Unavailable, RepositoryWriteOutcome.NotApplicable));

        BilleeDisablementStore store = new(repository.Object);
        RepositoryFailureException failed = await Assert.ThrowsExactlyAsync<RepositoryFailureException>(
            () => store.RequireNewUseAsync(marker.Biller, marker.BilleeId, null, default));
        Assert.AreEqual(RepositoryFailureKind.Unavailable, failed.Kind);
    }

    private static BilleeDisablement NewMarker()
    {
        Billee billee = new()
        {
            Biller = Guid.NewGuid(),
            ID = Guid.NewGuid(),
            Name = "Synthetic billee",
            Country = "NZ",
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland",
        };
        return BilleeDisablement.For(billee, Guid.NewGuid(), billee.Biller, "synthetic-version", DateTimeOffset.UtcNow);
    }
}
