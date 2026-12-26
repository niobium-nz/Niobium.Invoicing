namespace Niobium.Invoicing;

/// <summary>Business/application outcomes, not provider or OAuth protocol errors.</summary>
public enum InvoiceApplicationOutcome
{
    InvalidInput,
    Forbidden,
    NotFound,
    Conflict,
    StaleVersion,
    StaleReview,
    RetryOriginalOperation,
    UncertainOperation,
    OperationIdInUse,
    BilleeUnavailable,
    DependencyUnavailable,
    Unrecognized,
}

/// <summary>Classifies shared ApplicationException codes and explicitly tagged application conflicts.</summary>
public static class InvoiceApplicationFailure
{
    // This marker is internal exception metadata, not the framework Reference field
    // (which the shared HTTP middleware serializes). No identity or data is stored.
    private const string OutcomeMarker = "Niobium.Invoicing.ApplicationOutcome";

    public static InvoiceApplicationOutcome Classify(ApplicationException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (failure.ErrorCode == InternalError.Conflict && failure.Data[OutcomeMarker] is InvoiceApplicationOutcome tagged
            && IsTaggedConflict(tagged))
            return tagged;

        return failure.ErrorCode switch
        {
            InternalError.BadRequest => InvoiceApplicationOutcome.InvalidInput,
            InternalError.Forbidden => InvoiceApplicationOutcome.Forbidden,
            InternalError.NotFound => InvoiceApplicationOutcome.NotFound,
            InternalError.Conflict => InvoiceApplicationOutcome.Conflict,
            InternalError.PreconditionFailed => InvoiceApplicationOutcome.StaleVersion,
            InternalError.InternalServerError or InternalError.BadGateway or InternalError.ServiceUnavailable
                or InternalError.GatewayTimeout or InternalError.NetworkFailure or InternalError.RequestTimeout
                => InvoiceApplicationOutcome.DependencyUnavailable,
            _ => InvoiceApplicationOutcome.Unrecognized,
        };
    }

    public static bool IsUnavailable(InvoiceApplicationOutcome outcome)
        => outcome is InvoiceApplicationOutcome.Forbidden or InvoiceApplicationOutcome.NotFound;

    public static bool IsConflict(InvoiceApplicationOutcome outcome)
        => outcome == InvoiceApplicationOutcome.Conflict || IsTaggedConflict(outcome);

    internal static ApplicationException Conflict(InvoiceApplicationOutcome outcome, string internalMessage)
    {
        if (!IsTaggedConflict(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        ApplicationException failure = new(InternalError.Conflict, internalMessage);
        failure.Data[OutcomeMarker] = outcome;
        return failure;
    }

    private static bool IsTaggedConflict(InvoiceApplicationOutcome outcome)
        => outcome is InvoiceApplicationOutcome.StaleReview or InvoiceApplicationOutcome.RetryOriginalOperation
            or InvoiceApplicationOutcome.UncertainOperation or InvoiceApplicationOutcome.OperationIdInUse
            or InvoiceApplicationOutcome.BilleeUnavailable;
}
