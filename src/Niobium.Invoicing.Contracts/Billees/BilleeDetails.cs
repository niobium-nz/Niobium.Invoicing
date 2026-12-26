using System.Text.Json.Serialization;

namespace Niobium.Invoicing.Billees;

/// <summary>Full billee profile. Update replaces these fields; an omitted optional field is cleared.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BilleeDetails(string Name, string Currency, string Culture, string TimeZone,
    string? BusinessID = null, string? Email = null, string? Phone = null, string? InstantMessaging = null,
    string? AddressLine1 = null, string? AddressLine2 = null, string? Suburb = null, string? City = null,
    string? State = null, string? Zipcode = null, string? Country = null);

public sealed record BilleeSummary(Guid BilleeId, string Name, string? BusinessID, string? City, string Currency, bool Disabled);
public sealed record BilleePage(IReadOnlyList<BilleeSummary> Billees, string? NextCursor);
public sealed record BilleeRecord(Guid BilleeId, BilleeDetails Details, string Version, DateTimeOffset? DisabledAt);
public sealed record BilleeMutationReceipt(Guid BilleeId, string Version, DateTimeOffset? DisabledAt);
