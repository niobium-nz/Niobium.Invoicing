# Invoice operator entitlement administration — isolated acceptance

Tracking: [Invoicing #165](https://github.com/niobium-nz/Niobium.Invoicing/issues/165), shared authority [Niobium #44](https://github.com/niobium-nz/Niobium/issues/44), authoritative Profile #160 and semantic storage #158.

This source is a proof candidate, not a deployment or real assignment. The signed framework release 5.0.164 supplies both the conditional Role capability and private receipt ledger; the product owns only the existing-group eligibility policy, its browser form and server endpoints.

- Operators use the same-tier Invoicing host's `/operations/entitlements` page, the existing shared Identity email verification and application token exchange. No command-line tool, additional credential, browser extension, data export or separate token issuer.
- The separate explicit `INVOICING.OPERATIONS.ADMIN` stored membership is required to manage only `INVOICING.OPERATIONS.READ`. It is deliberately not a default role, not managed through this UI, and not equivalent to the read-only incident entitlement. Initial explicit administrator provisioning requires a separately agreed existing authority; this change does not bootstrap or assign any real operator.
- Application and actor come exclusively from the shared validated application bearer; target input is an existing biller's subject GUID. Neither an arbitrary role nor a target application can be supplied. The owning policy checks existing exact BillerHome and authoritative active Profile for actor and target, rechecks fresh stored administrative membership, forbids self-management and never creates/reassigns a biller. Receipt-only reconciliation retains a known existing same-group historical target but cannot change membership.
- Read current state, choose grant or revoke, submit one conditional operation with exact observed opaque version and generated operation ID. Shared authority owns durable intent, conditional membership, completion and retry/receipt certainty. On uncertainty, use the same displayed operation ID and subject to check the prior receipt. Do not infer application state from a lost response, run manual Role-table writes, or silently resend a new operation. Once confirmed, refresh state. Previously issued READ access tokens keep their existing limited validity; role revoke affects fresh shared token issue, not a separate session revocation.
- Private storage schema guarantees the existing shared `Role` table and adds `RoleProvisioningOperation`, each exactly once. No Azure role assignment, default entitlement, permission elevation, raw Role-table operator instruction, production data change or token/session invalidation occurs in this candidate.
- Acceptance: exact independent code and security review; full isolated signed package/Functions/emulator regression; actual same-environment synthetic admin/ordinary roles, existing same-group biller read/grant/revoke/receipt and newly issued bearer verification; wrong group/role, revoked/stale administrator, invalid/foreign resource, same-origin and uncertainty tests. Before any actual rollout reconcile #158 and shared framework HTTP failure handling #48; use approved isolated synthetic fixtures only. A real initial admin assignment and production enablement remain separately scoped, not implied by this candidate.



## Source custody successor: no live operator administration enabled

This successor preserves the previously proven shared policy and emulator fixture
while rebasing on the signed .160/.164/.169 Profile/Identity/Platform graph. It
uses the current shared `InvoiceApplicationAuthorization.Resolve` rather than
duplicating principal binding. Administration is a separate immutable explicit
`InvoiceOperations:OperatorAdministrationEnabled` capability. Missing/false
means disabled irrespective of host label; invalid configuration refuses, and a
conflicting repeat composition fails. No shared administration service or actor
policy is registered until explicitly enabled. The three operation functions and
administration page/session refuse before authority/credential access when
disabled; the existing incident read and session remain independent. The
credential-free local storage fixture opts in via the same configuration
composition, not a special runtime path. All five actual function declarations
are included in the v2 package application descriptor; normal route/trigger
metadata comes from compiled attributes, with exact typed request and response
models.

This is source-only custody, **not deployment-ready or accepted**. The existing
separate enabled deployed synthetic fixture (including temporary local-to-fixture
admin role lifecycle) remains only on prior proof branch; it is deliberately not
carried into ordinary deployed tests before separate exact scoped approval.
Do not enable a real user or issue a new role/grant. The normal reviewed CI/CD
configuration and private ledger table lifecycle are separate prerequisites:
no live table, secret, setting or host change here. Complete the current #136
rollback flow and #160 shared Profile integration, then qualify ordinary
disabled-mode and separately approved enabled synthetic TEST paths through
actual standard review, configuration, package descriptor, and hosted tests.
A previous package lacking these new declared functions is not an assumed
compatible rollback target. No proof-only workflow or environment override.

## Post-#176 source custody

Rebased onto the exact signed authoritative Profile WIP based on merged #176. The original 17 candidate paths have identical base blobs; all product/test source remains byte-identical to `246469a38408a7458a11d74a34d63f441afb1661`. Prior immutable package proof and local real Functions 54 HTTP/MCP cases plus actual isolated shared storage/role/receipt **1/1** (zero failed/skipped) are recorded at [#165 receipt](https://github.com/niobium-nz/Niobium.Invoicing/issues/165#issuecomment-8092006885). Those are not actual deployed acceptance; ordinary release/real enabled authority and ledger lifecycle remain staged after #136/#160 as above. No runtime configuration or grant change.
