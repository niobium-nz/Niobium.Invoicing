using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Customers;

/// <summary>Full customer profile. Update replaces these fields; an omitted optional field is cleared.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CustomerDetails(string Name, string Currency, string Culture, string TimeZone,
    string? BusinessID = null, string? Email = null, string? Phone = null, string? InstantMessaging = null,
    string? AddressLine1 = null, string? AddressLine2 = null, string? Suburb = null, string? City = null,
    string? State = null, string? Zipcode = null, string? Country = null)
{
    internal void Validate()
    {
        // The same regional and address rules apply to both parties; do not create an Identity profile here.
        BillerRegistration common = new()
        {
            BusinessName = Name,
            BusinessID = BusinessID,
            Email = Email,
            Phone = Phone,
            Currency = Currency,
            Culture = Culture,
            TimeZone = TimeZone,
            Country = Country,
            AddressLine1 = AddressLine1,
            AddressLine2 = AddressLine2,
            City = City,
            State = State,
            Suburb = Suburb,
            Zipcode = Zipcode,
        };
        var errors = common.Validate();
        if (errors.Count != 0 || InstantMessaging is { Length: > 256 } || InstantMessaging?.Any(Char.IsControl) == true)
            throw new ApplicationException(InternalError.BadRequest, "Check the customer name, currency, regional format, time zone and contact details.");
    }

    // Fixed order and version: future optional fields must not change retries made under this representation.
    internal string CreationKey() => "v1:" + Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { Name, Currency, Culture, TimeZone, BusinessID, Email, Phone,
            InstantMessaging, AddressLine1, AddressLine2, Suburb, City, State, Zipcode, Country })));

    internal static CustomerDetails From(Billee row) => new(row.Name, row.Currency, row.Culture, row.TimeZone,
        row.BusinessID, row.Email, row.Phone, row.InstantMessaging, row.AddressLine1, row.AddressLine2, row.Suburb,
        row.City, row.State, row.Zipcode, row.Country);

    internal void Apply(Billee row)
    {
        row.Name = Name;
        row.Currency = Currency;
        row.Culture = Culture;
        row.TimeZone = TimeZone;
        row.BusinessID = BusinessID;
        row.Email = Email;
        row.Phone = Phone;
        row.InstantMessaging = InstantMessaging;
        row.AddressLine1 = AddressLine1;
        row.AddressLine2 = AddressLine2;
        row.Suburb = Suburb;
        row.City = City;
        row.State = State;
        row.Zipcode = Zipcode;
        row.Country = Country;
    }
}

public sealed record CustomerSummary(Guid CustomerId, string Name, string? BusinessID, string? City, string Currency, bool Disabled);
public sealed record CustomerPage(IReadOnlyList<CustomerSummary> Customers, string? NextCursor);
public sealed record CustomerRecord(Guid CustomerId, CustomerDetails Details, string Version, DateTimeOffset? DisabledAt);
public sealed record CustomerMutationReceipt(Guid CustomerId, string Version, DateTimeOffset? DisabledAt);
