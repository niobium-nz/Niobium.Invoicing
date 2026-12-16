# Product and requirements

[Public biller registration](identity-business-binding.md) is the agreed product
rule in both environments. A valid Identity user can enroll for free after
sign-in. A private ChatGPT client registration controls client access. It
does not select customers. Registration works from a valid app-specific Identity assertion.

## Purpose, people and scope

**Owner-confirmed, [Q01/Q02](decisions-and-risks.md#owner-decisions):** the product is an invoicing service for small businesses, designed to become accessible through their AI agents. It owns invoice calculation, issuance, simple tax calculation and notification, with optional payment collection/direct debit and invoice/payment reconciliation planned. It is not an accounting system.

Historical usage was one owner issuing invoices through a separate UI, plus private automatic issuance from Niobium.Store. The UI is planned for decommissioning. The first [MCP increment](invoice-mcp.md) uses role-scoped biller access for status and draft previews. Dedicated machine delegation remains a design task.

| Actor or term | Meaning and responsibility |
| --- | --- |
| Management group / invoicing tenant | Groups separate biller businesses; intended shared defaults include tax, language, region and timezone. No management-policy engine is implemented here. |
| Biller | Business issuing invoices to its own customers, with its own access, contact and payment details. Exactly one management group per biller (Q12). |
| Billee | Customer receiving an invoice. Need not register or possess a service user principal to follow an invoice link. |
| Agent / historical UI | Consumer acting for a biller. The MCP OAuth grant covers status reads and approved draft operations for the mapped biller and management group. |
| Niobium.Store | Owner-confirmed private producer of `IssueInvoiceCommand` messages. Its implementation was outside discovery scope. |
| Notification sender tenant | The invoicing biller, with sender branding/address managed by the separate Notification service. |
| Service owner/operator | Product owner confirmed these requirements. Future support, release ownership and escalation commitments remain Unknown. |

For example, an invoicing management group can oversee a restaurant and a playground. Each business issues invoices independently. A restaurant invoice notification identifies the restaurant as sender, not the management group.

## Journeys and capability status

| Capability | Current status | Evidence / intended behavior |
| --- | --- | --- |
| Calculate and persist an invoice | Implemented with validation/concurrency gaps | `Invoice.BuildNew`, `InvoiceDomain.UpdateAsync`, `UpsertFlow.RunAsync`; [data model](domain-and-data.md) |
| Issue from HTTP | Implemented | `NewInvoice.Run` checks biller/group claims, saves, and explicitly disables notification |
| Issue from private integration | Implemented | `IssueInvoiceCommandConsumer.Run` invokes issue flow, optionally notifying |
| Render HTML invoice | Implemented | `GetHTMLInvoice.Run`, `HTMLFlow.RunAsync`; anonymous link with token |
| Queue email notification | Implemented | `EmailFlow.RunAsync`; recipient delivery is not confirmed |
| Biller direct table access | Implemented framework path | Entitlements/resource SAS in Server registration; historical UI use (Q05) |
| Tax-inclusive HTML grand total | Implemented | Subtotal plus tax produces final grand total; Q09 does not require tax-inclusive unit prices |
| Comprehensive billing validation | Partial | Owner acknowledges gaps from trusted single-user history (Q03) |
| Replay-safe issuance and downstream email idempotency | Implemented safeguards; live B02 recovery verified | Conditional preparation, state-preserving replay and frozen content are implemented here. Notification requires durable submission for every queued tenant; its live scheduled recovery proof passed in [Notification PR #9](https://github.com/niobium-nz/Niobium.Notification/pull/9). |
| Edit before sending, freeze at enqueue | Implemented for cooperative Core flows | Q04/Q10/Q21; upsert loads the existing aggregate and conditional preparation/freeze protects it. Uncoordinated direct storage writers remain outside that guarantee. |
| Cancel only before any payment | Implemented | Authenticated cancellation, preserved links and reconciliation for unknown history. [Lifecycle](invoice-lifecycle.md) |
| Delivery confirmation | Verified in Azure test and deployed | A verified recipient mail-server receipt updates invoice status. Legacy enqueue-only records retain unknown confirmation. [Release evidence](https://github.com/niobium-nz/Niobium.Invoicing/pull/36) |
| Manual bank-transfer settlement | Implemented | Authenticated immutable receipts, partial and full reversals, exact retries and committed balances record external payment evidence. [Payment contract](invoice-payments.md) |
| Processor collection/direct debit/reconciliation | Planned | No processor integrations or reconciliation workflows |
| MCP tools | Status, draft preview and saved drafts deployed | The [private ChatGPT pilot](authentication-rollout.md#chatgpt-verification-before-cutover) uses Invoicing OAuth. See [verification evidence](implementation-progress.md#b10-invoicing-owned-mcp-oauth) for the client and deployment status. |
| Ten-year retention and version audit | Committed history and authenticated browsing delivered. Audited soft deletion in verification. | Ten-year retention clock, holds and operational recovery targets still need validation. [History](invoice-history.md) |
| Accounting | Out of scope | Q01 |

Evidence entry points: [Contracts](../src/Niobium.Invoicing.Contracts), [Core flows](../src/Niobium.Invoicing.Core/Flows), [Server](../src/Niobium.Invoicing.Server). Tests and their limits are mapped in [testing](testing-and-conventions.md).

## Confirmed business rules and acceptance statements

These are **Owner-confirmed requirements**, not claims that every row is enforced. The evidence column distinguishes implemented behavior from remaining acceptance work.

| ID | Required outcome | Current evidence / gap |
| --- | --- | --- |
| R01 | Each biller belongs to exactly one group and issues for its own customers. | Q02/Q12; HTTP claim checks exist; upstream membership rules external. |
| R02 | Stage 1 supports New Zealand and Australia, their currencies and tax rules. | Q03; NZD/AUD formatters exist, but country/currency/tax compatibility is not comprehensively validated. No legal-compliance certification implied. |
| R03 | Final displayed grand total includes tax. Tax treatment is per biller; 0% represents exemption in the product. | Q09 clarified at approval; current subtotal + tax meets this arithmetic interpretation. |
| R04 | An invoice has a due date; use the seven-day default when no valid override is supplied. | Q03; shared validation and default preservation are implemented under B03. |
| R05 | Manual bank transfers may overpay. Future automated collection charges the exact remaining balance. | Q03. The payment API records overpayment and bounded reversals. The live amount due has a minimum of zero. Automated collection remains planned. |
| R06 | Content can change before sending and is frozen when notification is queued. | Q04/Q10/Q21; cooperative Core checkpoints and conservative uncertain-send freeze are implemented. Direct writers remain outside that guarantee. |
| R07 | Allow cancellation at any delivery stage before any payment has occurred. Preserve history and show Cancelled on existing links; a late delivery event cannot undo it. | Q28 #3/Q29. Conditional cancellation checks permanent payment history and requires reconciliation when historical eligibility is unknown. Email already in flight may still arrive. |
| R08 | Replay recognises the same invoice and preserves its state; the same outgoing message may be published again. | Q11; conditional preparation, stable identity and frozen replay content implemented. |
| R09 | Prevent replay from causing another email. Retry uncertain submissions multiple times with exponential backoff/jitter within 24 hours using the same key/payload; hold unknown outcomes afterward for operator resolution or explicit resend. | Q28 #1/Q29; Notification's durable inbox and bounded recovery are implemented and mandatory for all queued tenants. Live scheduled recovery is verified in Notification PR #9. Operator-controlled recovery and audited deliberate resends remain outstanding. Confirmed-send suppression outlives the provider window. |
| R10 | Delivered requires verified recipient mail-server acceptance; queue/provider acceptance remains Delivering. Track failures and delays separately from invoice state. | Q28 #2/#4. Authenticated Notification events project delivery status. The submission failure listener projects missing templates and definitive rejections after its queue and route are configured. [Lifecycle](invoice-lifecycle.md#provider-delivery-receipts) |
| R11 | Billees can view via a saved matching-token link without an account. | Q05/Q17; implemented. Q28 #11 schedules versioned new-link expiry/revocation and replacement links after MCP while preserving existing links. |
| R12 | Feature deployment and real test integration succeed before a reviewed PR merge triggers production and read-only verification. | Q22-Q25; implemented in Invoicing. Q28 #5 requires equivalent Notification safeguards before downstream changes. |
| R13 | Retain data for ten years with committed material-change snapshots, actor, reason and timestamps. Soft deletion retains history. | Q28 #6 sets ten years. A common invoice/history deadline and candidate financial-year clock need AU/NZ validation before purging. Targeted TEST restores cover invoice lines, committed history and manual payments. [Integration evidence](integration-tests.md) |
| R14 | Previously emailed links continue to work where the invoice has a saved token; resends preserve that token. | Q17; saved-token validation/reuse is implemented. No new expiry or legacy recovery for tokenless records is introduced. |

No advertised SLA is committed. Q28 #7 sets engineering targets to cost and test: one hour maximum data loss and four hours restoration time. Q28 #13 starts measurement with queue age, uncertain sends, delivery failures and processing latency; capacity and support thresholds follow actual usage.

The current template stays the default. Future approved versioned templates must handle legacy selectors and pin the version at freeze (Q28 #9). The payment sequence moves from durable manual records to an agreed processor and merchant arrangement (Q28 #12). After MCP, the plan revisits biller-aware item keys, calculation and credit rules, and versioned expiry and revocation for new invoice links (Q28 #8/#10/#11). [Decision register](decisions-and-risks.md#q28-business-decision-follow-up)
