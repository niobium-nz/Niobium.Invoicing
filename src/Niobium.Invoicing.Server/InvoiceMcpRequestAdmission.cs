using Microsoft.AspNetCore.Http;
using System.Text.Json;

namespace Niobium.Invoicing.Server;

/// <summary>Bounded transport inspection before the SDK starts an HTTP/SSE response.</summary>
internal static class InvoiceMcpRequestAdmission
{
    internal const int MaxBytes = 2 * 1024 * 1024;

    internal static async Task<int> ReadAsync(HttpRequest request, MemoryStream copy)
    {
        if (request.ContentLength > MaxBytes)
            return StatusCodes.Status413PayloadTooLarge;
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await request.Body.ReadAsync(buffer.AsMemory(0,
                (int)Math.Min(buffer.Length, MaxBytes + 1 - copy.Length)), request.HttpContext.RequestAborted);
            if (read == 0)
                break;
            if (copy.Length + read > MaxBytes)
                return StatusCodes.Status413PayloadTooLarge;
            copy.Write(buffer, 0, read);
        }
        copy.Position = 0;
        return 0;
    }

    internal static bool TryInspect(MemoryStream body, out string? tool)
    {
        tool = null;
        try
        {
            using JsonDocument json = JsonDocument.Parse(body.GetBuffer().AsMemory(0, (int)body.Length));
            JsonElement root = json.RootElement;
            // Reject batches and ambiguous envelope fields, including noncanonical casing.
            if (root.ValueKind != JsonValueKind.Object
                || !Unique(root, "method", out JsonElement method) || method.ValueKind != JsonValueKind.String
                || !Unique(root, "params", out JsonElement parameters))
                return false;
            string? methodName = method.GetString();
            if (methodName != "tools/call")
                return !String.Equals(methodName, "tools/call", StringComparison.OrdinalIgnoreCase);
            if (parameters.ValueKind != JsonValueKind.Object || !Unique(parameters, "name", out JsonElement name)
                || name.ValueKind != JsonValueKind.String)
                return false;
            tool = name.GetString();
            return !String.IsNullOrEmpty(tool) && !InvoiceMcpToolPermissions.IsNonCanonicalKnownTool(tool);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Unique(JsonElement parent, string canonical, out JsonElement value)
    {
        value = default;
        foreach (JsonProperty property in parent.EnumerateObject())
        {
            if (!property.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                continue;
            if (value.ValueKind != JsonValueKind.Undefined || property.Name != canonical)
                return false;
            value = property.Value;
        }
        return true;
    }
}
