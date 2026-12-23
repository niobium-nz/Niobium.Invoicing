using Azure;
using Moq;
using Niobium.Invoicing.Customers;

namespace Niobium.Invoicing.Core.Tests.Customers;

[TestClass]
public sealed class CustomerDisablementTests
{
    [TestMethod]
    public async Task Insert_response_without_private_readback_is_not_a_successful_disable()
    {
        CustomerDisablement marker = NewMarker();
        Mock<IRepository<CustomerDisablement>> repository = new(MockBehavior.Strict);
        repository.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<CustomerDisablement>>(), false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([marker]);
        StorageKey key = CustomerDisablement.Key(marker.Biller, marker.CustomerId);
        repository.Setup(r => r.RetrieveAsync(key.PartitionKey, key.RowKey, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((CustomerDisablement?)null);

        CustomerDisablementStore store = new(repository.Object);
        ApplicationException failed = await Assert.ThrowsExactlyAsync<ApplicationException>(() => store.DisableAsync(marker, default));
        Assert.AreEqual(409, failed.ErrorCode);
    }

    [TestMethod]
    public async Task Private_store_outage_does_not_establish_active_status()
    {
        CustomerDisablement marker = NewMarker();
        Mock<IRepository<CustomerDisablement>> repository = new(MockBehavior.Strict);
        StorageKey key = CustomerDisablement.Key(marker.Biller, marker.CustomerId);
        repository.Setup(r => r.RetrieveAsync(key.PartitionKey, key.RowKey, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "Synthetic storage outage"));

        CustomerDisablementStore store = new(repository.Object);
        RequestFailedException failed = await Assert.ThrowsExactlyAsync<RequestFailedException>(
            () => store.RequireNewUseAsync(marker.Biller, marker.CustomerId, null, default));
        Assert.AreEqual(503, failed.Status);
    }

    private static CustomerDisablement NewMarker()
    {
        Billee customer = new()
        {
            Biller = Guid.NewGuid(),
            ID = Guid.NewGuid(),
            Name = "Synthetic customer",
            Country = "NZ",
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland",
        };
        return CustomerDisablement.For(customer, Guid.NewGuid(), customer.Biller, "synthetic-version", DateTimeOffset.UtcNow);
    }
}
