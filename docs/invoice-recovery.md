# Invoice preparation, replay and recovery

<a id="rule-replay"></a>

<!-- rule:replay -->
Q11/Q21 require conditional preparation, verified line read-back and freeze before enqueue. A historical scoped item conflict (409 or 412) keeps an existing preparation claimed. Under the 28 December original-key decision, conflicting fresh IDs are rejected before creating invoice, history or items. Preserve the saved snapshots, endpoint and link. An eligible exact retry may republish the same `invoiceID@biller` and frozen payload. Notification owns downstream deduplication. Never force-save, thaw after an uncertain send or take over a preparation whose writer may still complete.
<!-- /rule -->

[Invoice lifecycle](invoice-lifecycle.md) describes cancellation, payment history
and compatibility. Invoice, line and queue writes remain separate operations.
The [original layout and restored admission](invoice-item-isolation.md#rule-placement) retain the existing item key. Historical same-ID line evidence can be ambiguous; preserve it, refuse conflicting new creation, and never infer ownership from a single row or fall back across layouts.

## Preparation and freeze

`UpsertFlow` loads the stored invoice and items before mutation. New invoices
snapshot profile/billee data once. Existing invoices preserve the biller and
billee snapshot unless an explicit billee update is supplied before freeze.
Null display overrides use the original stored defaults, not a new live profile.

The table names the legacy checkpoints. Current rows encode the corresponding
preparation stage inside `LifecycleData` and retain their committed item layout.

| Legacy state | Meaning | Allowed next action |
| --- | --- | --- |
| No state and no token/Delivered | Legacy draft or new invoice | Validate and conditionally claim preparation. |
| `preparing-v1` | One conditional writer owns item replacement | Other requests receive 409. No timed takeover. |
| `retryable-v1` | Item operation definitively failed; previous writer has stopped | Only the same content may claim preparation and replace the partial set. |
| `ready-v1` | Read-back items match the prepared fingerprint | Exact replay avoids writes; edits claim a new preparation; notification may freeze. |
| `frozen-v1`, or a legacy saved token/Delivered | Content may have reached the notification system | Exact replay only. Preserve token, content and saved endpoint. |
| Unknown state version | A newer/unrecognized writer may own the row | Reject with 409; do not downgrade or rewrite. |

Preparation writes the candidate invoice and a unique operation ID using its ETag
(or conditional create for a new identity). It deletes old items with ETag checks,
creates the supplied items without replacement, reads them back, verifies the
fingerprint, and conditionally marks the invoice ready. Partial batches remain
possible. A failed initial claim stops this writer before it changes items.

The original adapter tests observed missing write-response ETags with
Niobium.Database.StorageTable 4.0.60. When a version is missing, the domain
reloads and verifies business content and checkpoint fields before using the
refreshed ETag. A conflicting writer cannot supply its version to this operation.

Before enqueue, [EmailFlow](../src/Niobium.Invoicing.Core/Flows/EmailFlow.cs) orders
the persisted lines and asks the domain to freeze. The domain verifies the
fingerprint and prepares the email parameters before conditionally committing
the freeze, link and endpoint. The flow rechecks eligibility before publishing.

An eligible exact replay republishes the same message identity and content. [Managed-link replay](invoice-recipient-links.md#replacement-revocation-and-notification-replay) stops when the original generation expires, is revoked or is replaced. `Delivered`
remains the first successfully saved enqueue completion time, not provider or
recipient confirmation. No downstream exactly-once guarantee is introduced (B02).

Q21 requires the invoice to stay frozen after an uncertain enqueue outcome, including
legacy records with saved tokens even when a historical send failed. A blank
recipient email still skips notification. Legacy token values remain usable;
an already-frozen legacy invoice with no due date is not silently migrated.

MCP preparation resolves a fresh transient `IssueFlow` for each conditional
allocation attempt. The shared framework caches initialized domains within a
single repository instance, including a newly built parent before persistence.
Sharing that instance between simultaneous preparations could make a competing
operation see an uncommitted parent while its authoritative Table read still finds
nothing. Isolating each preparation keeps the existing conditional-write and
operation-ownership checks intact. Under the restored layout, all new
creations contend on one durable invoice-ID admission reservation before
header/history/items. A definitive pre-write MCP admission conflict with no
matching parent may advance to a different bounded slot. A malformed claim,
uncertain write or matching incomplete parent never authorizes reallocation.
Completed exact retries return the existing receipt without preparing again,
including historical scoped documents. No reservation is automatically
released or a historical committed layout changed. [Original-layout recovery](invoice-item-isolation.md).

## Failure handling

[UpsertFlow.CanReleasePreparation](../src/Niobium.Invoicing.Core/Flows/UpsertFlow.cs)
permits a conditional transition to retryable on storage rejections 400, 404,
413 or 422. Only legacy lines also permit 409 or 412. A [scoped conflict](../src/Niobium.Invoicing.Integration.Tests/BillerInvoiceItemStorageTests.cs)
keeps the preparation claimed. Propagate the original failure. If saving that
checkpoint also fails, both errors are propagated. No notification is attempted before readiness.
After a retryable failure, resubmit the original business content; the flow reads
the partial set and repairs it. Changed recovery payloads receive 409.

Timeouts, cancellation, transport failures and process loss can leave a remote
write outcome unknown. They leave preparation claimed. Automatic lease expiry
would allow an old writer to overwrite new items because the current item schema
has no fencing token. This implementation deliberately has no automatic takeover.

Recovery of an abandoned preparation requires an independently authorized operator
procedure: stop/quiesce the old writer, retain the original request and evidence,
read invoice/items and the current ETag, establish that no old operation can still
complete, and review whether the stored fingerprint matches that original request.
Only then can a conditional recovery transition be considered. No production
recovery command, migration or unsafe force-save endpoint is supplied here. If
the original request or writer outcome is unknown, the invoice remains blocked.

If enqueue or the subsequent Delivered save fails, keep the invoice frozen and
retry the exact request. The queue may already contain the message. Notification
must handle duplicates; never clear the saved token or thaw content to retry.

## Accepted downstream recovery requirements

Notification owns Q28 recovery. [Notification PR #9](https://github.com/niobium-nz/Niobium.Notification/pull/9)
records the live recovery proof. Replaying an invoice preserves the same
notification identity and frozen payload. A deliberate extra copy needs its own
operation identity, not a retry that silently bypasses deduplication.

- Persist a concurrency-safe inbox, provider attempt and retry schedule. Retry an
  uncertain submission multiple times with exponential backoff and jitter within
  the provider's 24-hour idempotency window, always with the same key/payload.
- Preserve the first-submission boundary and next attempt across restarts. An old
  queued message or recovered worker must not start a fresh window accidentally.
- If the outcome remains unknown after the window, hold it for investigation.
  Resolve from provider evidence; otherwise require an explicit resend decision.
- Suppress confirmed submissions durably beyond 24 hours. Provider deduplication
  lifetime is not the retention policy for local message history.
- Verify concurrent/restarted consumers, lost responses, window boundaries and
  attempt exhaustion. Neither Service Bus redelivery nor SDK retries establishes
  this protocol, and no exactly-once delivery guarantee is claimed.

[Invoice lifecycle](invoice-lifecycle.md#provider-delivery-receipts) describes
the authenticated event projection. Operators must keep the enqueue timestamp,
confirmation evidence and cancellation independent.

## Storage and consumer compatibility

The original preparation protocol added seven nullable string columns to Invoice, `IssuanceState`,
`IssuanceFingerprint`, `IssuanceOperation`, `IssuanceDefaultParticulars`,
`IssuanceDefaultReference`, `IssuanceDefaultPaymentInstructions` and
`IssuanceNotificationEndpoint`. They are excluded from ordinary invoice JSON and
messages using JsonIgnore, but the installed framework's table mapper persists
them. Later versions add `LifecycleData` and `McpIssueOperation`. Preserve those
columns and reject unsupported checkpoints before a replace write.

The fingerprint is a versioned SHA-256 of business invoice fields and ordered
line values, excluding storage metadata, token, enqueue timestamp and coordination
fields. Equivalent instants use UTC. Future business-field or serialization
changes need explicit fingerprint compatibility handling before deployment; adding
a field to this contract is not automatically replay-compatible.

Older servers and direct table writers can bypass this protocol, erase columns
with replace writes or change frozen items. They must be reviewed and quiesced
before rollout or rollback. The direct-resource entitlement model is unchanged;
these safeguards govern cooperative Core issuance flows, not arbitrary authorized
table mutations. No live client inventory or safe mixed-version rollout is claimed.

Consult [history](invoice-history.md), [manual payments](invoice-payments.md) and
[recipient links](invoice-recipient-links.md) before changing persisted checkpoints.
