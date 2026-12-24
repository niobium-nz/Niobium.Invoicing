using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Niobium.Invoicing.Authentication;
using Niobium.Finance;

namespace Niobium.Invoicing.Server;

public sealed partial class InvoiceMcpOAuthBrowser
{
    private static readonly (string Key, string Label, string Example)[] Fields =
    [
        ("BusinessName", "Business name", ""),
        ("Currency", "Currency", "NZD or AUD"),
        ("Culture", "Regional format", "en-NZ or en-AU"),
        ("TimeZone", "Time zone", "Pacific/Auckland or Australia/Sydney"),
        ("ContactName", "Contact person", ""),
        ("Phone", "Telephone", ""),
        ("Email", "Email", ""),
        ("BusinessID", "Business number", ""),
        ("AddressLine1", "Address", ""),
        ("AddressLine2", "Address line 2", ""),
        ("Suburb", "Suburb", ""),
        ("City", "City", ""),
        ("State", "State or region", ""),
        ("Zipcode", "Postal code", ""),
        ("Country", "Country code", "NZ or AU"),
        ("TaxID", "Tax registration number", ""),
        ("TaxRate", "Tax rate (%)", "15 for 15%"),
        ("TaxKind", "Tax label", ""),
        ("PaymentInstructions", "Payment instructions", ""),
    ];

    [Function(nameof(InvoiceMcpRegisterBiller))]
    public async Task<IActionResult> InvoiceMcpRegisterBiller(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "oauth/register")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        HttpResponse response = request.HttpContext.Response;
        ProtectBrowserResponse(response);
        if (transactions == null || tokens == null || registration == null || identities == null || codes == null)
            return new NotFoundResult();
        IFormCollection? form = await InvoiceMcpOAuthForm.ReadAsync(request, cancellationToken, registration: true);
        if (form == null || form.Any(f => f.Value.Count != 1 || (f.Key is not ("transaction" or "csrf" or "action")
                && !Fields.Any(field => field.Key == f.Key)))
            || !InvoiceMcpOAuthForm.TryField(form, "transaction", out string transaction)
            || !InvoiceMcpOAuthForm.TryField(form, "csrf", out string csrf)
            || !InvoiceMcpOAuthForm.TryField(form, "action", out string action) || action is not ("save" or "cancel"))
            return new BadRequestResult();
        if (transaction.Length != 43 || !request.Cookies.TryGetValue(CookiePrefix + transaction, out string? browserSecret))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        OAuthRegistration? pending = await transactions.RegistrationAsync(transaction, browserSecret, csrf,
            action == "cancel" ? RegistrationAction.Cancel : RegistrationAction.Inspect, cancellationToken);
        if (pending == null || pending.Request.Resource != tokens.Resource || codes.Resource != tokens.Resource
            || !identities.Applications.Contains(pending.Grant.ManagementGroup))
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        if (action == "cancel")
        {
            response.Cookies.Delete(CookiePrefix + transaction, BrowserCookie());
            return AuthorizationResponse(response, pending.Request, tokens.Issuer, "error", "access_denied");
        }

        BillerRegistration details = ReadDetails(form);
        Dictionary<string, string> errors = details.Validate();
        bool invalidTaxRate = errors.Remove(nameof(BillerRegistration.TaxRatePercentile));
        if (invalidTaxRate)
            errors["TaxRate"] = "Enter a percentage from 0 to 100 with up to two decimal places.";
        if (errors.Count > 0)
            return RegistrationForm(response, pending.Request, transaction, csrf, form, errors);

