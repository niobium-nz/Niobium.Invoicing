# Cancellation and historical payment evidence

<a id="rule-cancellation"></a>

<!-- rule:cancellation -->
Under Q28 #3 and Q29, allow cancellation at any delivery stage only when evidence shows no payment ever occurred. A zero balance is insufficient. Reconcile unknown legacy history first. Refunds and reversals preserve payment evidence. Late receipts preserve cancellation. Keep usable recipient links working and display Cancelled without payment instructions.
<!-- /rule -->

<a id="rule-delivery"></a>

<!-- rule:delivery -->
Q28 #2 and #4 reserve authenticated Delivered status for verified recipient mail-server acceptance. The stored `Delivered` timestamp records enqueue acknowledgement only. Legacy enqueue evidence alone leaves confirmation unknown. Correlate events with the original frozen notification, retain payment and cancellation facts and handle duplicate or out-of-order events without sending again.
<!-- /rule -->

[InvoiceDomain](../src/Niobium.Invoicing.Core/Domains/InvoiceLifecycle.cs)
owns cancellation and reconciliation. `InvoiceLifecycleFlow` and
`InvoiceLifecycleFunctions` expose authenticated HTTP access. See
[manual payments](invoice-payments.md) for immutable receipts and reversals,
[committed history](invoice-history.md) for audit and browsing, and the
[delivery ledger](implementation-progress.md) for release evidence.

## Business behavior

A newly created invoice starts with known no-payment history only when Core has
loaded no existing row and successfully performs the conditional create. A legacy
zero settlement remains Unknown. Any observed nonzero settlement or recorded
historical payment permanently prevents cancellation; returning the current amount
to zero does not remove that evidence.

The owning biller may reconcile Unknown to NoPayments or PaymentOccurred, with an
operation UUID, reason and evidence reference. A later discovery may change
NoPayments to PaymentOccurred. Evidence is retained, and a recorded payment cannot
be reconciled away. Newly discovered payment evidence may also be recorded after
cancellation, preserving the cancellation and earlier findings. New reconciliation
defers while a non-cancelled invoice has an active preparation claim; it must not
replace that claim's ETag and strand its owner. This endpoint records an accountable historical finding; it
does not inspect a bank account or create a payment/refund transaction.

Cancellation records its operation UUID, authenticated actor, reason and UTC time
in the same conditional invoice write as the cancelled state. Exact retries return
the current status without a new write. Reusing an operation with different evidence,
a different cancellation, or a stale/unconditional version fails with conflict.
A cancelled invoice rejects subsequent Core edits and sends. Existing saved-token
links keep their token and totals, show Cancelled/Not payable, and remove the
payment instructions. Public token validation still applies.

Delivery progress is separate from cancellation. The current `Delivered` column
remains the first enqueue acknowledgement. The status endpoint exposes it as
QueuedAt; a legacy invoice has Unknown confirmation. A new freeze records
Delivering, never verified Delivered. A late enqueue acknowledgement reloads the stored invoice and conditionally merges
its time while preserving cancellation and payment evidence. It verifies the frozen
token, content fingerprint and endpoint, and makes at most three conditional attempts
when another write wins. Unknown write outcomes and final conflicts propagate;
the acknowledgement loop never sends another message. EmailFlow re-reads cancellation immediately
before enqueue, but a cancellation racing an already-started send cannot recall
mail or create an atomic transaction with Service Bus. A missing recipient keeps
the established no-send behavior.

Email formatting uses the candidate invoice and its lines before storing the
freeze. Unsupported rendering settings leave the invoice ready for correction.
The notification is queued after the freeze commits, using the prepared parameters.
The frozen issuance fingerprint records the email's formatter version. Earlier
freezes retain their original amount strings on replay. Workers that understand
only the original fingerprint reject the new representation before sending.

## Provider delivery receipts

