using System.Text.Json.Serialization;

namespace Niobium.Invoicing.Billees;

/// <summary>Create a directory record with the same identifier and details on exact retry.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BilleeCreateRequest(Guid BilleeId, BilleeDetails Details);

/// <summary>Replace one active directory profile using the last observed version.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BilleeUpdateRequest(Guid BilleeId, string Version, BilleeDetails Details);

/// <summary>Soft-disable one owned directory record without modifying prior invoice snapshots.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BilleeDisableRequest(Guid BilleeId, string Version);
