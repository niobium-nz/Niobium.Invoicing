using Azure;
using System.Net;
using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Domains;

internal sealed record PreparedInvoiceEmail(string Token, Dictionary<string, object> Parameters);

public partial class InvoiceDomain
{
    /// <summary>Claims preparation, or recognizes an exact replay without rewriting the aggregate.</summary>
    public Task<bool> UpdateAsync(IssueInvoiceRequest update, IEnumerable<InvoiceItem> existingItems,
        CancellationToken cancellationToken, Billee? billee = null, bool newInvoice = false)
        => UpdateAsync(update, existingItems, billee, newInvoice, initializeScopedItems: false, cancellationToken);

    internal async Task<bool> UpdateAsync(IssueInvoiceRequest update, IEnumerable<InvoiceItem> existingItems,
        Billee? billee, bool newInvoice, bool initializeScopedItems, CancellationToken cancellationToken)
    {
        Invoice current = await GetEntityAsync(cancellationToken);
        CheckState(current);
        CheckActive(current);
        if (initializeScopedItems && !newInvoice)
            throw Conflict("Only a new invoice can select its initial item layout.");
        if (current.GetPreparationStage() == InvoicePreparationStage.Preparing)
        {
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "Invoice preparation is already in progress; a crashed writer requires recovery.");
        }

        InvoiceItem[] existing = existingItems.ToArray();
        RequireHistoryCapacity(current, existing);
        Invoice candidate = InvoiceContent.Copy(current);
        InitializeDraftDefaults(candidate);
        if (billee != null)
        {
            ApplyBillee(candidate, billee);
        }
        InvoiceItem[] items = update.InvoiceItems.ToArray();
        InvoiceValidation.Totals totals = InvoiceValidation.ValidateAndCalculate(update, candidate, items);
        ApplyPreparedCommercialContent(candidate, update, totals, items);
        InvoicePaymentPosition? payments = Lifecycle(current).Payments;
        if (payments != null && (candidate.SettledCents != current.SettledCents
            || candidate.GrandTotalCurrency != payments.Currency))
            throw Conflict("Recorded payments require their original opening settlement and currency.");

        // A replay does not migrate an already-frozen historical invoice that lacks a due date.
        if (InvoiceContent.IsFrozen(current) && update.DueBy == null && current.DueBy == null)
        {
            candidate.DueBy = null;
        }
        RequireHistoryCapacity(candidate, items, requested: true);
        string requested = InvoiceContent.Fingerprint(candidate, items);
        string persisted = InvoiceContent.Fingerprint(current, existing);
        if (InvoiceContent.IsFrozen(current))
        {
            if (requested != persisted || (current.IssuanceFingerprint != null && !current.MatchesIssuanceFingerprint(persisted)))
            {
                throw Conflict("Notification content is frozen; only an exact replay is allowed.");
            }
            return false;
        }
        if (current.GetPreparationStage() == InvoicePreparationStage.Retryable && requested != current.IssuanceFingerprint)
        {
            throw Conflict("Incomplete item preparation must be recovered with the same content.");
        }
        if (current.GetPreparationStage() == InvoicePreparationStage.Ready && requested == current.IssuanceFingerprint && persisted == requested)
        {
            return false;
        }

