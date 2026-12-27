using System.Globalization;
using Niobium.Profile;

namespace Niobium.Invoicing;

/// <summary>
/// Persisted invoice snapshot with biller/billee details, amounts and enqueue-related delivery
/// metadata.
/// </summary>
public partial class Invoice
{
    /// <summary>
    /// Maximum characters retained in generated payment particulars.
    /// </summary>
    private const int ParticularsMaxLength = 12;
    /// <summary>
    /// Maximum trailing characters retained in the generated payment reference.
    /// </summary>
    private const int ReferenceMaxLength = 12;
    private const string PreparedFingerprintPrefix = "v1:";
    private const string ExactNotificationFingerprintPrefix = "v2:";

    /// <summary>
    /// Issuing business identifier and table partition key.
    /// </summary>
    [EntityKey(EntityKeyKind.PartitionKey)]
    public required Guid Biller
    {
        get; set;
    }

    /// <summary>
    /// Issue instant encoded in the consumer-supplied reverse-millisecond invoice ID; mapped to the row
    /// key.
    /// </summary>
    [EntityKey(EntityKeyKind.RowKey)]
    public required DateTimeOffset Created
    {
        get; set;
    }

    /// <summary>
    /// Storage modification timestamp, distinct from issue time.
    /// </summary>
    [EntityKey(EntityKeyKind.Timestamp)]
    public DateTimeOffset? Timestamp
    {
        get; set;
    }