Notification validates and persists the signed provider receipt, then publishes
the invoice channel to its explicitly configured
`notificationdeliveryevent-invoicing` queue. The Invoicing Functions listener
reuses the Notification namespace connection and its user-assigned managed
identity. The Invoicing deployment grants its own receiver role on this queue.
The framework's typed canonical queue keeps its type-derived name. See the
[Niobium messaging convention](https://github.com/niobium-nz/Niobium/blob/ba660a5c12ca92ae0026625b368eb03e631a34e3/docs/messaging.md#confirmed-routing-convention).

The consumer checks the Service Bus envelope ID against the event ID. It resolves
the canonical `invoiceID@biller` reference, requires the `Invoice` channel and
the exact tenant used by the original notification, and loads that particular
invoice. The invoice domain requires the saved frozen operation and endpoint.
For managed notifications, receipts and submission failures correlate with the
original frozen link generation, including after expiry, replacement or
revocation. Legacy notifications correlate with the saved token.
The projected row is keyed by the business properties `Biller` and `InvoiceID`,
mapped to Table Storage keys with `EntityKey`. It binds the opaque submission
and provider-message identifiers without knowing their representation.

The domain retains the earliest verified submission and mail-server acceptance,
and the latest observed delay and provider failure. Delays, bounces, failures,
suppressions and complaints are additional progress evidence. Received order
does not override event time. A retry of the same event leaves its evidence
unchanged. A concurrent stale write is retried through normal broker redelivery
with a fresh conditional version. Distinct source events remain in Notification's
receipt history.

A verified Delivered event sets `ConfirmedDeliveredAt` even when enqueue
acknowledgement is still pending. An older legacy enqueue remains visible as
`QueuedAt` with Unknown confirmation until there is verified delivery evidence.
The status retains cancellation, payment history and cancellation eligibility
from the invoice. The separate projection protects those facts during receipt
redelivery and lets existing invoice writers retain their current schema.

The authenticated status may include a `notification` object with `submittedAt`,
`lastDelayedAt`, `lastFailureAt` and `lastFailure`. The existing saved billee
link and public HTML continue to use the invoice's cancellation and token rules.

Definitive submission failure evidence adds `TemplateMissing` and
`ProviderRejected` to `lastFailure`. Invoicing checks the envelope ID, channel,
biller and original frozen operation. Both event types share one conditional
`InvoiceNotificationDelivery` row and one stored submission ID. A new terminal
failure uses version 2 of that row. Existing receipt-only rows use version 1.
Exact failure replays preserve the stored evidence. The status shows the most
recent failure while retaining delivery confirmation, payment and cancellation
facts. Keep version 2 read support when disabling the route after activation.

The TEST and production deployment parameters enable the listener and grant
the existing managed identity receiver access to
`notificationsubmissionfailureevent-invoicing` in the matching environment.
Notification provisions that queue before the receiver deployment. The Function
App settings deploy after the queue role assignment. Notification's explicit
`Invoice` route controls when events are published. The [Notification rollout](https://github.com/niobium-nz/Niobium.Notification/pull/21)
enabled publishing after the [Invoicing receiver](https://github.com/niobium-nz/Niobium.Invoicing/pull/58) deployed.
[Queue provisioning](https://github.com/niobium-nz/Niobium.Notification/pull/18)

## HTTP contracts

All routes use the installed bearer-token middleware and require authenticated GUID
Sid and GroupSid claims. Sid must match the route biller; the loaded invoice must
match both the biller and management group. Missing/invalid identity returns 401,
a different biller/group 403, invalid requests 400 and conflicting business or
storage state 409. Missing invoices retain the framework's 404 response.

| Route | Request | Result |
| --- | --- | --- |
| `GET /{issuer}/invoices/{invoice}/status` | No body | Non-cacheable preparation, delivery, payment-history, cancellation and cancellation-eligibility summary |
| `POST /{issuer}/invoices/{invoice}/cancel` | `CancelInvoiceRequest`: Operation UUID and nonempty Reason, at most 500 characters | Current `InvoiceLifecycleStatus` after the conditional transition or exact replay |
| `POST /{issuer}/invoices/{invoice}/payment-history/reconcile` | `ReconcileInvoicePaymentHistoryRequest`: Operation UUID, Finding, Reason and nonempty Evidence reference, at most 1,000 characters | Current status after preserving the finding and its audit record |

Findings are the Contracts enum values NoPayments (1) and PaymentOccurred (2).
Unknown (0) is not an accepted reconciliation result. Reasons/references are trimmed;
changing the normalized contents on an operation replay is a conflict. Use a stable
operation UUID across transport retries. Send references to retained supporting
records rather than bank credentials or statement contents. These direct biller
routes do not grant future MCP tools blanket sending/cancellation/payment authority.

## Representation and compatibility

`Invoice` privately owns the `LifecycleData` JSON codec, version, size/depth bounds
and per-write identity. The Table adapter maps its public scalar column and private
setter. `[JsonIgnore]` keeps it out of legacy invoice JSON and content fingerprints;
it does not exclude the column from Table storage. `InvoiceLifecycleSnapshot`
provides immutable typed values. Domains choose business transitions, the model
encodes them, flows coordinate, and the pinned Niobium repository persists them.
No storage SDK or JSON path construction is introduced into the business domain.

The existing `IssuanceState` becomes `lifecycle-v1` when lifecycle data is first
written. Version 1 stores the preparation enum in that bounded scalar snapshot,
alongside payment evidence, cancellation and delivery observations. The model reads
old null/preparing-v1/retryable-v1/ready-v1/frozen-v1 checkpoints without a write.
Unsupported versions, mismatched columns and malformed audit data fail closed.
Legacy defaults are still captured from the historical invoice when a reconciled
draft is subsequently prepared.

`lifecycle-biller-lines-v1` selects the biller-scoped item table for an invoice
with committed history. It shares the bounded lifecycle JSON representation
and preserves the history reference. Subsequent lifecycle writes retain the
stored checkpoint. The former TEST pilot and MCP reviewed issue initialized
some new invoices in that layout. Under the 28 December 2026 decision, the
planned restored writer initializes new invoices with the original item key.
The historical scoped checkpoint is retained for already committed documents,
never automatically downgraded or selected for another new document.
[Item storage compatibility](invoice-item-isolation.md#compatible-key-and-access)

The old framework adapter uses Replace. An old model can therefore erase a newly
added column even while preserving the row's original ETag protocol. Reusing an old
checkpoint for a new-format invoice would be unsafe. The new checkpoint causes
the prior issuance/freeze/enqueue-acknowledgement paths to reject before writing.
An old request holding a pre-transition version also loses its ETag precondition.
The integration fixture pins the actual prior model/writer to Invoicing
`bae20a356dc9c03e89df8c690dcf215b8b5a4825`, proves the unsafe unfenced control, and
then verifies that the guarded paths preserve the new column and ETag.

Schema 5 adds managed recipient-link metadata to a frozen invoice with committed
history. The metadata stays in the same conditional invoice write as payments,
soft deletion and cancellation. Earlier schemas continue to supply their existing
history and preparation states. Old lifecycle writers reject schema 5. Its
absent legacy Token also prevents an old public reader from accepting a managed
credential. [Managed recipient links](invoice-recipient-links.md#managed-link-validation)

Schema 6 records the latest link operation with the current link and verified
history reference. Schema 7 also retains the original managed notification link
through later changes to the current link. History envelopes 4 and 5 cover link
operations without the original link. Envelopes 6 and 7 include its issue and
expiry dates and generation for ordinary and soft-deleted invoices respectively.
All four omit the credential and digest. Writers that support only schema 6
reject schema 7 before they can erase the original link.
[Recipient link operations](invoice-recipient-links.md#replacement-revocation-and-notification-replay)

For schema changes, deploy compatible independent verification before
activating a writer. Existing invoice keys, tokens, monetary values, v1 content fingerprints,
notification identities and frozen parameters retain their representation. No
historical rows are migrated on read. After new-format rows exist, recovery must
use a compatible host; do not roll back to a writer/renderer that cannot interpret
them or downgrade their checkpoint. Old readers during deployment overlap are not
a cancellation-aware view. Arbitrary direct storage writers can still bypass Core
invariants; this protocol does not authorize their use or a production migration.

If a write result lacks its ETag, [PersistInvoiceAsync](../src/Niobium.Invoicing.Core/Domains/InvoicePreparation.cs)
reloads and compares the opaque lifecycle column and all other persisted content. A model-owned write identity distinguishes otherwise identical writes.
State and its small bounded audit are one row update. Immutable history and
payment candidates are written and verified first; only the invoice's conditional
reference commits them. Invoice items and message publication remain separate
operations, without a cross-table/message transaction.

## Evidence and remaining work

Local tests cover all preparation/delivery cancellation stages, legacy uncertainty,
permanent payment evidence, exact/conflicting retries, lost/stale versions, stored
corruption, historical defaults, late acknowledgements, saved links, real Table
mapping and the prior writer. Component tests parse synthetic JWTs using the pinned
framework and execute the real lifecycle flow. Candidate deployed cases use the
existing test host/storage, owned temporary invoices and existing signing settings;
they cover all three route identities, reconciliation/cancellation, stored evidence,
saved links and competing operations. They send no additional notifications.
Production verification retains its five existing GET-only checks.

The lifecycle snapshot holds at most two reconciliation findings and one
cancellation audit. [Soft deletion](invoice-history.md#audited-soft-deletion)
uses schema 4 or a compatible later schema. Retention, holds and account
recovery need separate verification. The manual payment rollout added schema 3 with committed
history and payment references, fencing prior schema-2 writers before they can
discard the new representation. Receipt and reversal rules, verification limits
and delivery state are documented in [manual payments](invoice-payments.md).
The existing approved-mailbox test polls the authenticated status of its own
invoice until the signed provider receipt is reflected as Delivered. Local Azure
Table tests cover envelope identity, tenant and frozen-operation correlation,
replays, out-of-order progress and late delivery after cancellation.
