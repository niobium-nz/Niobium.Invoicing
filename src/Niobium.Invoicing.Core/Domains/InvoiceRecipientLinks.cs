using System.Security.Cryptography;
using System.Text;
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
        Guid generation = Guid.NewGuid();
        int keyVersion = config.Value.RecipientLinkKeyVersion;
        string token = DeriveRecipientLinkToken(invoice, generation, keyVersion);
        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        return new(generation, keyVersion, digest, now, now.AddDays(RecipientLinkLifetimeDays));
    }

    private InvoiceRecipientLinkResult RecipientLinkResult(Invoice invoice,
        InvoiceRecipientLink link, InvoiceRecipientLinkChange change)
    {
        if (change.Action == InvoiceRecipientLinkAction.Revoke)
            return new(LinkDetails(link), null);
        string token = VerifyRecipientLinkToken(invoice, link);
        string url = FormattableString.Invariant($"{change.Endpoint}/{invoice.Biller}/invoices/{invoice.GetID()}?token={token}");
        return new(LinkDetails(link), url);
    }

    private string VerifyRecipientLinkToken(Invoice invoice, InvoiceRecipientLink link)
    {
        string token = DeriveRecipientLinkToken(invoice, link.Generation, link.KeyVersion);
        if (!link.Authorizes(token, link.IssuedAt))
            throw Conflict("The signing secret for this recipient link generation is unavailable.");
        return token;
    }

    private static bool NotificationLinkIsEligible(InvoiceLifecycleSnapshot lifecycle, DateTimeOffset now)
        => lifecycle.FrozenRecipientLink is { } frozen && lifecycle.RecipientLink == frozen
            && now >= frozen.IssuedAt && now < frozen.ExpiresAt;

    private static bool MatchesFrozenNotificationToken(Invoice invoice, InvoiceLifecycleSnapshot lifecycle, string token)
        => lifecycle.FrozenRecipientLink is { } frozen ? frozen.Authorizes(token, frozen.IssuedAt)
            : invoice.Token != null && invoice.Token == token;

    private string DeriveRecipientLinkToken(Invoice invoice, Guid generation, int keyVersion)
    {
        string? secret = config.Value.RecipientLinkSigningSecrets.GetValueOrDefault(keyVersion);
        Span<byte> secretBytes = stackalloc byte[32];
        try
        {
            if (keyVersion <= 0 || secret is not { Length: 44 }
                || !Convert.TryFromBase64String(secret, secretBytes, out int length) || length != secretBytes.Length)
                throw Conflict("A 256-bit signing secret for the recipient link key version is required.");

            string identity = FormattableString.Invariant(
                $"Niobium.Invoicing:managed-recipient-link:v3|{keyVersion}|{invoice.Tenant:D}|{invoice.Biller:D}|{invoice.GetID()}|{generation:D}");
            return "v3." + Convert.ToHexStringLower(HMACSHA256.HashData(secretBytes, Encoding.UTF8.GetBytes(identity)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    private static InvoiceRecipientLink RequireManagedLink(InvoiceLifecycleSnapshot lifecycle)
        => lifecycle.RecipientLink ?? throw Conflict("This invoice does not have a managed recipient link.");

    private static InvoiceRecipientLinkDetails LinkDetails(InvoiceRecipientLink link)
        => new(link.Generation, link.IssuedAt, link.ExpiresAt, link.RevokedAt);
}
