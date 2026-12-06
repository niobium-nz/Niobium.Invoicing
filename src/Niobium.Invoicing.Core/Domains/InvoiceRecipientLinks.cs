using Niobium.Invoicing.History;

namespace Niobium.Invoicing.Domains;

public partial class InvoiceDomain
{
    private const int RecipientLinkLifetimeDays = 90;

    public async Task<InvoiceRecipientLinkDetails> GetRecipientLinkAsync(Guid tenant, Guid actor,
        CancellationToken cancellationToken = default)
    {
        await ReloadAsync(cancellationToken);
        Invoice current = await GetEntityAsync(cancellationToken);
        VerifyOwner(current, tenant, actor);
        InvoiceRecipientLink link = RequireManagedLink(Lifecycle(current));
        return LinkDetails(link);
    }

    public async Task<InvoiceRecipientLinkResult> ChangeRecipientLinkAsync(Guid tenant, Guid actor,
        ChangeInvoiceRecipientLinkRequest request, InvoiceRecipientLinkAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string reason = RequiredEvidence(request.Reason, 500);
        if (request.Operation == Guid.Empty || request.ExpectedGeneration == Guid.Empty || !Enum.IsDefined(action))
            throw BadRequest("An operation and the expected recipient link generation are required.");

        await ReloadAsync(cancellationToken);
        Invoice current = await GetEntityAsync(cancellationToken);
        VerifyOwner(current, tenant, actor);
        InvoiceLifecycleSnapshot lifecycle = Lifecycle(current);
        InvoiceRecipientLink link = RequireManagedLink(lifecycle);
        if (lifecycle.RecipientLinkChange is { } prior && prior.Operation == request.Operation)
        {
            if (prior.ExpectedGeneration != request.ExpectedGeneration || prior.Action != action
                || prior.Actor != actor || prior.Reason != reason)
                throw Conflict("Recipient link operation identity conflicts with its recorded request.");
            return RecipientLinkResult(current, link, prior);
        }
        if (link.Generation != request.ExpectedGeneration)
            throw Conflict("The current recipient link generation has changed.");
        if (action == InvoiceRecipientLinkAction.Replace && lifecycle.SoftDeletion != null)
            throw Conflict("A soft-deleted invoice cannot receive a new recipient link.");
        if (action == InvoiceRecipientLinkAction.Revoke && link.RevokedAt.HasValue)
            throw Conflict("The current recipient link is already revoked.");
        RequireConditionalVersion(current);

        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        InvoiceRecipientLink nextLink;
        string? endpoint = null;
        if (action == InvoiceRecipientLinkAction.Replace)
        {
            endpoint = config.Value.GetInvoiceEndpoint?.TrimEnd('/');
            if (!InvoiceRecipientLinkChange.IsShareEndpoint(endpoint))
                throw Conflict("An HTTPS invoice link endpoint is required.");
            nextLink = CreateManagedRecipientLink(current, now);
        }
        else
        {
            nextLink = link with
            {
                RevokedAt = now
            };
        }
        InvoiceRecipientLinkChange change = new(request.Operation, request.ExpectedGeneration, action, actor, reason, now, endpoint);
        InvoiceRecipientLinkResult result = RecipientLinkResult(current, nextLink, change);
        Invoice next = InvoiceContent.Copy(current);
        next.ReferenceRecipientLinkChange(nextLink, change);
        await PersistWithHistoryAsync(next, action == InvoiceRecipientLinkAction.Replace
                ? InvoiceChangeKind.RecipientLinkReplaced : InvoiceChangeKind.RecipientLinkRevoked,
            reason, authority: InvoiceChangeAuthority.AuthenticatedBiller, actor: actor.ToString(),
            cancellationToken: cancellationToken);
        return result;
    }

    private InvoiceRecipientLink CreateManagedRecipientLink(Invoice invoice, DateTimeOffset now)
    {
        int keyVersion = config.Value.RecipientLinkKeyVersion;
        string? signingSecret = config.Value.RecipientLinkSigningSecrets.GetValueOrDefault(keyVersion);
        return InvoiceRecipientLink.Create(invoice, Guid.NewGuid(), keyVersion, signingSecret, now,
                now.AddDays(RecipientLinkLifetimeDays))
            ?? throw Conflict("A 256-bit signing secret for the recipient link key version is required.");
    }

    private InvoiceRecipientLinkResult RecipientLinkResult(Invoice invoice,
        InvoiceRecipientLink link, InvoiceRecipientLinkChange change)
    {
        if (change.Action == InvoiceRecipientLinkAction.Revoke)
            return new(LinkDetails(link), null);
        string token = VerifyRecipientLinkToken(invoice, link);
        return new(LinkDetails(link), change.BuildShareUrl(invoice, token));
    }

    private string VerifyRecipientLinkToken(Invoice invoice, InvoiceRecipientLink link)
    {
        string? signingSecret = config.Value.RecipientLinkSigningSecrets.GetValueOrDefault(link.KeyVersion);
        return link.RecreateToken(invoice, signingSecret)
            ?? throw Conflict("The signing secret for this recipient link generation is unavailable.");
    }

    private static bool NotificationLinkIsEligible(InvoiceLifecycleSnapshot lifecycle, DateTimeOffset now)
        => lifecycle.FrozenRecipientLink is { } frozen && lifecycle.RecipientLink == frozen
            && now >= frozen.IssuedAt && now < frozen.ExpiresAt;

    private static bool MatchesFrozenNotificationToken(Invoice invoice, InvoiceLifecycleSnapshot lifecycle, string token)
        => lifecycle.FrozenRecipientLink is { } frozen ? frozen.Authorizes(token, frozen.IssuedAt)
            : invoice.Token != null && invoice.Token == token;

    private static InvoiceRecipientLink RequireManagedLink(InvoiceLifecycleSnapshot lifecycle)
        => lifecycle.RecipientLink ?? throw Conflict("This invoice does not have a managed recipient link.");

    private static InvoiceRecipientLinkDetails LinkDetails(InvoiceRecipientLink link)
        => new(link.Generation, link.IssuedAt, link.ExpiresAt, link.RevokedAt);
}
