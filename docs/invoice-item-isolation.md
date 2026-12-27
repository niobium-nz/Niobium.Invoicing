# Original invoice-item layout and collision admission (#164)

<a id="rule-placement"></a>

<!-- rule:placement -->
The 28 December owner clarification (Q02/Q16/Q28 #8) accepts potential invoice ID collision, not conflicting creation. Restore original invoice and item keys; reject a conflicting fresh ID before header, history or item writes. Preserve committed historical scoped rows and use their saved layout for existing reads, edits and retries without fallback. The old scoped new-write pilot and migration are superseded, not activated by verifier preparation. Prove strict collision admission and historical compatibility before a separately reviewed writer transition; no destructive migration or new business table.
<!-- /rule -->

**Owner decision, 28 December 2026 NZDT.** The potential for a timestamp invoice
ID collision is accepted; committing a conflicting invoice or its items is not.
Keep the original invoice and invoice-item keys. The previous biller-scoped
new-write design, activation plan, and migration to that layout have been
withdrawn. See [Q02, Q16 and Q28 #8](decisions-and-risks.md#owner-decisions).

This document records the required restoration design. The verifier/custody
preparation includes tests and inert publisher sources, **not** the restored
runtime implementation. The existing writer still runs until a separately
reviewed and accepted transition. No hosted restoration acceptance or data
migration is claimed. The previous
scoped compatibility implementation (#66), TEST ordinary pilot (#67) and
MCP issuance (#121) are historical deployments. Existing scoped invoices are
real compatibility input in both tiers and must stay readable and attributable.
The staged compiler/publisher (#185/#186) was never activated and is no longer
a layout-cutover plan.

## Storage and client dependencies

- `Invoice`: existing biller GUID partition; canonical reverse-millisecond
  invoice row key. No globally unique generation guarantee.
- `InvoiceItem`: original canonical invoice-ID partition; decimal signed
  `long` line ID as row key. No biller/group field or new business key.
- Historical `BillerInvoiceItem`: existing separate table with committed
  biller/ID composite partition. No new invoice selects it. Continue reading
  the exact stored selection, including edits/replay/recovery of existing
  documents, until a separately reviewed disposition. Never copy a line to
  the original partition or downgrade a checkpoint merely to make rollout
  succeed.
- `InvoiceIssueOperation`: already-existing server-private coordination table.
  A reserved non-GUID admission metadata partition holds one immutable
  conditional reservation per invoice ID. It is not an invoice or line and
  does not alter either business table, contract, or key. No table is added.

The Store producer supplies logical lines in its existing `IssueInvoiceCommand`.
HTTP, private queue, and reviewed MCP use the same preparation writer. Preserve
line encodings, monetary values, saved links, frozen notification payloads, and
the operation/history contracts. A public invoice template is unrelated to
storage placement. Direct Table readers and grants remain a separate compatibility
and security responsibility.

## Compatible key and access

The domain validates the request and calculates normalized commercial content
before admission. For a new invoice it performs an exact canonical row-key
query across all historical biller header partitions (including archived rows)
and checks the original item partition for orphan lines. Any matching header
or legacy item row refuses fresh creation; malformed/uncertain storage evidence
fails unavailable, not an assumed empty result. An old orphan in the prospective
owner's historical scoped partition also refuses creation. A successful atomic
conditional Add of the server-private admission row establishes the only
admitted owner/group/initial operation/content fingerprint. Every service
worker takes the same key; an independently generated conflicting ID is rejected
before invoice history, header, items or notification. An observed preflight
is not a substitute for this atomic condition.

A lost claim response, malformed claim or uncertain storage error must not
create business rows. Keep an admitted record through interruption, failure,
archive and soft deletion. An exact same-owner/group/operation/content retry
may reuse the claim, and can resume existing safe preparation/replay; do not
expire, overwrite or release it automatically. A different initial payload cannot reuse an uncommitted reservation. An omitted due date retains the existing server-generated default on an exact retry before any invoice exists; an explicit different due date is not the same initial payload. Ordinary edits of an already committed
invoice retain their explicit upsert/freeze rules, with verification of globally
unambiguous existing original layout ownership before line changes. A normal
same-biller edit under that API is distinct from fresh creation. MCP may try a
different bounded slot only on a definitive pre-write collision with no
matching parent; ambiguous/partially prepared operations keep their original
allocation and recovery protocol. The final history and parent write remain
conditional and are not a cross-table transaction.

The planned admission control has its own runtime integration gate.
[Existing preparation writer](../src/Niobium.Invoicing.Core/Flows/UpsertFlow.cs) ·
[Stored line reader](../src/Niobium.Invoicing.Core/Items/InvoiceItemStore.cs) ·
[Checkpoint](invoice-lifecycle.md#representation-and-compatibility).

The existing historical scoped control derives a Query-only grant for the
recorded owner/group/layout; the original layout retains its existing
owner-bound query grant. This is not a new direct write grant. The restored runtime must deny admission coordination through resource-token
grants, including generic fallback; do not claim this capability from this
verifier-only preparation. Previously issued credentials and independent external entitlements
must be inventoried; repository declarations alone do not establish a
live writer fence. Historical ambiguous original item rows must not be
attributed merely because an owning biller has a matching header.

## Staged rollout and rollback

1. The old plan to activate `BillingOptions__UseBillerScopedItemsForNewInvoices`
   and migrate legacy rows to scoped storage is cancelled. No TEST or PROD
   GitHub environment declaration is required for that plan. Preserve current
   deployed configuration until a separate reviewed publisher transition.
2. Prepare an immutable release storage-admission contract that identifies the
   actual restored writer, not an environment-selected setting. The trusted
   deployed suite/publisher must distinguish historical compiled packages
   lacking the marker from the exact restored compiled admission marker.
   The staging publisher is deliberately predecessor-only: the first exact
   activation must independently authenticate the currently running historical
   native receipt and retained immutable PE as ABI1. It refuses ABI2 even when
   both current and target are marked ABI2. Missing health marker is only an
   unmarked historical observation, not general ABI classification; no later
   ABI2 release or operational rollback is admitted without the separate
   authenticated current custody/PE and writer-stop/drain transition. Omission
   or drift is not approval. Exercise actual original
   placement for all transports, definitive conflicts (including across
   billers), orphan and malformed evidence, exact retries, concurrent writers,
   and old scoped read/edit/receipt continuity before considering TEST acceptance.
3. Inventory all historical parent/item associations including archived
   duplicate IDs and outstanding writers, grants and queue producers. A single
   header is not independent proof of ownership of existing shared item rows.
   Cross-partition header discovery is intentionally fail closed; measure its
   actual bounded cost and correctness on representative TEST data before
   production. No old writer/direct writer may remain capable of creating
   a header or item outside admission during or after transition. The guarded
   runtime alone does not prove that operational fence.
4. Verify independent TEST acceptance, normal reviewed promotion and a
   separately authorized production transition. After the restored contract
   has admitted new writes, an older publisher that bypasses admission is not
   an eligible rollback just because it can parse old invoices. Preserve the
   restored writer contract and historical readers. Any authority, data
   migration/copy, deletion, role change or production cutover requires a
   separately reviewed explicit scope.
5. Preserve existing scoped records and their authoritative checkpoint.
   Reconcile historical duplicate IDs and ambiguous/orphaned rows independently
   before proposing any per-cohort return to the original table. Never merge,
   delete, overwrite or silently reinterpret historical business rows. There is
   no automatic migration in this restoration.

## Read-only legacy key inventory

The deployed TEST suite inspects the canonical legacy partition for its
configured reference invoice. The inventory counts parent rows with the same
invoice row key across all biller partitions, including archived parents. It
also checks whether each line key round-trips as an invariant decimal
`long`, including the full signed range. The report records counts and
whether the parent key is missing, shared or has one candidate that needs
independent attribution.

`test-legacy-item-inventory.json` contains the verified TEST revision and
these counts. With `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` configured,
it also samples up to 16 rows from that biller's invoice partition in Table
key order and checks whether another row exists. Fixture discovery keeps the
report scoped to the single reference partition.
For each canonical invoice key, it reads the matching parents across all
billers and the legacy line partition. If the sampled owner's row version
changes, disappears, or cannot be verified, the report counts that row
separately. The report contains aggregate counts without biller IDs, invoice
IDs or line content. The configured inventory reads share a 60-second deadline.

The sample records malformed keys, shared keys, and the single-parent cases
that still need attribution. Each result is a storage observation. Any historical disposition requires independent line ownership evidence and the source writer fence described above. [Deployed inventory test](../src/Niobium.Invoicing.Deployment.Tests/LegacyItemInventoryTests.cs)

The configured biller sample uses report schema 2 and counts single-parent
partitions whose current lines match a committed biller-attributed preparation.
It compares up to 256 lines, with one additional line read to detect a changed
count. It reads at most 16 committed revisions and 32 revision parts per
invoice. The invoice row version must still match the sample when the check
ends. A matching count describes the observed contents at inspection time.
An undecodable row remains in the raw inventory. Larger histories, incomplete
evidence, queue-originated preparations and later unexplained changes require
a separate review. Fixture discovery retains the schema 1 report.

### Committed preparation evidence

Preparation attribution uses parents whose current checkpoint selects the
legacy table. The raw inventory counts physical parents and legacy lines for
every sampled key, including retained copies under scoped checkpoints.

The service records `PreparationStarted` with the normalized requested
lines before it changes the item table. `PreparationCompleted` verifies the
persisted line values. An authenticated HTTP request records the owning
biller as the actor on both changes. The queue path records the trusted
consumer's authority.
[Preparation](../src/Niobium.Invoicing.Core/Domains/InvoicePreparation.cs) ·
[Authenticated issuance](../src/Niobium.Invoicing.Server/NewInvoice.cs) ·
[Queue consumer](../src/Niobium.Invoicing.Server/IssueInvoiceCommandConsumer.cs)

Use the parent's committed history to look for a completed preparation and
its adjoining attributed proposal for the same biller, group and invoice.
Verify the complete line IDs and business values across both revisions and
the observed legacy partition. Send unfinished, missing or unattributed
preparations and later unexplained changes to reconciliation. A later
observed baseline reflects what the legacy table contained at that time.
A source-partition check and writer fence remain necessary before any authorized historical disposition.

The deployed history case and loopback Table case compare the attributed
proposal and completion with the stored lines. Each then changes a line
without updating the parent and checks that the later observation differs
from the proposal.
[Deployed history case](../src/Niobium.Invoicing.Deployment.Tests/InvoiceHistoryTests.cs) ·
[Loopback history case](../src/Niobium.Invoicing.Integration.Tests/InvoiceHistoryStorageTests.cs)

## Evidence and acceptance

Historical evidence from [#66](https://github.com/niobium-nz/Niobium.Invoicing/pull/66),
[#67](https://github.com/niobium-nz/Niobium.Invoicing/pull/67) and
[#121](https://github.com/niobium-nz/Niobium.Invoicing/pull/121) demonstrated the
former placement and scoped checkpoint behavior. It is not evidence for
restored fresh creation. Keep the exact-range SAS, retained-copy, history and
historical-reader regression cases; replace the former fresh scoped-creation
expectation with exact original placement and collision no-create cases.
Read-only inventory, full deployed TEST qualification, protected review and
any actual migration/PROD disposition remain separate receipts.
