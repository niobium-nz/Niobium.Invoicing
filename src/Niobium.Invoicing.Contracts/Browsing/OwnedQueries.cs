using System.Text.Json.Serialization;

namespace Niobium.Invoicing.Browsing;

/// <summary>Application query inputs; biller and management group are derived from the authenticated caller.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BilleeDirectoryQuery(int Limit = 25, string? Cursor = null, string? Name = null,
    bool IncludeDisabled = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BilleeLookupQuery(Guid BilleeId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceDirectoryQuery(Guid? BilleeId = null, int? PageSize = null, string? Continuation = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceLookupQuery(long InvoiceId);
