using System.Globalization;
using System.Net.Mail;
using System.Text.Json.Serialization;
using Niobium.Finance;

namespace Niobium.Invoicing.Authentication;

/// <summary>Both values come from a verified application-bound Identity assertion.</summary>
public sealed record BillerAccount(Guid ApplicationId, Guid UserId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BillerRegistration
{
    public string? BusinessName
    {
        get; init;
    }
    public string? Currency
    {
        get; init;
    }
    public string? Culture
    {
        get; init;
    }
    public string? TimeZone
    {
        get; init;
    }
    public string? ContactName
    {
        get; init;
    }
    public string? Phone
    {
        get; init;
    }
    public string? Email
    {
        get; init;
    }
    public string? AddressLine1
    {
        get; init;
    }
    public string? AddressLine2
    {
        get; init;
    }
    public string? City
    {
        get; init;
    }
    public string? Suburb
    {
        get; init;
    }
    public string? State
    {
        get; init;
    }
    public string? Zipcode
    {
        get; init;
    }
    public string? Country
    {
        get; init;
    }
    public string? BusinessID
    {
        get; init;
    }
    public string? TaxID
    {
        get; init;
    }
    public int TaxRatePercentile
    {
        get; init;
    }
    public int? TaxKind
    {
        get; init;
    }
    public string? PaymentInstructions
    {
        get; init;
    }

    public Dictionary<string, string> Validate()
    {
        Dictionary<string, string> errors = new(StringComparer.Ordinal);
        if (String.IsNullOrWhiteSpace(BusinessName))
            errors[nameof(BusinessName)] = "Enter a business name.";
        if (Currency is not ("NZD" or "AUD"))
            errors[nameof(Currency)] = "Choose NZD or AUD.";
        if (!String.IsNullOrWhiteSpace(Country) && Country is not ("NZ" or "AU"))
            errors[nameof(Country)] = "Choose NZ or AU.";
        if (String.IsNullOrWhiteSpace(TimeZone) || TimeZone.Length > 128 || !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out _))
            errors[nameof(TimeZone)] = "Enter a time zone such as Pacific/Auckland.";
        if (!ValidCulture(Culture))
            errors[nameof(Culture)] = "Enter a regional culture such as en-NZ.";
        if (TaxRatePercentile is < 0 or > 10000)
            errors[nameof(TaxRatePercentile)] = "Enter 0 to 10000 in hundredths of a percent.";
        if (TaxKind is int kind && !Enum.IsDefined((TaxKind)kind))
            errors[nameof(TaxKind)] = "Choose a supported tax type.";
        if (!String.IsNullOrWhiteSpace(Email) && (!MailAddress.TryCreate(Email, out MailAddress? parsed) || parsed.Address != Email))
            errors[nameof(Email)] = "Enter a single email address.";
        foreach ((string name, string? value) in new (string, string?)[]
        {
            (nameof(BusinessName), BusinessName), (nameof(BusinessID), BusinessID), (nameof(ContactName), ContactName),
            (nameof(Email), Email), (nameof(Phone), Phone), (nameof(AddressLine1), AddressLine1),
            (nameof(AddressLine2), AddressLine2), (nameof(City), City), (nameof(Suburb), Suburb),
            (nameof(State), State), (nameof(Zipcode), Zipcode), (nameof(TaxID), TaxID),
            (nameof(PaymentInstructions), PaymentInstructions),
        })
        {
            int limit = name == nameof(PaymentInstructions) ? 2000 : 256;
            if (value != null && (value.Length > limit || value.Any(c => Char.IsControl(c)
                && !(name == nameof(PaymentInstructions) && c is '\r' or '\n'))))
                errors[name] = $"Check this field and use at most {limit} characters.";
        }
        return errors;
    }

    private static bool ValidCulture(string? culture)
    {
        if (String.IsNullOrWhiteSpace(culture) || culture.Length > 48)
            return false;
        try
        {
            CultureInfo selected = CultureInfo.GetCultureInfo(culture, predefinedOnly: true);
            return !selected.IsNeutralCulture && selected.Name.Length > 0;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    public static BillerRegistration From(Biller profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new()
        {
            BusinessName = profile.BusinessName,
            Currency = profile.Currency,
            Culture = profile.Culture,
            TimeZone = profile.TimeZone,
            ContactName = profile.ContactName,
            Email = profile.Email,
            Phone = profile.Phone,
            AddressLine1 = profile.AddressLine1,
            AddressLine2 = profile.AddressLine2,
            City = profile.City,
            Suburb = profile.Suburb,
            State = profile.State,
            Country = profile.Country,
            Zipcode = profile.Zipcode,
            TaxID = profile.TaxID,
            BusinessID = profile.BusinessID,
            TaxRatePercentile = profile.TaxRatePercentile,
            TaxKind = profile.TaxKind,
            PaymentInstructions = profile.PaymentInstructions,
        };
    }
}
