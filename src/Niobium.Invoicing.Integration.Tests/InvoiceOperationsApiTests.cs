using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Moq;
using Niobium.Invoicing.Operations;
using Niobium.Invoicing.Server;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceOperationsApiTests
{
    private const string Resource = "https://invoicing.example.invalid/api";
    private static readonly Guid Group = Guid.NewGuid(), Actor = Guid.NewGuid(), Biller = Guid.NewGuid();
    private static readonly InvoiceIncidentReport Report = new(IncidentObservation.Stable, InvoicePreparationStage.Ready,
        IncidentOperationEvidence.Completed, IncidentLineEvidence.Verified, IncidentDeliveryEvidence.NotRequested, IncidentNextAction.None);
    private static InvoiceOperationsApi Api(IInvoiceIncidentReader reader) => new(Microsoft.Extensions.Options.Options.Create(new InvoiceIdentityOptions
    {
        Applications = [Group],
        ExchangeResource = Resource
    }), reader);

    private static ClaimsPrincipal Operator(Guid? group = null, string? resource = null, bool role = true, bool grant = true,
        Guid? entitlementGroup = null, bool authenticated = true)
    {
        Guid selected = group ?? Group;
        List<Claim> claims =
        [
            new(ClaimTypes.Sid, Actor.ToString("D")),
            new(ClaimTypes.GroupSid, selected.ToString("D")),
            new(Niobium.Identity.Constants.ApplicationExchangeResourceClaim, resource ?? Resource),
            new(ClaimTypes.Role, role ? InvoiceOperationsEntitlementDescriptor.Role : "User")
        ];
        if (grant)
            claims.Add(new(InvoiceOperationsEntitlementDescriptor.ClaimType(entitlementGroup ?? selected), InvoiceOperationsEntitlementDescriptor.Permission));
        return new(new ClaimsIdentity(claims, authenticated ? "shared-application-token" : null));
    }

    private static DefaultHttpContext Context(ClaimsPrincipal principal, string body)
    {
        DefaultHttpContext context = new()
        {
            User = principal
        };
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }

    [TestMethod]
    public async Task Operations_requires_shared_application_token_and_explicit_exact_group_entitlement()
    {
        Mock<IInvoiceIncidentReader> reader = new(MockBehavior.Strict);
        InvoiceOperationsApi api = Api(reader.Object);
        foreach ((ClaimsPrincipal principal, int expected) in new[]
        {
            (new ClaimsPrincipal(), 401),
            (Operator(authenticated:false), 401),
            (Operator(role:false,grant:false), 403),
            (Operator(role:false), 403),
            (Operator(grant:false), 403),
            (Operator(entitlementGroup:Guid.NewGuid()), 403),
            (Operator(group:Guid.NewGuid()), 403),
            (Operator(resource:"https://wrong.example.invalid/mcp"), 403),
        })
        {
            DefaultHttpContext context = Context(principal, JsonSerializer.Serialize(new
            {
                reference = $"123@{Biller:D}"
            }));
            Assert.AreEqual(expected, ((StatusCodeResult)await api.InspectInvoiceIncident(context.Request, default)).StatusCode);
            Assert.AreEqual(expected, ((StatusCodeResult)api.InvoiceOperationsAccess(context.Request)).StatusCode);
            Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        }
        reader.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Authorized_operator_reads_exact_reference_using_only_signed_management_group()
    {
        Mock<IInvoiceIncidentReader> reader = new(MockBehavior.Strict);
        reader.Setup(x => x.InspectAsync(new InvoiceIncidentTarget(Biller, Group, 123, null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Report);
        Guid operation = Guid.NewGuid();
        reader.Setup(x => x.InspectAsync(new InvoiceIncidentTarget(Biller, Group, null, operation), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Report);

        InvoiceOperationsApi api = Api(reader.Object);
        foreach (string reference in new[] { $"123@{Biller:D}", $"{operation:D}@{Biller:D}" })
        {
            DefaultHttpContext context = Context(Operator(), JsonSerializer.Serialize(new
            {
                reference
            }));
            Assert.IsInstanceOfType<OkResult>(api.InvoiceOperationsAccess(context.Request));
            JsonResult result = (JsonResult)await api.InspectInvoiceIncident(context.Request, default);
            using JsonDocument output = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
            Assert.AreEqual("Stable", output.RootElement.GetProperty("observation").GetString());
            Assert.AreEqual("Verified", output.RootElement.GetProperty("lines").GetString());
            Assert.HasCount(6, output.RootElement.EnumerateObject().ToArray());
            Assert.IsFalse(output.RootElement.GetRawText().Contains(Biller.ToString("D"), StringComparison.Ordinal));
            Assert.IsFalse(output.RootElement.GetRawText().Contains(operation.ToString("D"), StringComparison.Ordinal));
            Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        }
        reader.Verify(x => x.InspectAsync(It.IsAny<InvoiceIncidentTarget>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    public async Task Operations_body_is_bounded_and_never_accepts_caller_supplied_group_or_action()
    {
        Mock<IInvoiceIncidentReader> reader = new(MockBehavior.Strict);
        InvoiceOperationsApi api = Api(reader.Object);
        string reference = $"123@{Biller:D}";
        foreach (string body in new[]
        {
            "{}",
            "{\"reference\":\"bad\"}",
            JsonSerializer.Serialize(new { reference, managementGroup = Guid.NewGuid() }),
            JsonSerializer.Serialize(new { reference, action = "retry" }),
            $"{{\"reference\":\"{reference}\",\"reference\":\"{reference}\"}}",
            new string('a', 1025)
        })
        {
            DefaultHttpContext context = Context(Operator(), body);
            context.Request.ContentLength = null;
            Assert.IsInstanceOfType<BadRequestResult>(await api.InspectInvoiceIncident(context.Request, default));
        }
        DefaultHttpContext query = Context(Operator(), JsonSerializer.Serialize(new
        {
            reference
        }));
        query.Request.QueryString = new QueryString("?biller=not-accepted");
        Assert.IsInstanceOfType<BadRequestResult>(await api.InspectInvoiceIncident(query.Request, default));
        reader.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Operations_audit_records_only_actor_context_and_fixed_outcome()
    {
        Mock<IInvoiceIncidentReader> reader = new(MockBehavior.Strict);
        reader.Setup(x => x.InspectAsync(It.IsAny<InvoiceIncidentTarget>(), It.IsAny<CancellationToken>())).ReturnsAsync(Report);
        List<string> captured = [];
        Mock<ILogger<InvoiceOperationsApi>> audit = new();
        audit.Setup(x => x.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>())).Callback(new InvocationAction(call => captured.Add(call.Arguments[2].ToString()!)));
        InvoiceOperationsApi api = new(Microsoft.Extensions.Options.Options.Create(new InvoiceIdentityOptions { Applications = [Group], ExchangeResource = Resource }), reader.Object, audit.Object);
        Guid operation = Guid.NewGuid();
        DefaultHttpContext context = Context(Operator(), JsonSerializer.Serialize(new
        {
            reference = $"{operation:D}@{Biller:D}"
        }));
        Assert.IsInstanceOfType<JsonResult>(await api.InspectInvoiceIncident(context.Request, default));
        string entry = captured.Single();
        StringAssert.Contains(entry, "Stable");
        foreach (Guid privateId in new[] { Actor, Group, Biller, operation })
            Assert.IsFalse(entry.Contains(privateId.ToString("D"), StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task Operations_storage_error_is_fixed_and_never_echoes_row_identity()
    {
        Mock<IInvoiceIncidentReader> reader = new(MockBehavior.Strict);
        reader.Setup(x => x.InspectAsync(It.IsAny<InvoiceIncidentTarget>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RepositoryFailureException(RepositoryFailureKind.Unavailable, RepositoryWriteOutcome.NotApplicable, new IOException("Private synthetic storage key " + Biller)));
        DefaultHttpContext context = Context(Operator(), JsonSerializer.Serialize(new
        {
            reference = $"123@{Biller:D}"
        }));
        Assert.AreEqual(503, ((StatusCodeResult)await Api(reader.Object).InspectInvoiceIncident(context.Request, default)).StatusCode);
        Assert.AreEqual(0L, context.Response.Body.Length);
    }
}

