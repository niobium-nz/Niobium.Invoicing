namespace Niobium.Invoicing;

/// <summary>A temporary biller-only browser capability, not a recipient invoice link.</summary>
public sealed record InvoiceHtmlLink(string Url, DateTimeOffset ExpiresAt);
