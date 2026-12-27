# Biller-scoped invoice-item storage

<a id="rule-placement"></a>

<!-- rule:placement -->
Q16 and Q28 #8 require compatibility across both layouts. Reviewed MCP issuance always selects biller-scoped lines. Ordinary HTTP and queue issuance currently select scoped lines only with the pilot flag enabled in TEST. Reads, edits and retries follow the committed invoice layout without fallback. A single parent does not prove legacy ownership. Production migration requires separate authorization.
<!-- /rule -->

[InvoiceItemPlacementPolicy](../src/Niobium.Invoicing.Core/Items/InvoiceItemPlacementPolicy.cs)
selects the layout for new invoices. [Server composition](../src/Niobium.Invoicing.Server/DependencyModule.cs)
supplies the ordinary policy. [The collision test](../src/Niobium.Invoicing.Integration.Tests/InvoiceMcpIssueStorageTests.cs)
checks reviewed issuance alongside legacy HTTP and queue requests.
The original assessment used `99c5257`. Its package references describe that baseline.

[Owner decision](decisions-and-risks.md#q28-business-decision-follow-up) · [Current client inventory and retirement plan (#164)](direct-storage-retirement.md)

## Storage and client dependencies

The invoice uses a biller GUID partition and a canonical reverse-millisecond
invoice row key. The legacy item table uses the invoice row key as its partition. A
line has a decimal `long` row key. The pinned adapter formats the full
`long` value, while the public `InvoiceItem.BuildRowKey` helper accepts
`int`. A legacy row contains the parent issue instant through its key.
It has no persisted biller or management group to attribute the row.
[Invoice](../src/Niobium.Invoicing.Contracts/Invoice.cs) ·
[InvoiceItem](../src/Niobium.Invoicing.Contracts/InvoiceItem.cs) ·
[Table adapter 4.2.66](https://github.com/niobium-nz/Niobium/blob/5c527723a607c1d03c002d4aa70531c9a55a767e/Niobium.Database.StorageTable/DBEntityHelper.cs)

Upsert and repair, email, public and diagnostic HTML, and history capture
use the invoice's selected item partition. Legacy invoices use the bare
invoice key.
[Upsert](../src/Niobium.Invoicing.Core/Flows/UpsertFlow.cs) ·
[Email](../src/Niobium.Invoicing.Core/Flows/EmailFlow.cs) ·
[HTML](../src/Niobium.Invoicing.Core/Flows/HTMLFlow.cs) ·
[History](../src/Niobium.Invoicing.Core/Domains/InvoiceHistory.cs)

The indexed `niobium-nz` source search for `InvoiceItem` and
`Niobium.Invoicing.Contracts` identified Store as a separate application
consumer. At `1e705e5`, Store builds and adjusts invoice lines in memory and
publishes them in `IssueInvoiceCommand`. Preserve that command and line
representation through the storage change. Inventory the deployed legacy UI,
direct Table clients, active grants and cooperating writers before cutover.
[Store order](https://github.com/niobium-nz/Niobium.Store/blob/1e705e560a40c04aaeef35ed41d292c40800efa0/src/Niobium.Store.Core/Domains/OrderDomain.cs) ·
[Store producer](https://github.com/niobium-nz/Niobium.Store/blob/1e705e560a40c04aaeef35ed41d292c40800efa0/src/Niobium.Store.Core/Flows/InvoiceFlow.cs)

For a legacy invoice the ownership control checks the parent under the authenticated
biller and issues a Query grant for one legacy partition. Scoped grants use the
[committed parent layout](#compatible-key-and-access). The framework accepts the
first applicable grant, including externally configured entitlements. Issued
SAS credentials authorize queries until their expiry or effective revocation.
The application's default SAS lifetime is one day.
[Resource-token contract](api-and-messaging.md#resource-token-and-direct-table-contract) ·
[SignatureService 4.2.80](https://github.com/niobium-nz/Niobium/blob/e82065df679af28d78b02ce1b25d78b970c57172/Niobium.Platform.Identity/SignatureService.cs)

The direct Table repository assessed at 4.2.66 defaults the table name to its model type.
It also decodes the legacy item partition as a reverse timestamp. Changing
only the table in the legacy repository still fails to read a biller-scoped
line. The loopback storage case proves that boundary and reads both scoped
partitions with their new model.
[Table repository 4.2.66](https://github.com/niobium-nz/Niobium/blob/5c527723a607c1d03c002d4aa70531c9a55a767e/Niobium.Database.StorageTable/CloudTableRepository.cs) ·
[Biller-scoped storage case](../src/Niobium.Invoicing.Integration.Tests/BillerInvoiceItemStorageTests.cs)

The storage case also compares a retained legacy line with its scoped copy
before a conditional edit. After that edit, the scoped values differ from the
retained source, and both the source version and the other biller's line version
remain stable.

## Compatible key and access

The separate `BillerInvoiceItem` table uses a partition derived
from the canonical biller GUID, an underscore, and the canonical invoice row
key. The decimal line ID, the `InvoiceItem` command JSON, full invoice ID,
saved-link URLs, monetary values, frozen notification payloads and committed
history formats are independent of the line layout. Before copying, verify
the raw source row key and reconcile keys that cannot round-trip losslessly.
[Storage model](../src/Niobium.Invoicing.Core/Items/BillerInvoiceItem.cs) ·
[Model contract rules](model-contracts.md)

The invoice's saved `IssuanceState` selects the line store. The scoped
`lifecycle-biller-lines-v1` checkpoint requires a valid lifecycle snapshot
with a committed history reference. Lifecycle writes preserve that selection.
An earlier lifecycle writer rejects the checkpoint before replacing the
parent row. The TEST pilot pairs the initial scope selection with the
first committed preparation proposal, before the first line write.
It checks that the prospective scoped partition is empty and uses the
saved checkpoint to complete and retry preparation. A scoped write conflict
keeps the preparation fenced for recovery. Production ordinary HTTP/queue
issuance creates new invoices on the legacy layout. New MCP issuance selects
the scoped layout from its first committed preparation in either environment,
without migrating any existing invoice; recovered MCP allocations reject a
matching parent that does not select scoped lines.
[Item store](../src/Niobium.Invoicing.Core/Items/InvoiceItemStore.cs) ·
[Checkpoint](invoice-lifecycle.md#representation-and-compatibility)

The application resource control checks the owning biller and management
group and derives the exact partition on the server. It grants Query only.
The control runs first and rejects unauthorized scoped requests and legacy
requests from an owner whose invoice uses the scoped layout. Clients use
the table and partition returned by the grant, including when paging. The
deployed case exercises the grant, HTTP edit, history, and rendered response
for an owned TEST invoice.
[Client request and permissions](api-and-messaging.md#resource-token-and-direct-table-contract) ·
[Deployed case](../src/Niobium.Invoicing.Deployment.Tests/BillerInvoiceItemDeploymentTests.cs)

## Staged rollout and rollback

1. Deploy readers and writers that understand both stores, initially selecting
   legacy by default. Inventory clients, credentials and cooperating writers.
   Upgrade direct clients and verify the new grant. Before enabling the new
   location for an invoice, stop issuing legacy grants for it and account for
   outstanding SAS and external access. The scoped TEST retained-copy case
   covers the selected lines, committed history, payments and rendered invoice.
   Verify backup and recovery at the proposed rollout scope.
2. Use the TEST deployment's scoped-issuance pilot to verify key isolation
   from the first line write. The case issues an invoice for the configured
   TEST biller with a synthetic billee and verifies the committed checkpoint,
   scoped line, and initial history.
   [Pilot case](../src/Niobium.Invoicing.Deployment.Tests/BillerInvoiceItemDeploymentTests.cs)
3. Before moving existing invoices, enumerate candidate parents by legacy
   partition across billers, including retained archived parents. Require
   attributable source evidence even when the inventory lists one parent.
   Hold shared, orphaned or inconsistent partitions for reconciliation. A
   committed history revision can support reconciliation. History observed
   through the legacy item key needs independent ownership evidence.
4. Fence the entire source partition during copy and cutover, including
   competing invoice creation and direct writers. Settle active or uncertain
   preparation before relying on that fence. Copy under a guarded migration
   claim, verify count, keys and business content by reading the destination
   back, then conditionally commit the selected location and copy identity on
   the invoice's ETag. A retry checks that identity before resuming. Readers
   use the committed location. A missing or mismatched destination at cutover
   enters recovery. Extra candidate rows stay outside normal reads.
5. Keep the source for reviewed recovery. Before writes diverge, a verified
   source may be reselected conditionally once access and writer safety are
   established. After destination-only writes, pause further migrations and
   retain the release that can read both locations. The new location remains
   authoritative for migrated invoices. Any return to the legacy layout then
   needs a separate verified migration.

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
that still need attribution. Each result is a storage observation. Cutover
requires independent line ownership evidence and the source writer fence
described above. [Deployed inventory test](../src/Niobium.Invoicing.Deployment.Tests/LegacyItemInventoryTests.cs)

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
The source-partition check and writer fence remain necessary before a copy.

The deployed history case and loopback Table case compare the attributed
proposal and completion with the stored lines. Each then changes a line
without updating the parent and checks that the later observation differs
from the proposal.
[Deployed history case](../src/Niobium.Invoicing.Deployment.Tests/InvoiceHistoryTests.cs) ·
[Loopback history case](../src/Niobium.Invoicing.Integration.Tests/InvoiceHistoryStorageTests.cs)

## Evidence and acceptance

An isolated check with the historical StorageTable 4.2.66 mapper round-tripped
five legacy decimal line keys, including both `long` limits and a timestamp
line ID. The two proposed partitions for synthetic billers with the same
invoice row key mapped distinctly, with the same line key retained in each.
An isolated Azurite 3.37.0 check using Azure.Data.Tables 12.12.0 wrote six
lines across both ranges and read them back with partition-filtered paging.
The library signed each credential with the expected exact range and read
permission. Azurite rejected both insert probes. Point reads and unfiltered
queries still returned rows outside the signed range.

The Azure TEST probe uses the existing item table and two marked synthetic
partitions with the same invoice ID and five matching line keys. It signs a
read-only grant for each partition, requests both partitions in a paged query,
and checks point reads, missing out-of-range rows and write denial. An independent
fixture read verifies that the excluded rows exist. The probe cleans its own
rows using their markers and ETags. The legacy grant test exercises the service
endpoint and its current partition format. [Deployed SAS tests](../src/Niobium.Invoicing.Deployment.Tests/ResourceTokenTests.cs)

Before migrating existing rows, verify the selected internal table, parent-based
grants, retained links, group checks and every deployed direct-table client. Test interrupted copy, a lost commit response, concurrent preparation
and duplicate commands. Verify totals, history reads, archive visibility,
frozen replay and rollback before and after destination writes.
