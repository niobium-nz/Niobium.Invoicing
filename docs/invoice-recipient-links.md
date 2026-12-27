# Invoice recipient links

<a id="rule-links"></a>

<!-- rule:links -->
Q17 and Q28 #11 preserve saved legacy tokens on resend and match them case-insensitively without retroactive expiry. Validate the current stored invoice on every public read. Managed links expire after 90 days. Reject expired, revoked or superseded generations. Replacements send no email. Never replay a frozen notification with a replacement link.
<!-- /rule -->

See [Q13, Q17 and Q28](decisions-and-risks.md) and the
[policy for new links](#policy-for-new-links). Cancellation preserves the
Cancelled view through each still-valid link.

## Public read boundary

Each recipient view checks the current persisted invoice before rendering.
The domain reads through the Table repository since the pinned domain
repository can reuse an instance from its partition cache. A missing row
returns 404 and an incorrect token is denied. No-store and no-referrer
response headers direct clients to avoid caching invoice HTML and forwarding
its credential-bearing URL when fetching other resources.
[Domain read](../src/Niobium.Invoicing.Core/Domains/InvoiceDomain.cs) ·
[Function](../src/Niobium.Invoicing.Server/GetHtmlInvoice.cs) ·
[Domain repository 4.2.66](https://github.com/niobium-nz/Niobium/blob/5c527723a607c1d03c002d4aa70531c9a55a767e/Niobium.Abstractions/GenericDomainRepository.cs)

The [recipient link tests](../src/Niobium.Invoicing.Core.Tests/Flows/InvoiceRecipientLinkTests.cs)
exercise stored credentials. The reused-viewer case reads a replacement
token and denies the old token, then returns 404 after the test row is
removed. The deployed TEST suite checks both response headers.

## Managed-link validation

Lifecycle schema 5 introduced managed links on frozen invoices with
committed history. Its metadata includes a generation, signing-key version,
SHA-256 token digest, UTC issue and expiry times, and optional revocation
time. A managed row requires the legacy Token column to be absent. The
public reader accepts the exact credential from issue time up to the expiry
boundary. Revoked, expired and superseded credentials get the same denial
as a mismatch. Saved-token requests verify their credential before lifecycle
validation. A tokenless row with unreadable lifecycle state returns the same
credential denial. Rendering and authorization read the current invoice row.

Cancellation keeps the managed representation and shows Cancelled through
a usable link. Payment, history and soft-delete writes carry the managed
link in the conditional invoice update. Prior lifecycle writers reject
schema 5. The legacy public reader requires a Token column, so it denies
managed rows.

The reader and fixtures cover active, expired and revoked links. Hosted
verification for biller-managed links requires a TEST signing key.
[Lifecycle compatibility](invoice-lifecycle.md#representation-and-compatibility) ·
[Azure TEST coverage](integration-tests.md#managed-recipient-link-verification)

## Policy for new links

The owner approved a 90-day lifetime for new and replacement links on
4 December 2026 (Pacific/Auckland), measured from their committed issue
time. The owning biller can revoke or replace a managed link and share
the replacement through their usual billee channel. An explicit
stored version selects managed validation. Existing saved tokens
continue through the legacy matcher.
For managed links, validation requires the committed generation, a matching
credential and a time strictly before its expiry. Revoked, superseded and
expired credentials use the same denial as a mismatch. Cancellation keeps
the valid link and changes the displayed invoice state.

Use a separate managed credential representation from the legacy Token
column. Derive each opaque credential from a unique generation and the
full invoice identity under a purpose-specific signing key. Store its digest,
generation, key version and UTC issue/expiry metadata. Use the digest for
public validation and keep the derivation key available for exact replays
while that generation is eligible. The older public path sees an empty
legacy token on managed rows. Commit the link state under the invoice ETag
and a lifecycle version that fences older writers.

After the signing secret is configured, use
`BillingOptions:ManagedRecipientLinksEnabled` to enable issuance. Populate
`BillingOptions:ManagedRecipientLinkBillerAllowlist` to limit an enabled
deployment to specified billers during the staged rollout. The issuer selects
a managed link when freezing a prepared, tokenless invoice for notification.
Previously saved legacy tokens are reused for their existing notifications.
Pausing issuance keeps managed readers and the configured signing versions
available for eligible replays. After issuance creates a schema-7 invoice,
recovery needs a host that supports schema 7.
[Lifecycle compatibility](invoice-lifecycle.md)

## Replacement, revocation and notification replay

The [owner-only routes](api-and-messaging.md#effective-http-surface) verify the biller and management group
against the invoice. An owner may revoke a link after archiving the invoice.
[Replacement requires an unarchived invoice](../src/Niobium.Invoicing.Core/Domains/InvoiceRecipientLinks.cs).
The replacement operation returns a URL for the biller to share. It sends no email. Use the current generation, a stable operation UUID
and a reason to revoke or replace it. The latest operation and generation
commit in the same conditional invoice write as the immutable history
reference. Schema 7 also retains the original notification generation.
Those history snapshots contain
operation metadata and public link dates. The response to a successful
replacement carries the URL and no-store headers for the biller to share.
An exact retry returns the same result while its change is current.
Requests referring to a superseded generation conflict. Revocation
takes effect when its conditional write commits.

Managed signing uses an independent, randomly generated 32-byte secret
per environment, stored as base64 in a Key Vault reference under
`BillingOptions:RecipientLinkSigningSecrets:<version>`. The first key
version is 1. Select a new number to rotate keys and retain prior keys to
reproduce eligible replacements on exact retries. Replacement requires a
configured signing version. Revocation and public validation use the
committed link metadata.
[History commit model](invoice-history.md#commit-and-failure-behavior)

The invoice commits the original link generation and endpoint alongside
its frozen notification identity. Exact eligible replays use the original
link and message body.
If the original generation has expired, was revoked, or was superseded,
the notification flow holds new enqueues. An acknowledgement for an already
accepted enqueue still records that fact against the original generation.
An email already queued can still contain the old URL. The current public
view enforces its revoked or expired state. A separate deliberate resend
uses a distinct operation and belongs to the audited resend workflow.
[Freeze and replay](invoice-recovery.md) ·
[Notification flow](../src/Niobium.Invoicing.Core/Flows/EmailFlow.cs)

## Verification for managed links

Cover saved legacy tokens, valid and expired generations at the exact time
boundary, a cleared or changed row on a reused viewer, and read-only
Cancelled rendering. Exercise tenant and biller ownership, concurrent
replacement/revocation, exact and conflicting retries, key rotation, and a
queue acknowledgement racing a committed revocation. Verify the history
and replay paths contain only their intended credential information.
[Azure TEST](implementation-progress.md#u02-owning-biller-link-operations) exercises these operations with its own signing key.
Production issuance requires separate key provisioning and activation.
