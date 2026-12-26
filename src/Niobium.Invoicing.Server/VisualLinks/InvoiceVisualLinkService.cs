using Microsoft.Extensions.Options;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Options;

namespace Niobium.Invoicing.Server;

/// <summary>Issues short-lived purpose-specific browser links for authorized MCP callers.</summary>
internal sealed class InvoiceVisualLinkService(IInvoiceVisualLinkStore store, HTMLFlow html,
    IOptions<BillingOptions> options, TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    internal Task<InvoiceHtmlLink> CreatePreviewAsync(Guid biller, Guid group, string renderedHtml,
        CancellationToken cancellationToken)
        => CreateAsync(biller, group, null, renderedHtml, cancellationToken);

    internal async Task<InvoiceHtmlLink> CreateInvoiceAsync(Guid biller, Guid group, long invoice,
        CancellationToken cancellationToken)
    {
        // Verify ownership and actual renderability before returning the browser link.
        // Re-render from the authoritative owned invoice on GET, not a chat snapshot.
        await html.RunForBillerAsync(biller, group, invoice, cancellationToken);
        return await CreateAsync(biller, group, invoice, null, cancellationToken);
    }

    private async Task<InvoiceHtmlLink> CreateAsync(Guid biller, Guid group, long? invoice, string? preview,
        CancellationToken cancellationToken)
    {
        if (biller == Guid.Empty || group == Guid.Empty)
            throw new ApplicationException(InternalError.Forbidden, "An owned biller and management group are required.");
        (string handle, InvoiceVisualLinkKey key) = InvoiceVisualLinkKey.Generate();
        DateTimeOffset expiry = clock.GetUtcNow().Add(Lifetime);
        string url = LinkUrl(options.Value.GetInvoiceEndpoint, handle);
        await store.CreateAsync(key, new(biller, group, expiry, invoice, preview), cancellationToken);
        return new(url, expiry);
    }

    internal async Task<string?> RenderAsync(string? handle, CancellationToken cancellationToken)
    {
        InvoiceVisualLinkKey? key = InvoiceVisualLinkKey.FromHandle(handle);
        if (key == null)
            return null;
        try
        {
            InvoiceVisualLinkEntry? entry = await store.GetAsync(key.Value, clock.GetUtcNow(), cancellationToken);
            if (entry == null)
                return null;
            string? document = entry.InvoiceId is long invoice
                ? await html.RunForBillerAsync(entry.Biller, entry.Group, invoice, cancellationToken)
                : entry.PreviewHtml;
            return entry.ExpiresAt > clock.GetUtcNow() ? document : null;
        }
        catch (ApplicationException failure) when (InvoiceMcpFailurePolicy.ConcealVisualFailure(failure))
        {
            // Receipt ownership, unknown IDs and expired/invalid links share one public 404.
            return null;
        }
    }

    internal async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset cutoff = clock.GetUtcNow();
        long minute = cutoff.ToUnixTimeSeconds() / 60;
        int start = (int)((minute * 4 % 256 + 256) % 256);
        int removed = 0;
        for (int offset = 0; offset < 4; offset++)
            removed += await store.DeleteExpiredAsync(((start + offset) % 256).ToString("X2"), cutoff, cancellationToken);
        return removed;
    }

    internal static string LinkUrl(string configured, string handle)
    {
        // Never construct a link from an untrusted Host header or a supplied external URL.
        if (!Uri.TryCreate(configured, UriKind.Absolute, out Uri? endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.IsLoopback && endpoint.Scheme == Uri.UriSchemeHttp))
            || !String.IsNullOrEmpty(endpoint.UserInfo) || !String.IsNullOrEmpty(endpoint.Query)
            || !String.IsNullOrEmpty(endpoint.Fragment) || InvoiceVisualLinkKey.FromHandle(handle) == null)
            throw new InvalidOperationException("The invoice-view public base URL is not configured.");
        UriBuilder url = new(endpoint)
        {
            Path = endpoint.AbsolutePath.TrimEnd('/') + "/invoice-views",
            // Browser fragments never enter the HTTP request URL or referrer.
            Fragment = handle
        };
        return url.Uri.AbsoluteUri;
    }
}