        // A conditional transition admits only one submission, even across different workers.
        OAuthRegistration? claimed = await transactions.RegistrationAsync(transaction, browserSecret, csrf,
            RegistrationAction.Submit, cancellationToken);
        if (claimed != pending)
            return new StatusCodeResult(StatusCodes.Status403Forbidden);
        BillerAccount account = new(pending.Grant.ManagementGroup, pending.Grant.Subject);
        RegistrationStatus result = await registration.RegisterAsync(account, details, cancellationToken);
        if (result is not (RegistrationStatus.Created or RegistrationStatus.Active))
            return ProfileFailure(result);
        return await FinishAsync(request, transaction, browserSecret, pending.Request, pending.Grant, pending.Attempt, cancellationToken);
    }

    private static BillerRegistration ReadDetails(IFormCollection form)
    {
        string? Read(string key) => form[key].ToString().Trim() is { Length: > 0 } value ? value : null;
        int Number(string key) => Int32.TryParse(Read(key), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : -1;
        int Rate()
        {
            string? value = Read("TaxRate");
            if (value == null)
                return 0;
            if (!Decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal percent)
                || percent is < 0 or > 100 || Decimal.Round(percent, 2) != percent)
                return -1;
            return (int)(percent * 100);
        }
        return new BillerRegistration
        {
            BusinessName = Read("BusinessName"), Currency = Read("Currency"), Culture = Read("Culture"), TimeZone = Read("TimeZone"),
            ContactName = Read("ContactName"), Email = Read("Email"), Phone = Read("Phone"), BusinessID = Read("BusinessID"),
            AddressLine1 = Read("AddressLine1"), AddressLine2 = Read("AddressLine2"), Suburb = Read("Suburb"), City = Read("City"),
            State = Read("State"), Zipcode = Read("Zipcode"), Country = Read("Country"), TaxID = Read("TaxID"),
            TaxRatePercentile = Rate(),
            TaxKind = Read("TaxKind") == null ? null : Number("TaxKind"), PaymentInstructions = Read("PaymentInstructions"),
        };
    }

    private static ContentResult ProfileFailure(RegistrationStatus status) => new()
    {
        StatusCode = status == RegistrationStatus.Conflict ? StatusCodes.Status409Conflict : StatusCodes.Status503ServiceUnavailable,
        ContentType = "text/html; charset=utf-8",
        Content = status == RegistrationStatus.Conflict
            ? "<h1>Billing profile conflict</h1><p>We couldn’t confirm your billing profile. Check your management group and restart from the app.</p>"
            : "<h1>Billing profile unavailable</h1><p>We couldn’t verify your registration. Please restart from the app and sign in again.</p>",
    };

    private static ContentResult RegistrationForm(HttpResponse response, OAuthAuthorizationRequest request,
        string transaction, string csrf, IFormCollection? form = null, Dictionary<string, string>? errors = null)
    {
        string origin = new Uri(request.RedirectUri).GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        string style = PageStyle(response, origin);
        StringBuilder body = new();
        body.Append($$"""
            <!doctype html>
            <html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Register as a biller | Niobium Invoicing</title>
            {{style}}
            <main><p class="brand">Niobium Invoicing</p>
            <h1>Register as a biller</h1>
            <p>Registration is free. Your billing details appear on invoices. You only need to register once.</p>
            <p>After registration, you can return to {{ConnectingAppName(new Uri(request.RedirectUri))}} to finish connecting.</p>
            {{RequestedWorkflowPermissions(request.Scope)}}
            <form method="post" action="/oauth/register">
            """);
        body.Append($"<input type=\"hidden\" name=\"transaction\" value=\"{HtmlEncoder.Default.Encode(transaction)}\">");
        body.Append($"<input type=\"hidden\" name=\"csrf\" value=\"{HtmlEncoder.Default.Encode(csrf)}\">");
        if (errors?.Count > 0)
            body.Append("<p role=\"alert\">Check the highlighted fields and try again.</p>");
        body.Append("<fieldset><legend>Billing details (required)</legend>");
        foreach (var field in Fields)
        {
            bool required = field.Key is "BusinessName" or "TimeZone" or "Currency" or "Culture";
            bool invalid = errors?.ContainsKey(field.Key) == true;
            if (field.Key == "ContactName")
                body.Append("</fieldset>").Append(Section("Contact and address", false));
            if (field.Key == "TaxID")
                body.Append("</details>").Append(Section("Tax and payment", true));
            string? selected = form?[field.Key].ToString();
            string value = HtmlEncoder.Default.Encode(selected ?? String.Empty);
            string attributes = $"name=\"{field.Key}\"" + (required ? " required" : "")
                + (invalid ? $" aria-invalid=\"true\" aria-describedby=\"{field.Key}-error\"" : "");
            body.Append($"<p><label>{field.Label}");
            if (field.Key is "Country" or "Currency" or "TaxKind")
            {
                body.Append($"<select {attributes}><option value=\"\">Choose an option</option>");
                if (field.Key == "TaxKind")
                {
                    foreach (TaxKind kind in Enum.GetValues<TaxKind>())
                        Option(((int)kind).ToString(CultureInfo.InvariantCulture), kind.ToString());
                }
                else if (field.Key == "Currency")
                {
                    Option("NZD", "NZD · New Zealand dollar");
                    Option("AUD", "AUD · Australian dollar");
                }
                else
                {
                    Option("NZ", "New Zealand");
                    Option("AU", "Australia");
                }
                body.Append("</select>");
            }
            else if (field.Key == "PaymentInstructions")
                body.Append($"<textarea {attributes} rows=\"3\" maxlength=\"2000\">{value}</textarea>");
            else
            {
                string type = field.Key switch
                {
                    "Email" => "email", "Phone" => "tel", "TaxRate" => "number", _ => "text",
                };
                string constraints = field.Key == "TaxRate" ? " min=\"0\" max=\"100\" step=\"0.01\"" : "";
                body.Append($"<input type=\"{type}\" {attributes}{constraints} placeholder=\"{field.Example}\" value=\"{value}\">");
            }
            body.Append("</label>");
            if (invalid)
                body.Append($"<span role=\"alert\" id=\"{field.Key}-error\">{HtmlEncoder.Default.Encode(errors![field.Key])}</span>");
            body.Append("</p>");

            void Option(string code, string label)
            {
                string mark = code == selected ? " selected" : "";
                body.Append($"<option value=\"{code}\"{mark}>{HtmlEncoder.Default.Encode(label)}</option>");
            }
        }

        string Section(string label, bool tax)
        {
            bool show = errors?.Keys.Any(key => (key is "TaxID" or "TaxRate" or "TaxKind" or "PaymentInstructions") == tax
                && key is not ("BusinessName" or "TimeZone" or "Currency" or "Culture")) == true;
            return $"<details{(show ? " open" : "")}><summary>{label} (optional)</summary>";
        }

        body.Append("""
            </details>
            <p><button type="submit" name="action" value="save">Register and continue</button>
            <button type="submit" name="action" value="cancel" formnovalidate>Cancel</button></p>
            </form></main></html>
            """);
        return new ContentResult { StatusCode = errors == null ? 200 : 400, ContentType = "text/html; charset=utf-8", Content = body.ToString() };
    }
}
