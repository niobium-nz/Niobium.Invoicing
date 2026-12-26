using System.Security.Cryptography;
using System.Text.Json;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Billees;

internal static class BilleeDetailsRules
{
    internal static void Validate(this BilleeDetails details)
    {
        // The same regional and address rules apply to both parties; do not create an Identity profile here.
        BillerRegistration common = new()
        {
            BusinessName = details.Name,
            BusinessID = details.BusinessID,
            Email = details.Email,
            Phone = details.Phone,
            Currency = details.Currency,
            Culture = details.Culture,
            TimeZone = details.TimeZone,
            Country = details.Country,
            AddressLine1 = details.AddressLine1,
            AddressLine2 = details.AddressLine2,
            City = details.City,
            State = details.State,
            Suburb = details.Suburb,
            Zipcode = details.Zipcode,
        };
        var errors = common.Validate();
        if (errors.Count != 0 || details.InstantMessaging is { Length: > 256 } || details.InstantMessaging?.Any(Char.IsControl) == true)
            throw new ApplicationException(InternalError.BadRequest, "Check the billee name, currency, regional format, time zone and contact details.");
    }

    // Fixed order and version: future optional fields must not change retries made under this representation.
    internal static string CreationKey(this BilleeDetails details) => "v1:" + Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { details.Name, details.Currency, details.Culture, details.TimeZone, details.BusinessID, details.Email, details.Phone,
            details.InstantMessaging, details.AddressLine1, details.AddressLine2, details.Suburb, details.City, details.State, details.Zipcode, details.Country })));

    internal static BilleeDetails From(Billee row) => new(row.Name, row.Currency, row.Culture, row.TimeZone,
        row.BusinessID, row.Email, row.Phone, row.InstantMessaging, row.AddressLine1, row.AddressLine2, row.Suburb,
        row.City, row.State, row.Zipcode, row.Country);

    internal static void Apply(this BilleeDetails details, Billee row)
    {
        row.Name = details.Name;
        row.Currency = details.Currency;
        row.Culture = details.Culture;
        row.TimeZone = details.TimeZone;
        row.BusinessID = details.BusinessID;
        row.Email = details.Email;
        row.Phone = details.Phone;
        row.InstantMessaging = details.InstantMessaging;
        row.AddressLine1 = details.AddressLine1;
        row.AddressLine2 = details.AddressLine2;
        row.Suburb = details.Suburb;
        row.City = details.City;
        row.State = details.State;
        row.Zipcode = details.Zipcode;
        row.Country = details.Country;
    }
}
