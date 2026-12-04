using System.Security.Claims;
using System.Text.Json;

namespace Niobium.Invoicing.Server;

/// <summary>Defines the Entra resource and its approved biller mappings for MCP.</summary>
public sealed class InvoiceMcpEntraOptions
{
    internal const string AuthenticationScheme = "InvoicingMcpEntra";
    internal const string MetadataRoute = ".well-known/oauth-protected-resource/mcp";
    internal const string ConfigurationKey = "InvoiceMcpEntraConfiguration";
    private const string ReadPermission = "Invoicing.Read";
    private const string DraftPermission = "Invoicing.Draft";
    private static readonly JsonSerializerOptions ConfigurationJson = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };

    public bool Enabled { get; set; }
    public Guid TenantId { get; set; }
    public Guid ResourceAppId { get; set; }
    public Guid ChatGptClientId { get; set; }
    public string ResourceUrl { get; set; } = String.Empty;
    public InvoiceMcpEntraBiller[] Billers { get; set; } = [];

    internal string Authority => $"https://login.microsoftonline.com/{TenantId:D}/v2.0";
    internal string AuthorizationServer => $"https://login.microsoftonline.com/{TenantId:D}/oauth21/2026-08";
    internal string ReadScope => $"{ResourceUrl}/{ReadPermission}";
    internal string DraftScope => $"{ResourceUrl}/{DraftPermission}";
    internal string MetadataUrl => new Uri(new Uri(ResourceUrl), "/" + MetadataRoute).AbsoluteUri;

    internal void Load(string? json)
    {
        if (String.IsNullOrWhiteSpace(json))
            return;

        InvoiceMcpEntraOptions? configured;
        try
        {
            configured = JsonSerializer.Deserialize<InvoiceMcpEntraOptions>(json, ConfigurationJson);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The Invoicing Entra configuration must be a JSON object.");
        }
        if (configured == null)
            throw new InvalidOperationException("The Invoicing Entra configuration must be a JSON object.");

        Enabled = configured.Enabled;
        TenantId = configured.TenantId;
        ResourceAppId = configured.ResourceAppId;
        ChatGptClientId = configured.ChatGptClientId;
        ResourceUrl = configured.ResourceUrl;
        Billers = configured.Billers;
    }

    internal bool IsValid() => !Enabled || TenantId != Guid.Empty && ResourceAppId != Guid.Empty
        && ChatGptClientId != Guid.Empty
        && Uri.TryCreate(ResourceUrl, UriKind.Absolute, out Uri? uri)
        && uri.AbsoluteUri == ResourceUrl && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.AbsolutePath == "/mcp"
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && Billers != null
        && Billers.All(biller => biller != null && biller.ObjectId != Guid.Empty && biller.BillerId != Guid.Empty
            && biller.ManagementGroupId != Guid.Empty)
        && Billers.Select(biller => biller.ObjectId).Distinct().Count() == Billers.Length
        && Billers.GroupBy(biller => biller.BillerId)
            .All(accounts => accounts.Select(account => account.ManagementGroupId).Distinct().Count() == 1);

    internal ClaimsPrincipal? MapBiller(ClaimsPrincipal principal)
    {
        string[] scopes = principal.FindFirstValue("scp")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (!Guid.TryParse(principal.FindFirstValue("tid"), out Guid tenant) || tenant != TenantId
            || !Guid.TryParse(principal.FindFirstValue("azp"), out Guid client) || client != ChatGptClientId
            || !Guid.TryParse(principal.FindFirstValue("oid"), out Guid user)
            || !scopes.Contains(ReadPermission, StringComparer.Ordinal))
            return null;

        InvoiceMcpEntraBiller? biller = Billers.SingleOrDefault(entry => entry.ObjectId == user);
        if (biller == null)
            return null;

        // Carry only the approved billing identity into the MCP handler for this request.
        ClaimsIdentity identity = new(
        [
            new Claim(ClaimTypes.Sid, biller.BillerId.ToString("D")),
            new Claim(ClaimTypes.GroupSid, biller.ManagementGroupId.ToString("D")),
            new Claim(ClaimTypes.NameIdentifier, user.ToString("D")),
            new Claim(ClaimTypes.Role, InvoiceMcpTools.ReadRole),
        ], AuthenticationScheme);
        if (biller.MayCreateDrafts && scopes.Contains(DraftPermission, StringComparer.Ordinal))
            identity.AddClaim(new Claim(ClaimTypes.Role, InvoiceMcpTools.DraftRole));
        return new ClaimsPrincipal(identity);
    }
}

public sealed record InvoiceMcpEntraBiller
{
    public Guid ObjectId { get; init; }
    public Guid BillerId { get; init; }
    public Guid ManagementGroupId { get; init; }
    public bool MayCreateDrafts { get; init; }
}
