# Direct storage retirement and original invoice-item layout (#164)

> **Staged plan.** The inventory below records an earlier consumer baseline.
> [Owned queries](interfaces/owned-application-queries.md) and
> [billee commands](interfaces/owned-billee-commands.md) now exist in source.
> Their presence does not establish consumer adoption, grant retirement or production migration.
> Check [current placement](invoice-item-isolation.md) and [publisher activation](reviewed-release-activation.md)
> before relying on a proposed stage.

This is a source inventory and staged design, not a production migration, grant change, storage cleanup or claim that all external clients have been inventoried. Baseline Invoicing protected main `d953c8af33633242c781699ed6e5443fac39bff5`, checked against the active operations/Identity candidate and the architecture WIP. Portal `bb425e61782dc3fa9e3680767cc3d1d00d2dec73` (local development only, owner-confirmed; no hosted Portal). Store `422020b99417f72c95ff113644aacd8827f4a398`.

## Observed supported consumers and authority

| Path | Current behavior established from source | Retirement dependency |
| --- | --- | --- |
| Portal invoice/billee listing and lookup | Closed shared authenticated Table repositories for Invoice, Billee and legacy InvoiceItem. Uses user-partitioned list domains; Billee selection loads the profile and builds a local invoice draft. The checked UI exposes Billee listing/issue, not a direct Billee edit/disable or Billable screen. | Retain owned query contracts until a replacement normal bearer API is implemented and verified. No inference from generic repository support that a specific write UI exists. |
| Portal invoice detail and save | Committed layout selects the legacy item Table query or existing authenticated logical-items GET for scoped invoices; unknown/failed reads have no fallback. Save uses normal server invoice issuance with no notification. Existing older invoices are read-only. | Move legacy detail to the logical read API with equivalent authorization, historical content safety and failure semantics; preserve current server save and age policy. |
| Normal HTTP | Server owns authenticated invoice issuance, lifecycle, logical-item read, token and document rendering. The historical TEST pilot selected scoped and ordinary PROD remained original. | Restore all new issuance to original layout with atomic ID admission; preserve the historical committed selection. |
| Private Store queue | Store references Contracts 2.0.121, creates logical lines in memory, and enqueues IssueInvoiceCommand with embedded Billee and its existing notification intention. It does not need physical line-table coordinates in these checked paths. | Preserve command/line serialization, trusted producer boundary, exact retries, existing notification behavior and old committed-layout reads. Inventory any other deployed producer before the restored writer contract is activated. |
| MCP reviewed issuance, preview, browsing, Billee directory | Server-owned use cases; historical reviewed issue selected scoped from first preparation; the planned restored contract selects original, validates owner/group, reviewed quote, explicit exact operation and no notification. Billee directory already owns conditional edits, durable disablement and prior snapshot protection. Browse does not infer attribution from unverified legacy lines. | Reuse these domain/application capabilities behind any new normal HTTP directory adapter, not a parallel mutation implementation. No scope or role expansion by migration. |
| Direct Table / SAS | Source defaults: Invoice personalized Query; legacy and scoped InvoiceItem Query via committed-parent control; Billee personalized Query/Add/Delete/Update; Billable Query/Add/Delete. Existing linked-role and external entitlements can add independent grants. Old tokens remain usable up to their effective expiry. | Inventory actual external clients, managed credentials and retained grants before retirement. Verified equivalent routes and token-lifetime/credential retirement are gates, not assumptions. |

Source: [Portal composition](https://github.com/niobium-nz/Niobium.Invoicing.Portal/blob/bb425e61782dc3fa9e3680767cc3d1d00d2dec73/Niobium.Invoicing.Core/DependencyModule.cs), [Billee domain](https://github.com/niobium-nz/Niobium.Invoicing.Portal/blob/bb425e61782dc3fa9e3680767cc3d1d00d2dec73/Niobium.Invoicing.Core/BilleeDomain.cs), [invoice domain](https://github.com/niobium-nz/Niobium.Invoicing.Portal/blob/bb425e61782dc3fa9e3680767cc3d1d00d2dec73/Niobium.Invoicing.Core/InvoiceDomain.cs), [Store producer](https://github.com/niobium-nz/Niobium.Store/blob/422020b99417f72c95ff113644aacd8827f4a398/src/Niobium.Store.Core/Flows/InvoiceFlow.cs), [Store order](https://github.com/niobium-nz/Niobium.Store/blob/422020b99417f72c95ff113644aacd8827f4a398/src/Niobium.Store.Core/Domains/OrderDomain.cs), [server grants and API](api-and-messaging.md#resource-token-and-direct-table-contract), [item isolation](invoice-item-isolation.md).

The indexed organization search found Store as a separate package/queue producer and no additional Billable mutating application. That is **not** proof that no other private/external/unindexed/deployed consumer exists. In particular, a direct Billee grant remains available even if the currently checked Portal does not use it for editing; the TEST browser fixture itself has historically seeded via the approved synthetic Billee grant. The source registrations are not a live inventory of Azure user/role grants, outstanding credentials or actual traffic. Do not enumerate real subjects or credential values solely to prepare this design.

## Owner decision and independent permission retirement

The 28 December 2026 correction supersedes the former scoped placement endpoint,
explicit configuration request and legacy-to-scoped migration stages. Keep
the source/current deployed distinction: the [original layout restoration](invoice-item-isolation.md)
is the required planned runtime change, not a claim that live configuration or stored records have changed.
Every new invoice must use original business keys and a collision must refuse
creation before business writes; historical scoped rows retain their committed
location and compatible consumers.

Direct-storage retirement remains independently scoped. Expose equivalent
owner/group-authorized server operations before retiring a grant. Coordinate
Portal and Store contracts separately, verify actual use, token lifetime
and external authority, and preserve read/queue/replay/notification behavior.
No new direct write client or external permission is introduced. A proposed
server operation is not a reason to invent an unused Billable mutation API.

## Delivery sequence

1. Inventory current source and deployment, using bounded aggregate-only
   evidence, including historical layout/ambiguous ID census and actual
   cooperating writers/external grants. Distinguish samples from complete
   cohort inventory.
2. Verify original-placement ID admission and historical-read compatibility
   in local and protected TEST evidence. The trusted deployment suite and
   publisher must independently identify the exact restored contract.
   Exercise HTTP, private queue, reviewed MCP, duplicate ID/no business
   writes, exact retries, orphan/uncertain state and historical rendering.
3. Only after the operational writer fence and tested rollback compatibility
   are established, use a separately authorized production transition.
   No forced old deployment, setting flip or activation of the abandoned
   scoped publisher.
4. Historical scoped disposition and legacy grant retirement are separate
   decisions: verify exact cohort ownership, existing effective access,
   preservation and independently tested recovery. Do not delete or
   migrate real records merely to make the reversion pass.
5. Prefer protected reviewed workflows and aggregate receipts without raw
   identifiers, payloads, credentials or role values. Default to read-only
   inventory or isolated TEST. No broader production data/role changes.

The current source/issue decision is not implementation acceptance. The
active protected main baseline and the former inert publisher remain unchanged
until their corresponding reviewed release steps occur.
