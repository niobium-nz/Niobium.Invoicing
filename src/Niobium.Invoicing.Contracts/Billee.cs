namespace Niobium.Invoicing;

/// <summary>
/// Billee data scoped to a biller and copied into invoice snapshots.
/// </summary>
public class Billee : ITrackable
{
    /// <summary>
    /// Owning biller identifier, mapped to the table partition key.
    /// </summary>
    [EntityKey(EntityKeyKind.PartitionKey)]
    public Guid Biller
    {
        get; set;
    }

    /// <summary>
    /// Billee identifier within the biller partition, mapped to the row key.
    /// </summary>
    [EntityKey(EntityKeyKind.RowKey)]
    public Guid ID
    {
        get; set;
    }

    /// <summary>
    /// Storage modification timestamp, distinct from Created.
    /// </summary>
    [EntityKey(EntityKeyKind.Timestamp)]
    public DateTimeOffset? Timestamp
    {
        get; set;
    }

    /// <summary>
    /// Optional storage ETag for precondition-aware repository operations.
    /// </summary>
    [EntityKey(EntityKeyKind.ETag)]
    public string? ETag
    {
        get; set;
    }

    /// <summary>
    /// Optional creation time; populated by the framework on create when absent.
    /// </summary>
    public DateTimeOffset? Created
    {
        get; set;
    }

    /// <summary>UTC time of soft-disablement. A missing value on existing rows means active.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? DisabledAt
    {
        get; set;
    }

    /// <summary>ETag on which an in-progress conditional disable won. Allows retry before the private stop is confirmed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DisableRequestVersion
    {
        get; set;
    }

    /// <summary>Immutable fingerprint of the initial MCP create instruction; absent on older rows.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CreationFingerprint
    {
        get; set;
    }

    /// <summary>Verified actor responsible for the last directory mutation (absent on older rows).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? DirectoryActor
    {
        get; set;
    }

    /// <summary>
    /// First postal-address line.
    /// </summary>
    public string? AddressLine1
    {
        get; set;
    }

    /// <summary>
    /// Optional second postal-address line.
    /// </summary>
    public string? AddressLine2
    {
        get; set;
    }

    /// <summary>
    /// Optional postal suburb or locality.
    /// </summary>
    public string? Suburb
    {
        get; set;
    }

    /// <summary>
    /// Optional business identifier copied into invoices.
    /// </summary>
    public string? BusinessID
    {
        get; set;
    }

    /// <summary>
    /// Billee display name copied to new invoices and notification destination display name.
    /// </summary>
    public required string Name
    {
        get; set;
    }

    /// <summary>
    /// Optional postal city.
    /// </summary>
    public string? City
    {
        get; set;
    }

    /// <summary>
    /// Optional postal state or region.
    /// </summary>
    public string? State
    {
        get; set;
    }

    /// <summary>
    /// Optional country code; invoice rendering parses it to a country name.
    /// </summary>
    public string? Country
    {
        get; set;
    }

    /// <summary>
    /// Optional invoice recipient address; blank causes EmailFlow to skip enqueueing.
    /// </summary>
    public string? Email
    {
        get; set;
    }

    /// <summary>
    /// Optional billee messaging contact; unused by current invoice flows.
    /// </summary>
    public string? InstantMessaging
    {
        get; set;
    }

    /// <summary>
    /// Optional billee telephone contact; not copied into invoice biller contact fields.
    /// </summary>
    public string? Phone
    {
        get; set;
    }

    /// <summary>
    /// Optional postal code.
    /// </summary>
    public string? Zipcode
    {
        get; set;
    }

    /// <summary>
    /// Culture name used for invoice date formatting, for example en-NZ.
    /// </summary>
    public required string Culture
    {
        get; set;
    }

    /// <summary>
    /// BuildNew copies this currency to the invoice totals. Core validates the biller and billee
    /// currencies for a new invoice and checks item currencies against the invoice.
    /// </summary>
    public required string Currency
    {
        get; set;
    }

    /// <summary>
    /// IANA timezone used for invoice dates, for example Pacific/Auckland.
    /// </summary>
    public required string TimeZone
    {
        get; set;
    }

    /// <summary>
    /// Formats the owning biller as the billee-table partition key.
    /// </summary>
    /// <param name="biller">Issuing biller identifier.</param>
    /// <returns>The GUID key using the active Niobium GUID-format convention.</returns>
    public static string BuildPartitionKey(Guid biller)
    {
        return biller.ToKey();
    }

    /// <summary>
    /// Formats a billee identifier as its table row key.
    /// </summary>
    /// <param name="billee">Billee identifier within the owning biller partition.</param>
    /// <returns>The GUID key using the active Niobium GUID-format convention.</returns>
    public static string BuildRowKey(Guid billee)
    {
        return billee.ToKey();
    }
}
