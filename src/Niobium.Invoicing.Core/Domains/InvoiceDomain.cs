using System.Globalization;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Options;
using Niobium.Invoicing.History;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Payments;

namespace Niobium.Invoicing.Domains;

/// <summary>
/// Updates and renders an invoice through the Niobium domain/repository abstraction.
/// </summary>
/// <param name="config">Bound billing configuration for invoice links.</param>
/// <param name="repo">Lazy storage repository for loading and saving invoice entities.</param>
/// <param name="eventHandlers">Domain event handlers passed to the base Niobium domain.</param>
public partial class InvoiceDomain(
    IOptions<BillingOptions> config,
    Lazy<IRepository<Invoice>> repo,
    IEnumerable<IDomainEventHandler<IDomain<Invoice>>> eventHandlers,
    IDomainRepository<InvoiceHistoryDomain, InvoiceRevision> history,
    InvoiceItemStore historyItems,
    TimeProvider clock,
    IRepository<InvoicePayment> paymentRepository,
    IRepository<InvoicePaymentPosting> paymentPostingRepository, IRepository<InvoicePaymentIndex> paymentIndexRepository)
      : GenericDomain<Invoice>(repo, eventHandlers)
{
    /// <summary>
    /// Process-wide cached invoice template text.
    /// </summary>
    private static string? htmlTemplate;

    /// <summary>
    /// Renders the invoice-level HTML using its stored link-token policy.
    /// </summary>
    /// <param name="token">Supplied invoice-link token.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>HTML containing the invoice-item template block for later replacement.</returns>
    /// <remarks>
    /// Loads and caches the embedded template and reads the current saved token before rendering.
    /// The saved token grants access to undelivered invoices too. Text is HTML-encoded and URL
    /// attributes are prepared separately. Formatting failures propagate.
    /// </remarks>
    /// <exception cref="Niobium.ApplicationException">A token is missing or does not match, or the embedded template is missing.</exception>
    public async Task<string> BuildHTMLAsync(string token, CancellationToken cancellationToken)
    {
        var rendered = await BuildRecipientHTMLAsync(token, cancellationToken);
        return rendered.Html;
    }

    internal async Task<(Invoice Invoice, string Html)> BuildRecipientHTMLAsync(string token, CancellationToken cancellationToken)
    {
        CheckInitialized();
        Invoice? entity = await Repository.RetrieveAsync(PartitionKey, RowKey, cancellationToken: cancellationToken);
        if (entity == null)
        {
            throw new ApplicationException(InternalError.NotFound, $"{GetType().Name} not found.")
            {
                Reference = new StorageKey(PartitionKey, RowKey).ToString()
            };
        }
        bool hasLegacyToken = entity.Token != null;
        if (hasLegacyToken && !entity.MatchesAccessToken(token))
            throw InvalidRecipientToken(entity);

        InvoiceLifecycleSnapshot lifecycle;
        try
        {
            lifecycle = Lifecycle(entity);
        }
        catch (ApplicationException error) when (!hasLegacyToken && error.ErrorCode == (int)InternalError.Conflict)
        {
            // Without a saved legacy token, invalid state cannot establish a managed credential.
            throw InvalidRecipientToken(entity);
        }

        bool authorized = lifecycle.RecipientLink is { } link ? link.Authorizes(token, clock.GetUtcNow()) : hasLegacyToken;
        if (!authorized)
            throw InvalidRecipientToken(entity);

        string html = await RenderHTMLAsync(entity, lifecycle, cancellationToken);
        return (entity, html);
    }

    private static ApplicationException InvalidRecipientToken(Invoice entity)
        => new(InternalError.Forbidden, "Invalid token.")
        {
            Reference = entity.GetFullID()
        };

    /// <summary>Renders stored data for the key-authorized debug flow without creating a token or saving.</summary>
    internal async Task<(Invoice Invoice, string Html)> BuildDebugHTMLAsync(CancellationToken cancellationToken)
    {
        await ReloadAsync(cancellationToken);
        Invoice entity = await GetEntityAsync(cancellationToken);
        InvoiceLifecycleSnapshot lifecycle = Lifecycle(entity);
        RequireVisible(lifecycle);
        string html = await RenderHTMLAsync(entity, lifecycle, cancellationToken);
        return (entity, html);
    }

    /// <summary>
    /// Read the exact owned visible parent and its verified immutable commercial lines.
    /// Unlike the recipient/debug routes, do not render a mutable shared legacy partition.
    /// </summary>
    internal async Task<(string Html, InvoiceItem[] Items)> BuildBillerHTMLAsync(Guid biller, Guid tenant, long invoiceId,
        CancellationToken cancellationToken)
    {
        Invoice entity = await GetEntityAsync(cancellationToken);
        VerifyOwner(entity, tenant, biller);
        var summary = ProjectVisible(entity);
        if (summary == null || summary.InvoiceId != invoiceId)
            throw new ApplicationException(InternalError.NotFound, "Invoice was not found.");
        InvoiceLifecycleSnapshot lifecycle = Lifecycle(entity);
        InvoiceItem[] items = await ReadVerifiedBrowseLinesAsync(entity, cancellationToken)
            ?? throw Conflict("Invoice lines are not verified for this invoice.");
        string html = await RenderHTMLAsync(entity, lifecycle, cancellationToken);
        // The immutable history matches the loaded parent, but no successful view
        // may combine different parent versions or bypass a concurrent deletion.
        Invoice? latest = await Repository.RetrieveAsync(Invoice.BuildPartitionKey(biller), Invoice.BuildRowKey(invoiceId),
            cancellationToken: cancellationToken);
        if (latest == null)
            throw new ApplicationException(InternalError.NotFound, "Invoice was not found.");
        VerifyOwner(latest, tenant, biller);
        if (ProjectVisible(latest)?.InvoiceId != invoiceId)
            throw new ApplicationException(InternalError.NotFound, "Invoice was not found.");
        if (String.IsNullOrWhiteSpace(entity.ETag) || entity.ETag == "*" || latest.ETag != entity.ETag)
            throw Conflict("The invoice changed while rendering. Read it again.");
        return (html, items);
    }

    internal static async Task<string> RenderHTMLAsync(Invoice entity, InvoiceLifecycleSnapshot lifecycle,
        CancellationToken cancellationToken, bool preview = false)
    {
        TimeZoneInfo timezone = TimeZoneInfoHelper.ParseTimeZoneFromIANA(entity.TimeZone);
        CultureInfo culture = CultureInfo.GetCultureInfo(entity.Culture, true);
        htmlTemplate ??= await R.GetEmbededResourceAsStringAsync(Constants.InvoiceTemplateResourceName, cancellationToken)
            ?? throw new ApplicationException(InternalError.InternalServerError, "Missing invoice template.");
        Dictionary<string, string> parameters = entity.BuildTemplateParameters(timezone, culture).ToDictionary();
        if (lifecycle.Payments != null)
        {
            InvoicePaymentBalance balance = PaymentBalance(entity);
            parameters["SETTLED"] = new Niobium.Finance.Amount(balance.SettledCents, balance.Currency).ToString();
            parameters["DUE"] = new Niobium.Finance.Amount(balance.OutstandingCents, balance.Currency).ToString();
        }
        bool cancelled = lifecycle.Cancellation != null;
        parameters["INVOICE_TITLE"] = preview ? "Invoice preview" : "Tax Invoice";
        parameters["INVOICE_STATUS"] = cancelled ? "Cancelled" : String.Empty;
        parameters["DUE_LABEL"] = cancelled ? "CANCELLED INVOICE" : "TOTAL AMOUNT DUE";
        if (cancelled)
        {
            parameters["DUE"] = "Not payable";
            parameters["PAYMENT_INSTRUCTIONS"] = "This invoice is cancelled. No payment is requested.";
            parameters["DUE_BY"] = String.Empty;
        }
        if (preview)
        {
            parameters["INVOICE_STATUS"] = "Preview — not issued. Do not pay.";
            parameters["REFERENCE"] = "Assigned when issued";
            parameters["INVOICE_ID"] = "Not allocated";
            parameters["DUE_LABEL"] = "PREVIEW TOTAL AMOUNT DUE";
        }
        parameters["BILLER_LOGO"] = HtmlTemplate.ImageUrl(entity.BillerLogo);
        parameters["CONTACT_EMAIL_HREF"] = HtmlTemplate.ContactUrl("mailto", entity.ContactEmailAddress);
        parameters["CONTACT_PHONE_HREF"] = HtmlTemplate.ContactUrl("tel", entity.ContactPhoneNumber);
        return HtmlTemplate.Render(htmlTemplate, parameters);
    }

    /// <summary>
    /// Reuses the saved link token, or creates and saves one before a notification can be queued.
    /// </summary>
    /// <param name="salt">Full secret used only when a token has not previously been saved.</param>
    /// <param name="cancellationToken">Token forwarded to loading and persistence.</param>
    /// <returns>The existing token unchanged, or the newly persisted v2 token.</returns>
    /// <remarks>
    /// Existing emailed links remain usable across resends and secret changes. No delivery timestamp is
    /// set here. Persistence failures propagate before enqueueing; this does not make the wider invoice
    /// workflow atomic or provide a new concurrency policy.
    /// </remarks>
    public async Task<string> EnsureAccessTokenAsync(string salt, CancellationToken cancellationToken)
    {
        Invoice entity = await GetEntityAsync(cancellationToken);
        InvoiceLifecycleSnapshot lifecycle = CheckActive(entity);
        RequireLegacyLinkIssuance(lifecycle);
        if (!string.IsNullOrWhiteSpace(entity.Token))
        {
            return entity.Token;
        }

        string token = entity.BuildAccessToken(salt);
        Invoice next = InvoiceContent.Copy(entity);
        next.Token = token;
        await PersistWithHistoryAsync(next, InvoiceChangeKind.AccessTokenSaved,
            "Invoice access token saved", cancellationToken: cancellationToken);
        return token;
    }

    /// <summary>
    /// Builds formatted invoice values and a public invoice URL for notification templates.
    /// </summary>
    /// <param name="token">Link token inserted into the notification URL.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>Invoice display values including INVOICE_URL.</returns>
    /// <remarks>
    /// Formatting and configuration failures propagate; this method does not persist or send.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, string>> BuildNotificationParametersAsync(string token, CancellationToken cancellationToken)
    {
        Invoice entity = await GetEntityAsync(cancellationToken);
        bool exactAmounts = entity.UsesExactNotificationFormat() || !InvoiceContent.IsFrozen(entity);
        return BuildNotificationParameters(entity, token, exactAmounts);
    }

    private Dictionary<string, string> BuildNotificationParameters(Invoice entity, string token, bool exactAmounts)
    {
        TimeZoneInfo timezone = TimeZoneInfoHelper.ParseTimeZoneFromIANA(entity.TimeZone);
        CultureInfo culture = CultureInfo.GetCultureInfo(entity.Culture, true);
        var parameters = entity.BuildTemplateParameters(timezone, culture, exactAmounts).ToDictionary();
        parameters.Add("INVOICE_URL", $"{entity.IssuanceNotificationEndpoint ?? config.Value.GetInvoiceEndpoint}/{entity.Biller}/invoices/{entity.GetID()}?token={Uri.EscapeDataString(token)}");
        return parameters;
    }

    /// <summary>
    /// Records the first enqueue completion time for the matching frozen invoice.
    /// </summary>
    /// <param name="token">Link token already persisted before enqueue.</param>
    /// <param name="cancellationToken">Token forwarded to supported asynchronous operations.</param>
    /// <returns>A task completing after persistence.</returns>
    /// <remarks>
    /// Called after enqueueing; this is not recipient-delivery confirmation. Persistence failure can occur
    /// after the notification has already been accepted by the broker.
    /// </remarks>
    public async Task OnDeliveredAsync(string token, CancellationToken cancellationToken)
    {
        Invoice sent = await GetEntityAsync(cancellationToken);
        InvoiceRecipientLink? sentLink = Lifecycle(sent).FrozenRecipientLink;
        DateTimeOffset acknowledgedAt = DateTimeOffset.UtcNow;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            // The broker has already accepted this operation. Merge that fact into
            // current state without repeating the send or overwriting a concurrent
            // cancellation/payment finding. Retry only conditional conflicts.
            await ReloadAsync(cancellationToken);
            Invoice current = await GetEntityAsync(cancellationToken);
            InvoiceLifecycleSnapshot lifecycle = Lifecycle(current);
            if (lifecycle.Preparation != InvoicePreparationStage.Frozen || lifecycle.FrozenRecipientLink != sentLink
                || !MatchesFrozenNotificationToken(current, lifecycle, token)
                || current.IssuanceFingerprint != sent.IssuanceFingerprint
                || current.IssuanceNotificationEndpoint != sent.IssuanceNotificationEndpoint)
                throw Conflict("Notification does not match the frozen invoice.");
            if (current.Delivered.HasValue)
                return;
            RequireConditionalVersion(current);
            Invoice next = InvoiceContent.Copy(current);
            next.Delivered = acknowledgedAt;
            next.StoreLifecycle(lifecycle with
            {
                QueuedAt = lifecycle.QueuedAt ?? acknowledgedAt
            });
            try
            {
                await PersistWithHistoryAsync(next, InvoiceChangeKind.NotificationQueued,
                    "Notification accepted by the queue", cancellationToken: cancellationToken);
                return;
            }
            catch (ApplicationException error) when (error.ErrorCode == (int)InternalError.Conflict && attempt < 2)
            {
                // A fresh read on the next attempt retains the winning evidence.
                // Unknown write responses and final conflicts propagate.
            }
        }
    }
}
