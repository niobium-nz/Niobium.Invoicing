using ModelContextProtocol;

namespace Niobium.Invoicing.Server;

internal enum InvoiceMcpUseCase
{
    InvoiceStatus, DraftEstimate, ReadDraft, SaveDraft, Directory, Browse, InvoiceDetails, IssuePreview, Issue
}

/// <summary>Owns safe actionable messages for application failures, independent of SDK/OAuth errors.</summary>
internal static class InvoiceMcpFailurePolicy
{
    internal static async Task<T> InvokeAsync<T>(InvoiceMcpUseCase useCase, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (ApplicationException failure)
        {
            string? message = Message(useCase, InvoiceApplicationFailure.Classify(failure));
            if (message == null)
                throw;
            throw new McpException(message);
        }
    }

    internal static string? Message(InvoiceMcpUseCase useCase, InvoiceApplicationOutcome outcome)
    {
        bool unavailable = InvoiceApplicationFailure.IsUnavailable(outcome);
        bool conflict = InvoiceApplicationFailure.IsConflict(outcome);
        bool invalid = outcome == InvoiceApplicationOutcome.InvalidInput;
        if (outcome == InvoiceApplicationOutcome.DependencyUnavailable)
            return "Invoicing could not confirm the result. Check the existing state before retrying any write.";

        return useCase switch
        {
            InvoiceMcpUseCase.InvoiceStatus or InvoiceMcpUseCase.InvoiceDetails when unavailable
                => "Invoice is unavailable to the signed-in biller.",
            InvoiceMcpUseCase.InvoiceStatus or InvoiceMcpUseCase.InvoiceDetails when invalid
                => "A valid invoice identifier is required.",
            InvoiceMcpUseCase.InvoiceDetails when conflict
                => "The saved invoice or verified line evidence is currently unavailable.",
            InvoiceMcpUseCase.DraftEstimate when unavailable || conflict
                => "Draft profiles are unavailable to the signed-in biller.",
            InvoiceMcpUseCase.DraftEstimate when invalid
                => "The draft does not satisfy invoice billing rules. Check the billee, due date and amounts.",
            InvoiceMcpUseCase.ReadDraft when invalid || unavailable
                => "The draft is unavailable to the signed-in biller.",
            InvoiceMcpUseCase.SaveDraft when invalid || unavailable
                => "Check the draft ID, billee and line input.",
            InvoiceMcpUseCase.SaveDraft when conflict
                => "This draft ID is already in use.",
            InvoiceMcpUseCase.Directory when invalid
                => "Check the billee profile, ID, edit version and paging input.",
            InvoiceMcpUseCase.Directory when conflict || outcome == InvoiceApplicationOutcome.StaleVersion
                => "Billee conflict: read the current record before retrying.",
            InvoiceMcpUseCase.Directory when unavailable
                => "Billee unavailable for this signed-in biller and management group.",
            InvoiceMcpUseCase.Browse when invalid
                => "Check the billee ID, page size or continuation. Restart without the continuation if it expired.",
            InvoiceMcpUseCase.IssuePreview when invalid || unavailable || conflict
                => "The selected billee or billing details are unavailable or invalid.",
            InvoiceMcpUseCase.Issue when invalid || unavailable
                => "MCP issuance is unavailable here, or the invoice or billee is invalid.",
            InvoiceMcpUseCase.Issue when outcome == InvoiceApplicationOutcome.StaleReview
                => "The invoice changed since review. Preview again and confirm the new quote; check any existing operation before choosing a new ID.",
            InvoiceMcpUseCase.Issue when outcome == InvoiceApplicationOutcome.RetryOriginalOperation
                => "Retry only with the same operation ID and identical reviewed input; do not allocate another ID.",
            InvoiceMcpUseCase.Issue when outcome == InvoiceApplicationOutcome.OperationIdInUse
                => "This operation ID is already bound to another input or cannot be verified. Check the existing operation before issuing again.",
            InvoiceMcpUseCase.Issue when outcome == InvoiceApplicationOutcome.BilleeUnavailable
                => "The selected billee is unavailable for a new invoice.",
            InvoiceMcpUseCase.Issue when conflict
                => "Issuance is not confirmed. Check the existing invoice and operation before retrying; do not issue a duplicate.",
            _ => null,
        };
    }

    internal static bool ConcealVisualFailure(ApplicationException failure)
    {
        InvoiceApplicationOutcome outcome = InvoiceApplicationFailure.Classify(failure);
        return outcome == InvoiceApplicationOutcome.InvalidInput || InvoiceApplicationFailure.IsUnavailable(outcome)
            || InvoiceApplicationFailure.IsConflict(outcome);
    }
}
