using Niobium.Invoicing.History;
using System.Reflection;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class TransportEntryTests
{
    [TestMethod]
    public void Health_response_identifies_the_binary_without_credentials_or_runtime_settings()
    {
        OkObjectResult result = (OkObjectResult)new DeploymentInfo().Run(new DefaultHttpContext().Request);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        Assert.AreEqual("ready", body.RootElement.GetProperty("status").GetString());
        AssemblyMetadataAttribute[] metadata = typeof(DeploymentInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? Value(string key) => metadata.SingleOrDefault(attribute => attribute.Key == key)?.Value;
        Assert.AreEqual(Value("Commit"), body.RootElement.GetProperty("commit").GetString());
        Assert.AreEqual(Value("ReleaseRun"), body.RootElement.GetProperty("releaseRun").GetString());
        Assert.AreEqual(Value("ReleaseAttempt"), body.RootElement.GetProperty("releaseAttempt").GetString());
        Assert.AreEqual(Value("ReleasePublisher"), body.RootElement.GetProperty("releasePublisher").GetString());
        Assert.AreEqual(2, body.RootElement.GetProperty("billeeWireVersion").GetInt32());
        Assert.AreEqual(1, body.RootElement.GetProperty("privatePersistenceVersion").GetInt32());
        Assert.AreEqual(1, body.RootElement.GetProperty("mcpOAuthChallengeVersion").GetInt32());
        CollectionAssert.AreEquivalent(new[] { "status", "commit", "releaseRun", "releaseAttempt", "releasePublisher",
            "billeeWireVersion", "privatePersistenceVersion", "mcpOAuthChallengeVersion" },
            body.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [TestMethod]
    [DataRow("", 1L, false)]
    [DataRow("token", 0L, false)]
    [DataRow("token", 1L, true)]
    public async Task Public_view_rejects_missing_link_inputs_before_storage(string token, long id, bool emptyBiller)
    {
        HTMLFlow flow = new(null!, null!);
        IActionResult result = await new GetHTMLInvoice(flow).Run(new DefaultHttpContext().Request,
            emptyBiller ? Guid.Empty : Guid.NewGuid(), id, token, CancellationToken.None);
        Assert.IsInstanceOfType<NotFoundResult>(result);
    }

    [TestMethod]
    [DataRow("text/plain", "{}")]
    [DataRow("application/json", "invalid-json")]
    public async Task Queue_consumer_rejects_invalid_transport_payloads(string contentType, string body)
    {
        Mock<UpsertFlow> upsert = new(MockBehavior.Strict, null!, null!, null!, null!, null!);
        Mock<EmailFlow> email = new(MockBehavior.Strict, null!, null!, null!, null!, null!);
        using ServiceProvider services = new ServiceCollection().AddInvoiceQueueTelemetry(new ConfigurationBuilder().Build()).BuildServiceProvider();
        IssueInvoiceCommandConsumer consumer = new(new IssueFlow(upsert.Object, email.Object), NullLogger<IssueInvoiceCommandConsumer>.Instance, services.GetRequiredService<InvoiceQueueTelemetry>());
        ServiceBusReceivedMessage message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(body), contentType: contentType, messageId: "synthetic");
        if (contentType == "application/json")
        {
            await Assert.ThrowsAsync<JsonException>(() => consumer.Run(message, CancellationToken.None));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.Run(message, CancellationToken.None));
        }
        upsert.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Queue_consumer_parses_and_sanitizes_the_command_before_calling_shared_flows()
    {
        Guid biller = Guid.NewGuid();
        Billee billee = new()
        {
            Biller = biller,
            ID = Guid.NewGuid(),
            Name = "Synthetic",
            Currency = "NZD",
            Culture = "en-NZ",
            TimeZone = "Pacific/Auckland"
        };
        IssueInvoiceCommand command = new()
        {
            BillerID = biller,
            BilleeID = Guid.Empty,
            Tenant = Guid.NewGuid(),
            InvoiceID = Invoice.ParseID(DateTimeOffset.UtcNow),
            Billee = billee,
            InvoiceItems = []
        };
        Mock<UpsertFlow> upsert = new(MockBehavior.Strict, null!, null!, null!, null!, null!);
        upsert.Setup(x => x.RunAsync(It.Is<IssueInvoiceRequest>(r => r.BilleeID == billee.ID), It.Is<Billee?>(b => b!.ID == billee.ID), It.Is<InvoiceChangeOrigin?>(origin => origin != null && origin.Authority == InvoiceChangeAuthority.TrustedQueue && origin.Actor == nameof(IssueInvoiceCommandConsumer)), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Mock<EmailFlow> email = new(MockBehavior.Strict, null!, null!, null!, null!, null!);
        using ServiceProvider services = new ServiceCollection().AddInvoiceQueueTelemetry(new ConfigurationBuilder().Build()).BuildServiceProvider();
        IssueInvoiceCommandConsumer consumer = new(new IssueFlow(upsert.Object, email.Object), NullLogger<IssueInvoiceCommandConsumer>.Instance, services.GetRequiredService<InvoiceQueueTelemetry>());
        ServiceBusReceivedMessage message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(JsonMarshaller.Marshall(command)), contentType: "application/json", messageId: "synthetic");
        await consumer.Run(message, CancellationToken.None);
        upsert.Verify(x => x.RunAsync(It.IsAny<IssueInvoiceRequest>(), It.IsAny<Billee?>(), It.Is<InvoiceChangeOrigin?>(origin => origin != null && origin.Authority == InvoiceChangeAuthority.TrustedQueue && origin.Actor == nameof(IssueInvoiceCommandConsumer)), It.IsAny<CancellationToken>()), Times.Once);
        email.VerifyNoOtherCalls();
    }
}
