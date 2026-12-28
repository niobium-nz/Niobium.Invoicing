# Implementation status and verification

Use this index to locate the current behavior guide. A source capability, an enabled feature and an accepted deployment are separate claims. Verify the exact revision and environment before claiming readiness. [Hosted receipts for 26 December 2026](operations/verified-hosted-receipts-2026-12-26.md) and the [historical research ledger](evidence/implementation-progress.md) record bounded evidence.

## Roadmap status

| Decision | Present in source or evidenced | Remaining boundary |
| --- | --- | --- |
| <a id="b01"></a><a id="b03"></a>B01, B03 | [Conditional preparation, freeze and exact replay](invoice-recovery.md) and [billing validation](billing-validation.md) | Direct writers and uncertain outcomes require separate handling. |
| <a id="b02"></a>B02 | [Notification recovery release](https://github.com/niobium-nz/Niobium.Notification/pull/9) | A deliberate extra copy needs a distinct audited operation. |
| <a id="b04"></a><a id="b07"></a>B04, B07 | [Review and approval](pr-approval-handoff.md), [deployed integration](integration-tests.md) and [protected release](reviewed-release-activation.md) | Recheck active TEST, exact approval and current deployment evidence on every change. A staged publisher has no runtime effect. |
| <a id="b05"></a>B05 | [Committed item layout](invoice-item-isolation.md) and [owned queries](interfaces/owned-application-queries.md) and [commands](interfaces/owned-billee-commands.md) | Historical MCP and TEST pilot scoped writes remain deployed until separate transition. The 28 December #164 owner decision restores original keys and rejects conflicting fresh IDs before header/history/items. Preserve existing scoped records; verifier/custody preparation is not restored runtime acceptance. [Restoration and retirement](direct-storage-retirement.md) have separate gates. |
| <a id="b06"></a>B06 | [Delivery, failure and cancellation](invoice-lifecycle.md) | Reconcile uncertain legacy payment evidence before cancellation. |
| <a id="b08"></a>B08 | [Committed history and soft deletion](invoice-history.md) and [TEST rehearsal](recovery-rehearsal-operations.md) | [Retention clock and holds](decisions-and-risks.md#proposed-retention-review), recovery ownership and account-level proof remain separate. |
| <a id="b09"></a>B09 | [Display overrides](billing-validation.md) | Versioned template selection is deferred. |
| <a id="b10"></a>B10 | [Registration](identity-business-binding.md), [MCP permissions](mcp-workflow-authorization.md), [reviewed issuance](mcp-invoice-issuance.md) and [manual payments](invoice-payments.md) | Issuing never authorizes a send. Payment processor integration is deferred. |
| U01 | [Calculation review](invoice-calculation-policy.md) | Preserve current totals pending an approved versioned policy. |
| U02 | [Legacy and managed recipient links](invoice-recipient-links.md) | Verify tier-specific activation and signing configuration separately. |

## Current dependency and client acceptance

The [28 December 2026 accepted shared Profile and Identity releases](niobium-integration.md#accepted-dependency-evidence-28-december-2026)
record the completed #160 and Identity #27 dependencies and the delivered
Invoicing display-only #170 portion. Private/published MCP client acceptance
and broader authority consolidation remain separate claims. See [current client verification](invoice-mcp.md#discovery-and-verification)
and the [read-only missing-record guidance](invoice-mcp.md#finding-an-expected-invoice-or-billee);
neither implies that an empty search means records were deleted.

## Current package recovery acceptance

The [28 December compatible TEST recovery and return-current](release-rollback.md#accepted-compatible-test-recovery)
proves the exact accepted same-compatible package pair, actual synthetic refresh
and owned-invoice continuity, and successful normal return to reviewed main.
This is separate from persisted invoice/account recovery, restored-writer
transition, genuine ChatGPT-signed client continuity and actual PROD restoration.

## Earlier checkpoints

These links retain historical citations. Use the current guides above to design changes.

### B10 Invoicing-owned MCP OAuth

[Historical rollout and evidence](evidence/implementation-progress.md#b10-invoicing-owned-mcp-oauth) · [Current OAuth guide](authentication-and-mcp-oauth.md)

### Public registration verification

[PR #104 and subsequent registration checks](evidence/implementation-progress.md#public-registration-verification) · [Current environment readiness](environment-configuration.md#environment-readiness)

### B08 retained-copy recovery drill

[Scoped drill evidence](evidence/implementation-progress.md#b08-retained-copy-recovery-drill) · [Current rehearsal procedure](recovery-rehearsal-operations.md)

### U02 owning-biller link operations

[Original TEST checks](evidence/implementation-progress.md#u02-owning-biller-link-operations) · [Current link policy](invoice-recipient-links.md)

### Feature delivery policy follow-up (2026-10-30)

[Historical deployment evidence](evidence/implementation-progress.md#feature-delivery-policy-follow-up-2026-10-30) · [Current delivery procedure](delivery-and-operations.md)

### Queue measurements continuation: 2026-11-11

[Historical checks](evidence/implementation-progress.md#queue-measurements-continuation-2026-11-11) · [Queue measurements](queue-observability.md)