        InvoiceLifecycleSnapshot lifecycle = Lifecycle(current);
        if (newInvoice)
        {
            if (!String.IsNullOrWhiteSpace(current.ETag) || current.Timestamp != null || current.IssuanceState != null)
                throw Conflict("An existing invoice cannot be classified as a new payment history.");
            lifecycle = lifecycle with
            {
                PaymentHistory = InvoicePaymentHistory.NoPayments,
                Delivery = InvoiceDeliveryState.NotRequested
            };
        }
        if (current.SettledCents != 0 || candidate.SettledCents != 0)
            lifecycle = lifecycle with
            {
                PaymentHistory = InvoicePaymentHistory.PaymentOccurred,
                PaymentObservedAt = lifecycle.PaymentObservedAt ?? DateTimeOffset.UtcNow
            };
        candidate.StoreLifecycle(lifecycle with
        {
            Preparation = InvoicePreparationStage.Preparing
        });
        candidate.IssuanceFingerprint = requested;
        candidate.IssuanceOperation = Guid.NewGuid().ToString("N");
        await PersistWithHistoryAsync(candidate, InvoiceChangeKind.PreparationStarted, "Invoice preparation requested",
            items, InvoiceLineEvidence.Proposed, initializeScopedItems: initializeScopedItems, cancellationToken: cancellationToken);
        return true;
    }

    // Shared pure commercial snapshot construction. It changes only the supplied
    // detached invoice and line values, never a repository or lifecycle.
    internal static void InitializeDraftDefaults(Invoice candidate)
    {
        if (candidate.GetPreparationStage() == InvoicePreparationStage.Draft)
        {
            // Legacy stored values are the only available historical defaults; do not fetch new profile values.
            candidate.IssuanceDefaultParticulars = candidate.Particulars;
            candidate.IssuanceDefaultReference = candidate.Reference;
            candidate.IssuanceDefaultPaymentInstructions = candidate.PaymentInstructions;
        }
    }

    internal static void ApplyPreparedCommercialContent(Invoice candidate, IssueInvoiceRequest update,
        InvoiceValidation.Totals totals, IReadOnlyList<InvoiceItem> items)
    {
        foreach (InvoiceItem item in items)
        {
            item.LineTotalCents = item.FigureLineTotalCents();
        }
        candidate.Terms = update.Terms?.Trim();
        candidate.Particulars = update.Particulars?.Trim() ?? candidate.IssuanceDefaultParticulars;
        candidate.Reference = update.Reference?.Trim() ?? candidate.IssuanceDefaultReference;
        candidate.PaymentInstructions = update.PaymentInstructions?.Trim() ?? candidate.IssuanceDefaultPaymentInstructions;
        candidate.InvoiceCycle = update.InvoiceCycle;
        candidate.BillingPeriodStartDay = update.BillingPeriodStartDay;
        candidate.BillingPeriodEndDay = update.BillingPeriodEndDay;
        candidate.DueBy = totals.DueBy;
        candidate.SubtotalCents = totals.Subtotal;
        candidate.TaxCents = totals.Tax;
        candidate.GrandTotalCents = totals.GrandTotal;
        candidate.SettledCents = update.Settled.Cents;
    }

    /// <summary>Marks successful item replacement ready, retaining its content fingerprint.</summary>
    public async Task CompletePreparationAsync(IEnumerable<InvoiceItem> persistedItems, CancellationToken cancellationToken)
    {
        Invoice current = await GetEntityAsync(cancellationToken);
        InvoiceItem[] items = persistedItems.ToArray();
        RequireHistoryCapacity(current, items);
        if (InvoiceContent.Fingerprint(current, items) != current.IssuanceFingerprint)
        {
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "Persisted items do not match the preparation checkpoint.");
        }
        await EndPreparationAsync(InvoicePreparationStage.Ready, cancellationToken, items);
    }

    /// <summary>Allows an exact retry after an item operation has returned a definitive failure.</summary>
    public Task FailPreparationAsync(CancellationToken cancellationToken) => EndPreparationAsync(InvoicePreparationStage.Retryable, cancellationToken);

    private async Task EndPreparationAsync(InvoicePreparationStage state, CancellationToken cancellationToken,
        IReadOnlyList<InvoiceItem>? items = null)
    {
        Invoice current = await GetEntityAsync(cancellationToken);
        if (current.GetPreparationStage() != InvoicePreparationStage.Preparing || string.IsNullOrWhiteSpace(current.IssuanceOperation))
        {
            throw InvoiceApplicationFailure.Conflict(InvoiceApplicationOutcome.UncertainOperation, "The preparation claim is no longer held.");
        }
        Invoice next = InvoiceContent.Copy(current);
        CheckActive(current);
        next.SetPreparationStage(state);
        next.IssuanceOperation = null;
        await PersistWithHistoryAsync(next, state == InvoicePreparationStage.Ready
            ? InvoiceChangeKind.PreparationCompleted : InvoiceChangeKind.PreparationFailed,
            state == InvoicePreparationStage.Ready ? "Invoice preparation completed" : "Invoice preparation failed with a confirmed storage rejection",
            items, items == null ? InvoiceLineEvidence.Proposed : InvoiceLineEvidence.Verified, cancellationToken: cancellationToken);
    }

    /// <summary>Freezes verified persisted content and saves its link before any enqueue attempt.</summary>
    public async Task<string> FreezeAsync(IReadOnlyList<InvoiceItem> items, string salt, CancellationToken cancellationToken)
        => (await FreezeNotificationLinkAsync(items, salt, forEmail: false, cancellationToken))?.Token
            ?? throw Conflict("A legacy recipient link is required.");

    internal async Task<PreparedInvoiceEmail?> FreezeForEmailAsync(IReadOnlyList<InvoiceItem> items, string salt,
        CancellationToken cancellationToken)
        => (await FreezeNotificationLinkAsync(items, salt, forEmail: true, cancellationToken))?.Email;

    private async Task<(string Token, PreparedInvoiceEmail? Email)?> FreezeNotificationLinkAsync(
        IReadOnlyList<InvoiceItem> items, string salt, bool forEmail, CancellationToken cancellationToken)
    {
        Invoice current = await GetEntityAsync(cancellationToken);
        InvoiceLifecycleSnapshot lifecycle = CheckActive(current);
        if (!forEmail)
            RequireLegacyLinkIssuance(lifecycle);
        bool previouslyFrozen = InvoiceContent.IsFrozen(current);
        if (!previouslyFrozen && current.GetPreparationStage() != InvoicePreparationStage.Ready)
        {
            throw Conflict("Invoice items have not completed preparation.");
        }
        RequireHistoryCapacity(current, items);
        string fingerprint = InvoiceContent.Fingerprint(current, items);
        if (current.IssuanceFingerprint != null && !current.MatchesIssuanceFingerprint(fingerprint))
        {
            throw Conflict("Persisted invoice items do not match the prepared content.");
        }
        if (lifecycle.RecipientLink != null)
        {
            InvoiceRecipientLink? frozenLink = lifecycle.FrozenRecipientLink;
            if (frozenLink == null || !NotificationLinkIsEligible(lifecycle, clock.GetUtcNow()))
                return null;
            string savedToken = VerifyRecipientLinkToken(current, frozenLink);
            return PrepareNotification(current, items, savedToken, forEmail);
        }
        if (current.GetPreparationStage() == InvoicePreparationStage.Frozen && !string.IsNullOrWhiteSpace(current.Token) &&
            !string.IsNullOrWhiteSpace(current.IssuanceNotificationEndpoint))
        {
            return PrepareNotification(current, items, current.Token, forEmail);
        }
        bool useManaged = forEmail && current.Token == null && lifecycle.Preparation == InvoicePreparationStage.Ready
            && config.Value.ManagedRecipientLinksEnabled
            && (config.Value.ManagedRecipientLinkBillerAllowlist.Length == 0
                || config.Value.ManagedRecipientLinkBillerAllowlist.Contains(current.Biller));
        InvoiceRecipientLink? newLink = useManaged ? CreateManagedRecipientLink(current, clock.GetUtcNow().ToUniversalTime()) : null;
        string token = newLink != null ? VerifyRecipientLinkToken(current, newLink)
            : string.IsNullOrWhiteSpace(current.Token) ? current.BuildAccessToken(salt) : current.Token;
        Invoice next = InvoiceContent.Copy(current);
        next.Token = newLink == null ? token : null;
        next.StoreLifecycle(lifecycle with
        {
            Preparation = InvoicePreparationStage.Frozen,
            Delivery = lifecycle.ConfirmedDeliveredAt == null ? InvoiceDeliveryState.Delivering : InvoiceDeliveryState.Delivered,
            NotificationRequestedAt = lifecycle.NotificationRequestedAt ?? DateTimeOffset.UtcNow,
        });
        if (forEmail && !previouslyFrozen)
            next.ReferenceExactNotificationFormat(fingerprint);
        else
            next.IssuanceFingerprint = current.IssuanceFingerprint ?? fingerprint;
        next.IssuanceOperation = null;
        if (current.GetPreparationStage() == InvoicePreparationStage.Draft)
        {
            next.IssuanceDefaultParticulars = current.Particulars;
            next.IssuanceDefaultReference = current.Reference;
            next.IssuanceDefaultPaymentInstructions = current.PaymentInstructions;
        }
        next.IssuanceNotificationEndpoint ??= config.Value.GetInvoiceEndpoint;
        if (string.IsNullOrWhiteSpace(next.IssuanceNotificationEndpoint))
        {
            throw new InvalidOperationException("An invoice link endpoint is required before freezing notification content.");
        }
        if (newLink != null)
        {
            next.IssuanceNotificationEndpoint = next.IssuanceNotificationEndpoint.TrimEnd('/');
            if (!InvoiceRecipientLinkChange.IsShareEndpoint(next.IssuanceNotificationEndpoint))
                throw Conflict("An HTTPS invoice link endpoint is required.");
        }
        var prepared = PrepareNotification(next, items, token, forEmail);
        await PersistWithHistoryAsync(next, InvoiceChangeKind.Frozen, "Invoice content frozen for notification",
            items, InvoiceLineEvidence.Verified, frozenRecipientLink: newLink, cancellationToken: cancellationToken);
        return prepared;
    }

    private (string Token, PreparedInvoiceEmail? Email) PrepareNotification(Invoice invoice,
        IReadOnlyList<InvoiceItem> items, string token, bool forEmail)
    {
        if (!forEmail)
            return (token, null);

        try
        {
            bool exactAmounts = invoice.UsesExactNotificationFormat();
            var parameters = BuildNotificationParameters(invoice, token, exactAmounts).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
            parameters.Add(nameof(InvoiceItem).ToSnakeCaseUpper(),
                items.Select(item => item.BuildTemplateParameters(exactAmounts).ToDictionary()).ToArray());
            return (token, new PreparedInvoiceEmail(token, parameters));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException
            or InvalidTimeZoneException or TimeZoneNotFoundException)
        {
            throw Conflict("The invoice rendering settings must be corrected before sending.");
        }
    }

    private async Task PersistInvoiceAsync(Invoice next, CancellationToken cancellationToken)
    {
        try
        {
            await SaveAsync([next], cancellationToken: cancellationToken);
            Invoice saved = await GetEntityAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(saved.ETag))
            {
                // Niobium 4.0.60 loses response ETags on writes. Reads retain them. Re-read and
                // reject intervening changes instead of blindly treating a new version as our own.
                await ReloadAsync(cancellationToken);
                saved = await GetEntityAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(saved.ETag) || !InvoiceContent.SamePersistedContent(next, saved))
                {
                    throw Conflict("Invoice changed while refreshing its persistence version.");
                }
            }
        }
        catch (RequestFailedException error) when (error.Status is 409 or 412)
        {
            throw Conflict("Invoice was changed by another request.");
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
        {
            throw Conflict("Invoice was changed by another request.");
        }
    }

    private static void CheckState(Invoice invoice)
    {
        _ = Lifecycle(invoice);
    }

    private static void ApplyBillee(Invoice invoice, Billee billee)
    {
        bool changedIdentity = invoice.Billee != billee.ID;
        invoice.Billee = billee.ID;
        invoice.BilleeName = billee.Name;
        invoice.BilleeBusinessID = billee.BusinessID;
        invoice.BilleeAddressLine1 = billee.AddressLine1;
        invoice.BilleeAddressLine2 = billee.AddressLine2;
        invoice.BilleeAddressSuburb = billee.Suburb;
        invoice.BilleeAddressCity = billee.City;
        invoice.BilleeAddressState = billee.State;
        invoice.BilleeAddressCountry = billee.Country;
        invoice.BilleeAddressZipcode = billee.Zipcode;
        invoice.RecipientEmail = billee.Email;
        invoice.Culture = billee.Culture;
        invoice.TimeZone = billee.TimeZone;
        if (changedIdentity)
        {
            string particulars = billee.Name.ToUpperInvariant().Replace("LIMITED", string.Empty).Replace(" ", string.Empty);
            invoice.IssuanceDefaultParticulars = particulars[..Math.Min(12, particulars.Length)];
        }
    }

    private static ApplicationException Conflict(string message) => new(InternalError.Conflict, message);
}