    /// <summary>
    /// Optional storage ETag; force-save does not use it as an update precondition.
    /// </summary>
    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get; set;
    }

    /// <summary>
    /// Invoicing management-group identifier copied from the biller profile; not part of the table key.
    /// </summary>
    public required Guid Tenant
    {
        get; set;
    }

    /// <summary>
    /// Biller logo reference captured when the invoice is built.
    /// </summary>
    public string? BillerLogo
    {
        get; set;
    }

    /// <summary>
    /// Biller business display name captured when the invoice is built.
    /// </summary>
    public required string BillerName
    {
        get; set;
    }

    /// <summary>
    /// Biller first address line snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressLine1
    {
        get; set;
    }

    /// <summary>
    /// Biller second address line snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressLine2
    {
        get; set;
    }

    /// <summary>
    /// Biller suburb/locality snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressSuburb
    {
        get; set;
    }

    /// <summary>
    /// Biller city snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressCity
    {
        get; set;
    }

    /// <summary>
    /// Biller state/region snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressState
    {
        get; set;
    }

    /// <summary>
    /// Biller country code snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressCountry
    {
        get; set;
    }

    /// <summary>
    /// Biller postal code snapshot copied when the invoice is built.
    /// </summary>
    public string? BillerAddressZipcode
    {
        get; set;
    }

    /// <summary>
    /// Optional biller business identifier snapshot.
    /// </summary>
    public string? BillerBusinessID
    {
        get; set;
    }

    /// <summary>
    /// Optional biller tax registration identifier snapshot.
    /// </summary>
    public string? BillerTaxID
    {
        get; set;
    }

    /// <summary>
    /// Billee identifier captured from the billee; no storage foreign key enforces this relationship.
    /// </summary>
    public required Guid Billee
    {
        get; set;
    }

    /// <summary>
    /// Billee display name snapshot used in the invoice and notification.
    /// </summary>
    public required string BilleeName
    {
        get; set;
    }

    /// <summary>
    /// Billee first address line snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressLine1
    {
        get; set;
    }

    /// <summary>
    /// Billee second address line snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressLine2
    {
        get; set;
    }

    /// <summary>
    /// Billee suburb/locality snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressSuburb
    {
        get; set;
    }

    /// <summary>
    /// Billee city snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressCity
    {
        get; set;
    }

    /// <summary>
    /// Billee state/region snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressState
    {
        get; set;
    }

    /// <summary>
    /// Billee country code snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressCountry
    {
        get; set;
    }

    /// <summary>
    /// Billee postal code snapshot copied when the invoice is built.
    /// </summary>
    public string? BilleeAddressZipcode
    {
        get; set;
    }

    /// <summary>
    /// Optional billee business identifier snapshot.
    /// </summary>
    public string? BilleeBusinessID
    {
        get; set;
    }

    /// <summary>
    /// Defaults to the uppercased billee name with LIMITED and spaces removed, truncated to 12 characters.
    /// A supplied override is trimmed and may clear the value.
    /// </summary>
    public string? Particulars
    {
        get; set;
    }

    /// <summary>
    /// Defaults to the last 12 characters of the invoice identifier, or the full ID if shorter.
    /// A supplied override is trimmed and may clear the value.
    /// </summary>
    public string? Reference
    {
        get; set;
    }

    /// <summary>
    /// Numeric InvoiceCycle used only for billing-period presentation; it does not schedule recurring
    /// invoices.
    /// </summary>
    public int InvoiceCycle
    {
        get; set;
    }

    /// <summary>
    /// Optional start instant used for daily, monthly, annual or range presentation.
    /// </summary>
    public DateTimeOffset? BillingPeriodStartDay
    {
        get; set;
    }

    /// <summary>
    /// Optional end instant used only for custom-range presentation.
    /// </summary>
    public DateTimeOffset? BillingPeriodEndDay
    {
        get; set;
    }

    /// <summary>
    /// Currency code for displaying the subtotal, initially copied from the billee.
    /// </summary>
    public required string SubtotalCurrency
    {
        get; set;
    }

    /// <summary>
    /// Stored sum of unit-price cents multiplied by integer quantities, before invoice-level tax.
    /// </summary>
    public long SubtotalCents
    {
        get; set;
    }

    /// <summary>
    /// Currency code for displaying tax, initially copied from the billee.
    /// </summary>
    public required string TaxCurrency
    {
        get; set;
    }

    /// <summary>
    /// Stored invoice-level tax rounded to whole cents using midpoint-to-even.
    /// </summary>
    public long TaxCents
    {
        get; set;
    }

    /// <summary>
    /// Biller tax rate in hundredths of one percent; 1500 means 15%.
    /// </summary>
    public int TaxRatePercentile
    {
        get; set;
    }

    /// <summary>
    /// Optional numeric Niobium.Finance.TaxKind used as a display label.
    /// </summary>
    public int? TaxKind
    {
        get; set;
    }

    /// <summary>
    /// Currency code for the grand total, settlement and due display, initially copied from the billee.
    /// </summary>
    public required string GrandTotalCurrency
    {
        get; set;
    }

    /// <summary>
    /// Stored subtotal plus tax in cents; the displayed final total includes tax.
    /// </summary>
    public long GrandTotalCents
    {
        get; set;
    }

    /// <summary>
    /// BuildNew sets UTC now plus seven days. A null request preserves the stored due date.
    /// A frozen legacy invoice can still have no due date.
    /// </summary>
    public DateTimeOffset? DueBy
    {
        get; set;
    }

    /// <summary>
    /// Biller contact person snapshot.
    /// </summary>
    public string? ContactName
    {
        get; set;
    }

    /// <summary>
    /// Biller contact telephone snapshot.
    /// </summary>
    public string? ContactPhoneNumber
    {
        get; set;
    }

    /// <summary>
    /// Biller contact email snapshot, not the notification destination.
    /// </summary>
    public string? ContactEmailAddress
    {
        get; set;
    }

    /// <summary>
    /// Optional request terms, trimmed during update.
    /// </summary>
    public string? Terms
    {
        get; set;
    }

    /// <summary>
    /// Payment text from the original profile snapshot when the request omits the override.
    /// A supplied override is trimmed and a blank value clears it.
    /// </summary>
    public string? PaymentInstructions
    {
        get; set;
    }

    /// <summary>
    /// Billee IANA timezone captured for invoice date presentation.
    /// </summary>
    public required string TimeZone
    {
        get; set;
    }

    /// <summary>
    /// Billee culture name captured for invoice date presentation.
    /// </summary>
    public required string Culture
    {
        get; set;
    }

    /// <summary>
    /// Captured billee email address; a blank value skips notification enqueueing.
    /// </summary>
    public string? RecipientEmail
    {
        get; set;
    }

    /// <summary>
    /// Reported settlement in cents. Nonzero amounts must use the invoice currency.
    /// Once manual payments exist, this is the opening amount. Live balances use committed postings.
    /// </summary>
    public long SettledCents
    {
        get; set;
    }

    /// <summary>
    /// UTC time recorded after notification enqueueing succeeds and this invoice is saved; not
    /// recipient-delivery confirmation.
    /// </summary>
    public DateTimeOffset? Delivered
    {
        get; set;
    }

    /// <summary>
    /// Legacy invoice-link token preserved on resend. Managed links leave this column empty
    /// and use the digest, generation and validity interval committed in lifecycle data.
    /// </summary>
    public string? Token
    {
        get; set;
    }

    /// <summary>
    /// Copied profile template reference; current HTML rendering ignores it in favor of the embedded
    /// template.
    /// </summary>
    public string? Template
    {
        get; set;
    }

    /// <summary>Optional versioned Table Storage preparation state; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceState
    {
        get;
        set;
    }

    /// <summary>Fingerprint of the prepared or frozen invoice and items; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceFingerprint
    {
        get;
        set;
    }

    /// <summary>Reports whether the frozen email uses exact-cent amount formatting.</summary>
    public bool UsesExactNotificationFormat()
        => IssuanceFingerprint?.StartsWith(ExactNotificationFingerprintPrefix, StringComparison.Ordinal) == true;

    /// <summary>Checks the saved preparation or notification fingerprint against current invoice content.</summary>
    public bool MatchesIssuanceFingerprint(string preparedFingerprint)
        => IssuanceFingerprint == preparedFingerprint
            || (UsesExactNotificationFormat() && IsPreparedFingerprint(preparedFingerprint)
                && IssuanceFingerprint == ExactNotificationFingerprint(preparedFingerprint));

    /// <summary>Records the formatting version with the frozen invoice and item fingerprint.</summary>
    public void ReferenceExactNotificationFormat(string preparedFingerprint)
    {
        if (!IsPreparedFingerprint(preparedFingerprint))
            throw new ArgumentException("A valid preparation fingerprint is required.", nameof(preparedFingerprint));

        IssuanceFingerprint = ExactNotificationFingerprint(preparedFingerprint);
    }

    private static bool IsPreparedFingerprint(string fingerprint)
        => fingerprint.Length == PreparedFingerprintPrefix.Length + 64
            && fingerprint.StartsWith(PreparedFingerprintPrefix, StringComparison.Ordinal);

    private static string ExactNotificationFingerprint(string fingerprint)
        => ExactNotificationFingerprintPrefix + fingerprint[PreparedFingerprintPrefix.Length..];

    /// <summary>Owner of an in-progress item preparation; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceOperation
    {
        get;
        set;
    }

    /// <summary>Durable identity of the MCP operation that created this invoice; never an API field.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? McpIssueOperation
    {
        get;
        private set;
    }

    /// <summary>Associate a new invoice with its server-owned issuance operation. A claimed document cannot change owners.</summary>
    public void ClaimMcpOperation(Guid operationId)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("An issuance operation is required.", nameof(operationId));
        string key = operationId.ToString("D");
        if (McpIssueOperation != null && McpIssueOperation != key)
            throw new InvalidOperationException("The invoice is already associated with a different issuance operation.");
        McpIssueOperation = key;
    }

    /// <summary>Recognize this exact biller, management group, invoice ID and persisted operation, never merely a matching row key.</summary>
    public bool OwnedByMcpOperation(Guid biller, Guid group, long invoiceId, Guid operationId)
        => operationId != Guid.Empty && Biller == biller && Tenant == group && GetID() == invoiceId
            && McpIssueOperation == operationId.ToString("D");

    /// <summary>Original particulars default used for null request values; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceDefaultParticulars
    {
        get;
        set;
    }

    /// <summary>Original reference default used for null request values; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceDefaultReference
    {
        get;
        set;
    }

    /// <summary>Original payment instructions default used for null request values; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceDefaultPaymentInstructions
    {
        get;
        set;
    }

    /// <summary>Invoice link endpoint captured before enqueue to keep replays stable; excluded from JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IssuanceNotificationEndpoint
    {
        get;
        set;
    }

    /// <summary>
    /// Encodes this invoice issue instant as its reverse-millisecond identifier.
    /// </summary>
    /// <seealso cref="ParseID(DateTimeOffset)"/>
    /// <returns>The identifier derived from Created.</returns>
    public long GetID()
    {
        return ParseID(Created);
    }

    /// <summary>
    /// Converts the stored issue instant to the requested display timezone.
    /// </summary>
    /// <param name="timeZoneInfo">Timezone for presenting the stored issue instant.</param>
    /// <returns>The same instant expressed in the supplied timezone.</returns>
    public DateTimeOffset GetCreated(TimeZoneInfo timeZoneInfo)
    {
        return Created.ToLocal(timeZoneInfo);
    }

    /// <summary>
    /// Combines this invoice identifier and biller for message identity and references.
    /// </summary>
    /// <returns>The invoiceID@biller string.</returns>
    public string GetFullID()
    {
        return BuildFullID(Biller, GetID());
    }

    /// <summary>
    /// Combines the invoice identifier and biller into a full reference.
    /// </summary>
    /// <param name="biller">Issuing biller identifier.</param>
    /// <param name="id">Invoice identifier in reverse Unix milliseconds.</param>
    /// <returns>The invoiceID@biller string.</returns>
    public static string BuildFullID(Guid biller, long id)
    {
        return BuildFullID(biller.ToString(), id.ToString());
    }

    /// <summary>Reads a canonical full invoice reference produced by <see cref="BuildFullID(Guid, long)"/>.</summary>
    public static bool TryParseFullID(string? value, out Guid biller, out long id)
    {
        biller = Guid.Empty;
        id = 0;
        if (value is not { Length: >= 38 and <= 56 })
            return false;
        int separator = value.IndexOf('@');
        if (separator < 1
            || !long.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out long invoice)
            || invoice <= 0
            || !Guid.TryParseExact(value.AsSpan(separator + 1), "D", out Guid issuer)
            || issuer == Guid.Empty
            || value != BuildFullID(issuer, invoice))
            return false;
        biller = issuer;
        id = invoice;
        return true;
    }

    /// <summary>
    /// Combines string keys into the full invoice reference format.
    /// </summary>
    /// <param name="partitionKey">Biller partition-key text.</param>
    /// <param name="rowKey">Invoice identifier text.</param>
    /// <returns>The rowKey@partitionKey string; inputs are not validated or normalized.</returns>
    public static string BuildFullID(string partitionKey, string rowKey)
    {
        return $"{rowKey}@{partitionKey}";
    }

    /// <summary>
    /// Encodes an issue instant using Niobium reverse Unix milliseconds.
    /// </summary>
    /// <param name="created">Issue instant to encode.</param>
    /// <returns>The active reverse-timestamp anchor minus the instant in Unix milliseconds.</returns>
    /// <remarks>
    /// The matched default anchor is 2100-01-01 UTC; this is not an ordinary Unix timestamp.
    /// </remarks>
    public static long ParseID(DateTimeOffset created)
    {
        return created.ToReverseUnixTimeMilliseconds();
    }

    /// <summary>
    /// Decodes a reverse-millisecond invoice identifier into its issue instant.
    /// </summary>
    /// <param name="id">Invoice identifier in reverse Unix milliseconds.</param>
    /// <returns>The issue instant represented by the identifier.</returns>
    /// <remarks>
    /// Uses the active Niobium reverse-timestamp convention; no recency validation is performed here.
    /// </remarks>
    public static DateTimeOffset ParseID(long id)
    {
        return DateTimeOffsetExtensions.FromReverseUnixTimeMilliseconds(id);
    }

    /// <summary>
    /// Formats a biller as the invoice-table partition key.
    /// </summary>
    /// <param name="biller">Issuing biller identifier.</param>
    /// <returns>The standard hyphenated GUID string.</returns>
    public static string BuildPartitionKey(Guid biller)
    {
        return biller.ToString();
    }

    /// <summary>
    /// Formats an encoded invoice identifier for the table row key.
    /// </summary>
    /// <param name="id">Invoice identifier in reverse Unix milliseconds.</param>
    /// <returns>Decimal identifier text left-padded to at least 12 characters.</returns>
    public static string BuildRowKey(long id)
    {
        return id.ToReverseUnixTimestamp();
    }

    /// <summary>
    /// Builds an invoice snapshot from the supplied issuer and billee profiles.
    /// </summary>
    /// <param name="id">Invoice identifier in reverse Unix milliseconds.</param>
    /// <param name="biller">Issuer profile whose identity, contact and tax fields are copied.</param>
    /// <param name="billee">Billee snapshot whose identity and presentation settings are copied.</param>
    /// <returns>An unsaved invoice with generated payment references and a seven-day due-date default.</returns>
    /// <remarks>
    /// Copies tax/contact data from the biller and currency/culture/timezone from the billee. Totals and
    /// settlement retain their initial values until preparation. A null request preserves the due date
    /// and inherits the original payment instructions.
    /// </remarks>
    public static Invoice BuildNew(long id, Biller biller, Billee billee)
    {
        Invoice result = new()
        {
            Created = Invoice.ParseID(id),

            Biller = biller.GetUser(),
            Tenant = biller.GetTenant(),
            BillerAddressLine1 = biller.AddressLine1,
            BillerAddressLine2 = biller.AddressLine2,
            BillerAddressSuburb = biller.Suburb,
            BillerAddressCity = biller.City,
            BillerAddressState = biller.State,
            BillerAddressCountry = biller.Country,
            BillerAddressZipcode = biller.Zipcode,
            BillerName = biller.BusinessName,
            BillerBusinessID = biller.BusinessID,
            BillerLogo = biller.Logo,
            BillerTaxID = biller.TaxID,
            ContactName = biller.ContactName,
            ContactEmailAddress = biller.Email,
            ContactPhoneNumber = biller.Phone,
            PaymentInstructions = biller.PaymentInstructions,
            TaxKind = biller.TaxKind,
            TaxRatePercentile = biller.TaxRatePercentile,
            Template = biller.Template,

            Billee = billee.ID,
            BilleeName = billee.Name,
            BilleeBusinessID = billee.BusinessID,
            BilleeAddressLine1 = billee.AddressLine1,
            BilleeAddressLine2 = billee.AddressLine2,
            BilleeAddressSuburb = billee.Suburb,
            BilleeAddressState = billee.State,
            BilleeAddressCountry = billee.Country,
            BilleeAddressCity = billee.City,
            BilleeAddressZipcode = billee.Zipcode,
            RecipientEmail = billee.Email,
            GrandTotalCurrency = billee.Currency,
            SubtotalCurrency = billee.Currency,
            TaxCurrency = billee.Currency,
            TimeZone = billee.TimeZone,
            Culture = billee.Culture,

            Particulars = billee.Name.ToUpperInvariant()
                            .Replace("LIMITED", string.Empty)
                            .Replace(" ", string.Empty),

            DueBy = DateTimeOffset.UtcNow.AddDays(7),
        };

        result.Reference = result.GetID().ToString();

        if (result.Reference.Length > ReferenceMaxLength)
        {
            result.Reference = result.Reference.Substring(result.Reference.Length - ReferenceMaxLength, ReferenceMaxLength);
        }

        if (result.Particulars.Length > ParticularsMaxLength)
        {
            result.Particulars = result.Particulars[..ParticularsMaxLength];
        }

        return result;
    }
}
