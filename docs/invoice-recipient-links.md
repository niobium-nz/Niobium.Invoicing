# Invoice recipient links

Q13 and Q28 #11 schedule versioned expiry and revocation for new links after
MCP. Q17 preserves emailed links that match their saved token, including
case-insensitive matching. An invoice cancelled with a usable link renders
the Cancelled view.
[Owner decisions](decisions-and-risks.md)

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

The local Release suites passed 316 Core and 182 component and loopback
Table cases with zero skips. The reused-viewer case reads a replacement
token and denies the old token, then returns 404 after the test row is
removed. The deployed TEST suite checks both response headers.

## Managed-link validation

Lifecycle schema 5 represents a managed link on a frozen invoice with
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

This first increment adds the reader and fixture support for active,
expired and revoked links. Issuing and replacing managed links follows
after the lifetime and biller replacement process are confirmed.
[Lifecycle compatibility](invoice-lifecycle.md#representation-and-compatibility) ·
[Azure TEST coverage](integration-tests.md#managed-recipient-link-verification)

## Proposed policy for new links

Start with a 90-day lifetime for new and replacement links, measured from
their committed issue time. Use an explicit stored version to select managed
validation. Existing saved tokens continue through the legacy matcher.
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

Enable issuance only after compatible readers and writers are deployed.
After the first managed link is committed, rollback pauses new issuance and
retains a release that reads and enforces managed state. The legacy reader
continues to serve invoices with saved legacy tokens.
[Lifecycle compatibility](invoice-lifecycle.md)

## Replacement and notification replay

Use an explicit biller action for replacement or revocation, with the
owning biller and management group verified against the invoice. Record the
actor, reason, time, operation identity and expected generation. Commit the
new generation or revocation with its history reference using the same
conditional invoice write. A retry of a replacement returns the existing
result while that generation is current. A retry of an older operation keeps
its recorded outcome and cannot reactivate an old link. The recommendation
is to let the authenticated biller share the replacement through their
established customer channel. Require no-store on responses with a usable
URL. Record audit metadata without the credential.
[History commit model](invoice-history.md#commit-and-failure-behavior)

Keep the original link generation and endpoint in the frozen notification
identity. Exact eligible replays use the original link and message body.
If the original generation is expired or revoked, hold new enqueues using
it and surface the state for recovery. An acknowledgement for an already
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
Confirm the link lifetime and the biller replacement process before
enabling managed issuance.
