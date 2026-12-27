# Invoice preparation, replay and recovery

Current cancellation/payment-history behavior and the versioned checkpoint fence are documented in [invoice lifecycle](invoice-lifecycle.md). Historical evidence below retains its original scope.

B01 uses the existing biller/invoice key and Niobium's ordinary conditional save.
It does not make the invoice row, item partitions and queue transactional. Item
keys remain unchanged under Q16. The original risk was a shared item
partition across billers. The owner's later 28 December 2026 clarification
requires atomic admission before a conflicting new invoice or items can exist;
retain historical compatibility and the separate release/writer fence in
[the restored layout plan](invoice-item-isolation.md).

## Preparation and freeze

`UpsertFlow` loads the stored invoice and items before mutation. New invoices
snapshot profile/billee data once. Existing invoices preserve the biller and
billee snapshot unless an explicit billee update is supplied before freeze.
Null display overrides use the original stored defaults, not a new live profile.

| Persisted state | Meaning | Allowed next action |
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
possible. Invoice concurrency conflicts happen before this writer changes items.

Niobium.Database.StorageTable 4.0.60 returns ETags on reads but drops them from
write result models. After such writes the domain reloads and verifies both the
business content and checkpoint fields before using the refreshed ETag. An
intervening writer produces a conflict rather than silently lending its version
to this operation. Local Azurite integration tests exercise this actual adapter.

Before enqueue, `EmailFlow` verifies the persisted items and conditionally saves
the frozen state, fingerprint, link representation and invoice endpoint. It then constructs
the notification from that snapshot with stable item order and culture formatting.
An eligible exact replay republishes the same message identity and content. [Managed-link replay](invoice-recipient-links.md#replacement-revocation-and-notification-replay) stops when the original generation expires, is revoked or is replaced. `Delivered`
remains the first successfully saved enqueue completion time, not provider or
recipient confirmation. No downstream exactly-once guarantee is introduced (B02).

Q21 explicitly approves freezing after an uncertain enqueue outcome, including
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

Definitive item rejections (400/404/409/412/413/422) permit a conditional transition
to retryable and propagate the original failure. If saving that checkpoint also
fails, both errors are propagated. No notification is attempted before readiness.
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

Q28 settles the B02 business policy; implementation belongs in Notification after
its delivery safeguards are installed. Replaying an invoice preserves the same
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

Q28 also defines the following B06 lifecycle: authenticated provider events must
confirm recipient mail-server acceptance before marking Delivered. Queue/provider
acceptance remains Delivering. Preserve old enqueue timestamps with unknown
confirmation, without resending historical invoices. Invoice cancellation remains
independent: permit it at any delivery stage before any payment ever occurred,
retain history and show Cancelled through the existing link. Best-effort send
suppression cannot recall an email, and late delivery cannot undo cancellation.
These rules require new implementation; they do not reinterpret the current
Delivered column or add a production recovery command.

## Storage and consumer compatibility

Seven nullable string columns are added to Invoice: `IssuanceState`,
`IssuanceFingerprint`, `IssuanceOperation`, `IssuanceDefaultParticulars`,
`IssuanceDefaultReference`, `IssuanceDefaultPaymentInstructions` and
`IssuanceNotificationEndpoint`. They are excluded from ordinary invoice JSON and
messages using JsonIgnore, but the installed framework's table mapper persists
them. Real adapter tests cover this distinction. No key, table or package version
changes, automatic backfill, or production migration are performed.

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

See [implementation progress](implementation-progress.md) for acceptance evidence,
remaining deployment checks and decisions. B06 confirmation/cancellation and B08
audit/history/retention remain separate work, not meanings of these internal states.
