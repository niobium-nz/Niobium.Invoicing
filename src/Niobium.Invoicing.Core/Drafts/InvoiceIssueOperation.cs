using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Drafts;

/// <summary>Durable ownership, approved quote and result of one biller-initiated MCP issue operation.</summary>
public sealed class InvoiceIssueOperation
{
    private const int LegacyLineIdsVersion = 1;
    private const int CurrentVersion = 2;
    private const int OrderedLineIdOffset = 1001;
    private const int MaximumQuoteCharacters = 8192;
    private static readonly JsonSerializerOptions Codec = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };

    [EntityKey(EntityKeyKind.PartitionKey)]
    public Guid Biller
    {
        get; private init;
    }

    [EntityKey(EntityKeyKind.RowKey)]
    public Guid OperationId
    {
        get; private init;
    }

    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get; private init;
    }

    public Guid ManagementGroup
    {
        get; private init;
    }
    public Guid Actor
    {
        get; private init;
    }
    public long InvoiceId
    {
        get; private init;
    }
    public int Attempt
    {
        get; private init;
    }
    public int Version
    {
        get; private init;
    }
    public bool Completed
    {
        get; private init;
    }
    public string InputRevision
    {
        get; private init;
    } = "";
    public string ReviewedQuote
    {
        get; private init;
    } = "";

    public static StorageKey Key(Guid biller, Guid id) => new(biller.ToString("D"), id.ToString("D"));

    internal static InvoiceIssueOperation Begin(Guid biller, Guid group, Guid actor, Guid id, long candidate,
        string inputRevision, InvoiceIssueQuote quote)
    {
        string data = JsonSerializer.Serialize(quote, Codec);
        if (data.Length > MaximumQuoteCharacters)
            throw new ApplicationException(InternalError.BadRequest, "The reviewed quote exceeds the supported size.");

        return new()
        {
            Biller = biller,
            OperationId = id,
            ManagementGroup = group,
            Actor = actor,
            InvoiceId = candidate,
            Version = CurrentVersion,
            InputRevision = inputRevision,
            ReviewedQuote = data,
        };
    }

    internal static string ContentRevision(InvoiceIssueInput input, string quoteRevision)
        => Revision(new
        {
            input,
            quoteRevision
        });

    internal static string ReviewRevision(Guid biller, Guid group, InvoiceIssueInput input, InvoiceIssueQuote quote,
        Invoice document)
        => Revision(new
        {
            biller,
            group,
            input,
            quote,
            // Only fields copied onto the final commercial document. Never include the new
            // invoice ID/reference, server-generated issue time or an unreviewed default due date.
            document.BillerName,
            document.BillerBusinessID,
            document.BillerTaxID,
            document.BillerLogo,
            document.BillerAddressLine1,
            document.BillerAddressLine2,
            document.BillerAddressSuburb,
            document.BillerAddressCity,
            document.BillerAddressState,
            document.BillerAddressZipcode,
            document.BillerAddressCountry,
            document.ContactName,
            document.ContactEmailAddress,
            document.ContactPhoneNumber,
            document.BilleeBusinessID,
            document.BilleeAddressLine1,
            document.BilleeAddressLine2,
            document.BilleeAddressSuburb,
            document.BilleeAddressCity,
            document.BilleeAddressState,
            document.BilleeAddressZipcode,
            document.BilleeAddressCountry,
            document.RecipientEmail,
            document.TimeZone,
            document.Culture,
            document.Template,
            document.TaxRatePercentile,
            document.TaxKind
        });

    private static string Revision<T>(T value)
        => "v1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Codec))));

    internal static bool IsReviewRevision(string? value) =>
        value is { Length: 67 } && value.StartsWith("v1:", StringComparison.Ordinal)
        && value.AsSpan(3).ContainsOnlyUppercaseHex();

    internal void Verify(Guid biller, Guid group, Guid actor, Guid id, string inputRevision)
    {
        if (Biller != biller || ManagementGroup != group || Actor != actor || OperationId != id)
            throw new ApplicationException(InternalError.NotFound, "This issue operation is unavailable.");
        if (Version is not (LegacyLineIdsVersion or CurrentVersion) || InvoiceId <= 0 || Attempt < 0 || InputRevision != inputRevision)
            throw Conflict("This operation ID is already assigned to another request or is not supported.");
    }

    internal static long OrderedLineId(int zeroBasedPosition, int lineCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(zeroBasedPosition);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lineCount, InvoiceDraftPreviewFlow.MaximumLines);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(zeroBasedPosition, lineCount);
        // Keeping all representations four digits lets Azure Table's ordinal row-key order,
        // the existing notification sort and numerical history agree without changing those contracts.
        return lineCount < 10 ? zeroBasedPosition + 1L : OrderedLineIdOffset + zeroBasedPosition;
    }

    internal long LineId(int zeroBasedPosition, int lineCount) => Version switch
    {
        LegacyLineIdsVersion => zeroBasedPosition + 1L,
        CurrentVersion => OrderedLineId(zeroBasedPosition, lineCount),
        _ => throw Conflict("The stored invoice line representation is not supported."),
    };

    internal InvoiceIssueOperation NextCandidate(int maximumSlots)
    {
        if (Completed || Attempt >= maximumSlots - 1 || InvoiceId <= 1)
            throw Conflict("This operation has no free invoice slot.");
        return Copy(InvoiceId - 1, Attempt + 1, completed: false);
    }

    internal InvoiceIssueOperation MarkCompleted() => Copy(InvoiceId, Attempt, completed: true);

    private InvoiceIssueOperation Copy(long candidate, int attempt, bool completed) => new()
    {
        Biller = Biller,
        ManagementGroup = ManagementGroup,
        Actor = Actor,
        OperationId = OperationId,
        ETag = ETag,
        InvoiceId = candidate,
        Attempt = attempt,
        Completed = completed,
        Version = Version,
        InputRevision = InputRevision,
        ReviewedQuote = ReviewedQuote,
    };

    internal bool IsSameAllocation(InvoiceIssueOperation other)
        => Biller == other.Biller && ManagementGroup == other.ManagementGroup && Actor == other.Actor
            && OperationId == other.OperationId && InvoiceId == other.InvoiceId && Attempt == other.Attempt
            && InputRevision == other.InputRevision && ReviewedQuote == other.ReviewedQuote && Version == other.Version;

    internal InvoiceIssueReceipt ReadReceipt()
    {
        if (!Completed || String.IsNullOrEmpty(ReviewedQuote) || ReviewedQuote.Length > MaximumQuoteCharacters)
            throw Conflict("A valid completed issuance receipt is required.");
        try
        {
            InvoiceIssueQuote? quote = JsonSerializer.Deserialize<InvoiceIssueQuote>(ReviewedQuote, Codec);
            return quote is { CustomerId: var customer } && customer != Guid.Empty && IsReviewRevision(quote.ReviewRevision)
                ? new(InvoiceId, quote)
                : throw Conflict("Stored issuance receipt is unavailable.");
        }
        catch (JsonException)
        {
            throw Conflict("Stored issuance receipt is unavailable.");
        }
    }

    internal void RequireVersion()
    {
        if (String.IsNullOrWhiteSpace(ETag) || ETag == "*")
            throw Conflict("Cannot change the operation checkpoint without its saved version.");
    }

    internal static bool IsWriteConflict(Exception failure) => failure is RequestFailedException { Status: 409 or 412 }
        or HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed };
    private static ApplicationException Conflict(string message) => new(InternalError.Conflict, message);
}

file static class IssueRevisionCharacters
{
    internal static bool ContainsOnlyUppercaseHex(this ReadOnlySpan<char> value)
    {
        foreach (char ch in value)
            if (ch is not (>= '0' and <= '9' or >= 'A' and <= 'F'))
                return false;
        return true;
    }
}
