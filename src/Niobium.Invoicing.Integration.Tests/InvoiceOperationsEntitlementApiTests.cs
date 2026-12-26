using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Niobium.Identity;
using Niobium.Invoicing.Operations;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceOperationsEntitlementApiTests
{
    private const string Origin = "https://invoicing.example.invalid";
    private const string Resource = Origin + "/api";
    private static readonly Guid Group = Guid.NewGuid(), Actor = Guid.NewGuid(), Subject = Guid.NewGuid();
    private static EntitlementProvisioningTarget Target => new(Group, Subject, InvoiceOperationsRoles.Read);
    private static InvoiceOperationsEntitlementApi Api(IEntitlementProvisioningService? service, bool enabled = true)
        => new(Microsoft.Extensions.Options.Options.Create(new InvoiceIdentityOptions { Applications = [Group], ExchangeResource = Resource }),
            new InvoiceOperatorAdministrationMode(enabled), service);
    private static ClaimsPrincipal Principal(string role = InvoiceOperationsRoles.Admin, Guid? group = null, string? resource = null)
        => new(new ClaimsIdentity([
            new(ClaimTypes.Sid, Actor.ToString("D")),
            new(ClaimTypes.GroupSid, (group ?? Group).ToString("D")),
            new(Niobium.Identity.Constants.ApplicationExchangeResourceClaim, resource ?? Resource),
            new(ClaimTypes.Role, role)], "shared-application"));
    private static DefaultHttpContext Request(object body, ClaimsPrincipal? actor = null, string origin = Origin)
    {
        DefaultHttpContext context = new() { User = actor ?? Principal() };
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Request.Headers.Origin = origin;
        return context;
    }

    [TestMethod]
    public async Task Ordinary_biller_foreign_group_wrong_resource_or_origin_never_calls_admin_capability()
    {
        Mock<IEntitlementProvisioningService> service = new(MockBehavior.Strict);
        var api = Api(service.Object);
        foreach ((ClaimsPrincipal principal,string origin,int status) in new[] {
            (new ClaimsPrincipal(),Origin,401),
            (Principal(InvoiceOperationsRoles.Read),Origin,403),
            (Principal(group:Guid.NewGuid()),Origin,403),
            (Principal(resource:"https://wrong.example.invalid"),Origin,403),
            (Principal(),"https://wrong.example.invalid",403),
        })
        {
            var request = Request(new { subject = Subject },principal,origin);
            Assert.AreEqual(status,((StatusCodeResult)await api.ReadInvoiceOperatorEntitlement(request.Request,default)).StatusCode);
            Assert.AreEqual("no-store",request.Response.Headers.CacheControl.ToString());
        }
        service.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Exact_group_and_role_are_server_owned_and_not_editable_in_body()
    {
        Mock<IEntitlementProvisioningService> service = new(MockBehavior.Strict);
        service.Setup(r => r.ReadAsync(Target, default))
            .ReturnsAsync(new EntitlementProvisioningResult(EntitlementProvisioningOutcome.Read,Assigned:false,Version:"opaque"));
        var api = Api(service.Object);
        JsonResult result = (JsonResult)await api.ReadInvoiceOperatorEntitlement(Request(new {subject=Subject}).Request,default);
        Assert.AreEqual(200,result.StatusCode);
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        Assert.AreEqual("Read", json.RootElement.GetProperty("outcome").GetString());
        Assert.IsFalse(json.RootElement.GetProperty("assigned").GetBoolean());
        Assert.IsInstanceOfType<BadRequestResult>(await api.ReadInvoiceOperatorEntitlement(
            Request(new {subject=Subject,application=Guid.NewGuid(),role=InvoiceOperationsRoles.Admin}).Request,default));
        Assert.IsInstanceOfType<BadRequestResult>(await api.ReadInvoiceOperatorEntitlement(
            Request(new {subject=Actor}).Request,default));
        service.Verify(r=>r.ReadAsync(Target,default),Times.Once);
        service.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Conditional_change_retains_exact_operation_and_receipt_only_reconciliation()
    {
        Guid operation = Guid.NewGuid();
        Mock<IEntitlementProvisioningService> service = new(MockBehavior.Strict);
        EntitlementProvisioningChange change = new(operation,Target,EntitlementProvisioningAction.Grant,"opaque");
        service.Setup(r => r.ApplyAsync(change,default))
            .ReturnsAsync(new EntitlementProvisioningResult(EntitlementProvisioningOutcome.Uncertain,operation));
        service.Setup(r => r.ReconcileAsync(Target,operation,default))
            .ReturnsAsync(new EntitlementProvisioningResult(EntitlementProvisioningOutcome.Applied,operation,true,"new-version"));
        var api = Api(service.Object);
        JsonResult uncertain = (JsonResult)await api.ChangeInvoiceOperatorEntitlement(
            Request(new {subject=Subject,operationId=operation,action="grant",expectedVersion="opaque"}).Request,default);
        Assert.AreEqual(503, uncertain.StatusCode);
        using JsonDocument failed = JsonDocument.Parse(JsonSerializer.Serialize(uncertain.Value));
        Assert.AreEqual(operation,failed.RootElement.GetProperty("operationId").GetGuid());
        Assert.AreEqual("Uncertain",failed.RootElement.GetProperty("outcome").GetString());
        JsonResult reconciled = (JsonResult)await api.ReconcileInvoiceOperatorEntitlement(
            Request(new {subject=Subject,operationId=operation}).Request,default);
        Assert.AreEqual(200,reconciled.StatusCode);
        service.Verify(r=>r.ApplyAsync(change,default),Times.Once);
        service.Verify(r=>r.ReconcileAsync(Target,operation,default),Times.Once);
        service.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Unsupported_action_or_self_target_never_invokes_changes()
    {
        Mock<IEntitlementProvisioningService> service = new(MockBehavior.Strict);
        var api = Api(service.Object);
        Assert.IsInstanceOfType<BadRequestResult>(await api.ChangeInvoiceOperatorEntitlement(
            Request(new {subject=Subject,operationId=Guid.NewGuid(),action="admin",expectedVersion=(string?)null}).Request,default));
        Assert.IsInstanceOfType<BadRequestResult>(await api.ChangeInvoiceOperatorEntitlement(
            Request(new {subject=Actor,operationId=Guid.NewGuid(),action="grant",expectedVersion=(string?)null}).Request,default));
        Assert.IsInstanceOfType<BadRequestResult>(await api.ReconcileInvoiceOperatorEntitlement(
            Request(new {subject=Subject,operationId=Guid.Empty}).Request,default));
        service.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Disabled_administration_refuses_every_route_without_invoking_shared_authority()
    {
        var service = new Mock<IEntitlementProvisioningService>(MockBehavior.Strict);
        var disabled = Api(service.Object, enabled: false);
        var context = Request(new {subject=Subject,operationId=Guid.NewGuid(),action="grant"});
        var read = await disabled.ReadInvoiceOperatorEntitlement(context.Request, default);
        Assert.AreEqual(404, ((StatusCodeResult)read).StatusCode);
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.AreEqual(404, ((StatusCodeResult)await disabled.ChangeInvoiceOperatorEntitlement(
            Request(new {subject=Subject,operationId=Guid.NewGuid(),action="grant"}).Request, default)).StatusCode);
        Assert.AreEqual(404, ((StatusCodeResult)await disabled.ReconcileInvoiceOperatorEntitlement(
            Request(new {subject=Subject,operationId=Guid.NewGuid()}).Request, default)).StatusCode);
        service.VerifyNoOtherCalls();
    }

    [TestMethod]
    public void Composition_is_disabled_by_default_and_validates_only_explicit_configuration()
    {
        var disabled = new ServiceCollection();
        disabled.AddInvoiceOperations();
        Assert.IsFalse(((InvoiceOperatorAdministrationMode)disabled.Single(item =>
            item.ServiceType == typeof(InvoiceOperatorAdministrationMode)).ImplementationInstance!).Enabled);
        Assert.IsFalse(disabled.Any(item => item.ServiceType == typeof(IEntitlementProvisioningService)));
        Assert.IsTrue(disabled.Any(item => item.ServiceType == typeof(IEntitlementDescriptor)));
        disabled.AddInvoiceOperations();
        var enabled = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { [InvoiceOperatorAdministrationMode.ConfigurationKey] = "true" }).Build();
        Assert.ThrowsExactly<InvalidOperationException>(() => disabled.AddInvoiceOperations(enabled));
        var invalid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { [InvoiceOperatorAdministrationMode.ConfigurationKey] = "unknown" }).Build();
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddInvoiceOperations(invalid));
    }
}
