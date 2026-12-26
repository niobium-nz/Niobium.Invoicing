using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Niobium.Invoicing.Server;
using Niobium.Platform;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceMcpFailurePolicyTests
{
    [TestMethod]
    [DataRow("InvoiceStatus", InternalError.Forbidden, "Invoice is unavailable to the signed-in biller.")]
    [DataRow("InvoiceDetails", InternalError.NotFound, "Invoice is unavailable to the signed-in biller.")]
    [DataRow("InvoiceDetails", InternalError.Conflict, "The saved invoice or verified line evidence is currently unavailable.")]
    [DataRow("DraftEstimate", InternalError.BadRequest, "The draft does not satisfy invoice billing rules. Check the billee, due date and amounts.")]
    [DataRow("DraftEstimate", InternalError.Conflict, "Draft profiles are unavailable to the signed-in biller.")]
    [DataRow("ReadDraft", InternalError.BadRequest, "The draft is unavailable to the signed-in biller.")]
    [DataRow("SaveDraft", InternalError.Conflict, "This draft ID is already in use.")]
    [DataRow("Directory", InternalError.PreconditionFailed, "Billee conflict: read the current record before retrying.")]
    [DataRow("Browse", InternalError.BadRequest, "Check the billee ID, page size or continuation. Restart without the continuation if it expired.")]
    [DataRow("IssuePreview", InternalError.NotFound, "The selected billee or billing details are unavailable or invalid.")]
    [DataRow("Issue", InternalError.ServiceUnavailable, "Invoicing could not confirm the result. Check the existing state before retrying any write.")]
    public async Task Known_application_outcome_becomes_only_the_channel_safe_message(string operation, int code, string expected)
    {
        InvoiceMcpUseCase useCase = Enum.Parse<InvoiceMcpUseCase>(operation);
        ApplicationException privateFailure = new(code, "Synthetic private diagnostic detail");
        McpException failure = await Assert.ThrowsExactlyAsync<McpException>(() =>
            InvoiceMcpFailurePolicy.InvokeAsync<int>(useCase, () => Task.FromException<int>(privateFailure)));
        Assert.AreEqual(expected, failure.Message);
    }

    [TestMethod]
    [DataRow(InvoiceApplicationOutcome.StaleReview, "The invoice changed since review.")]
    [DataRow(InvoiceApplicationOutcome.RetryOriginalOperation, "Retry only with the same operation ID")]
    [DataRow(InvoiceApplicationOutcome.OperationIdInUse, "This operation ID is already bound")]
    [DataRow(InvoiceApplicationOutcome.UncertainOperation, "Issuance is not confirmed.")]
    [DataRow(InvoiceApplicationOutcome.BilleeUnavailable, "The selected billee is unavailable")]
    public async Task Reviewed_issuance_differentiates_outcome_without_exposing_diagnostic_or_sending_a_retry(
        InvoiceApplicationOutcome outcome, string prefix)
    {
        ApplicationException original = InvoiceApplicationFailure.Conflict(outcome, "Synthetic private detail");
        Assert.AreEqual(InternalError.Conflict, original.ErrorCode);
        Assert.IsNull(original.Reference);
        int calls = 0;
        McpException translated = await Assert.ThrowsExactlyAsync<McpException>(() =>
            InvoiceMcpFailurePolicy.InvokeAsync<int>(InvoiceMcpUseCase.Issue, () =>
            {
                calls++;
                return Task.FromException<int>(original);
            }));
        StringAssert.StartsWith(translated.Message, prefix);
        Assert.DoesNotContain("Synthetic private detail", translated.Message);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    [DataRow(InternalError.BadRequest, true)]
    [DataRow(InternalError.Forbidden, true)]
    [DataRow(InternalError.NotFound, true)]
    [DataRow(InternalError.Conflict, true)]
    [DataRow(InternalError.AuthenticationRequired, false)]
    [DataRow(InternalError.PreconditionFailed, false)]
    [DataRow(InternalError.ServiceUnavailable, false)]
    [DataRow(InternalError.Unknown, false)]
    public void Visual_links_conceal_only_the_existing_owned_render_failure_classes(int code, bool concealed)
    {
        Assert.AreEqual(concealed, InvoiceMcpFailurePolicy.ConcealVisualFailure(new ApplicationException(code)));
    }

    [TestMethod]
    public async Task Unexpected_failures_and_cancellation_are_not_retried_or_reported_as_success()
    {
        ApplicationException unknown = new(InternalError.Unknown, "Synthetic diagnostic");
        ApplicationException propagated = await Assert.ThrowsExactlyAsync<ApplicationException>(() =>
            InvoiceMcpFailurePolicy.InvokeAsync<int>(InvoiceMcpUseCase.Issue, () => Task.FromException<int>(unknown)));
        Assert.AreSame(unknown, propagated);
        OperationCanceledException cancellation = new();
        OperationCanceledException cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            InvoiceMcpFailurePolicy.InvokeAsync<int>(InvoiceMcpUseCase.Issue, () => Task.FromException<int>(cancellation)));
        Assert.AreSame(cancellation, cancelled);
        Assert.AreEqual(3, await InvoiceMcpFailurePolicy.InvokeAsync(InvoiceMcpUseCase.Issue, () => Task.FromResult(3)));
    }

    [TestMethod]
    public async Task Shared_http_middleware_preserves_status_and_does_not_serialize_internal_outcome_metadata()
    {
        ApplicationException tagged = InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.StaleReview,
            "Synthetic private detail");
        await using ServiceProvider services = new ServiceCollection().AddOptions().BuildServiceProvider();
        DefaultHttpContext context = new() { RequestServices = services };
        using MemoryStream body = new();
        context.Response.Body = body;
        ErrorHandlingMiddleware middleware = new(NullLogger<ErrorHandlingMiddleware>.Instance);
        await middleware.InvokeAsync(context, _ => Task.FromException(tagged));
        Assert.AreEqual(StatusCodes.Status409Conflict, context.Response.StatusCode);
        body.Position = 0;
        using JsonDocument json = await JsonDocument.ParseAsync(body);
        Assert.AreEqual(InternalError.Conflict, json.RootElement.GetProperty("code").GetInt32());
        Assert.DoesNotContain("Synthetic private detail", json.RootElement.GetRawText());
        Assert.DoesNotContain(nameof(InvoiceApplicationOutcome.StaleReview), json.RootElement.GetRawText());
    }
}
