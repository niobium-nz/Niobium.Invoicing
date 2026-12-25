using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Niobium.Invoicing.Server;

internal static class InvoiceMcpOAuthForm
{
    private const int MaxBody = 16 * 1024;
    private static readonly FormOptions RequestForm = new()
    {
        BufferBody = true,
        BufferBodyLengthLimit = MaxBody,
        ValueCountLimit = 8,
        KeyLengthLimit = 128,
        ValueLengthLimit = 4096,
    };

    private static readonly FormOptions TokenForm = new()
    {
        BufferBody = true,
        BufferBodyLengthLimit = MaxBody,
        ValueCountLimit = 10,
        KeyLengthLimit = 128,
        ValueLengthLimit = 8192,
    };

    private static readonly FormOptions RegistrationForm = new()
    {
        BufferBody = true, BufferBodyLengthLimit = MaxBody, ValueCountLimit = 24,
        KeyLengthLimit = 64, ValueLengthLimit = 4096,
    };

    internal static async Task<IFormCollection?> ReadAsync(HttpRequest request, CancellationToken cancellationToken, bool registration = false, bool tokenRequest = false)
    {
        if (request.QueryString.HasValue || request.ContentLength is > MaxBody
            || (request.Body.CanSeek && request.Body.Length > MaxBody)
            || !MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? content)
            || !String.Equals(content.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || (!String.IsNullOrEmpty(content.CharSet) && !String.Equals(content.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
            return null;
        try
        {
            return await request.ReadFormAsync(registration ? RegistrationForm : tokenRequest ? TokenForm : RequestForm, cancellationToken);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or BadHttpRequestException)
        {
            return null;
        }
    }

    internal static bool TryField(IFormCollection form, string name, out string value)
    {
        value = String.Empty;
        if (!ContainsField(form, name) || !form.TryGetValue(name, out var entries) || entries.Count != 1 || String.IsNullOrWhiteSpace(entries[0]))
            return false;
        value = entries[0]!;
        return true;
    }

    internal static bool ContainsField(IFormCollection form, string name) => form.Keys.Contains(name, StringComparer.Ordinal);
}
