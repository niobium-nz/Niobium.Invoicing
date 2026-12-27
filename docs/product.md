# Product and requirements

[Public biller registration](identity-business-binding.md) is the agreed product
rule in both environments. A valid Identity user can enroll for free after
sign-in. A private ChatGPT client registration controls client access. It
does not select billers. Registration works from a valid app-specific Identity assertion.

## Purpose, people and scope

[Q01/Q02](decisions-and-risks.md#owner-decisions) define a small-business invoicing
service that billers can use through AI agents. It calculates invoices and tax,
issues invoices, queues notifications and records manual settlement evidence.
Automated collection and direct debit remain deferred. Accounting is out of scope.

See [canonical terminology and the compatibility map](biller-billee-terminology.md).

Historical usage was one owner issuing invoices through a separate UI, plus private automatic issuance from Niobium.Store. The UI is planned for decommissioning. The [MCP tools](invoice-mcp.md) let a biller check status, preview totals, save/retrieve drafts, browse and maintain billees, issue invoices and browse committed invoices. The [trusted website](identity-business-binding.md#trusted-website-biller) uses the private queue.

| Actor or term | Meaning and responsibility |
| --- | --- |
| Management group / invoicing tenant | One logical Identity application per group, including on a shared host. A group can have several biller businesses. Intended shared defaults include tax, language, region and time zone. No management-policy engine is implemented here. |
| Biller | Business issuing invoices to its own billees, with its own access, contact and payment details. Exactly one management group per biller (Q12). |
| Billee | Invoice recipient billed by a biller. Need not register or possess a service user principal to follow an invoice link. |
| Agent / historical UI | Consumer acting for a biller. The [MCP workflow permissions](mcp-workflow-authorization.md) control draft, billee directory and reviewed issue operations for the signed-in biller and group. Issuing through MCP sends no notification. |
| Niobium.Store | Owner-confirmed private producer of `IssueInvoiceCommand` messages. Its implementation was outside discovery scope. |
| Notification sender tenant | The invoicing biller, with sender branding/address managed by the separate Notification service. |
| Service owner/operator | Product owner confirmed these requirements. Future support, release ownership and escalation commitments remain Unknown. |

For example, an invoicing management group can oversee a restaurant and a playground. Each business issues invoices independently. A restaurant invoice notification identifies the restaurant as sender, not the management group.

## Journeys and capability status

| Capability | Current status | Evidence / intended behavior |
| --- | --- | --- |
| Calculate and persist an invoice | Implemented for cooperative writers | [Validation](billing-validation.md) precedes [conditional preparation](invoice-recovery.md). Invoice, lines and queue writes are separate operations. |
| Issue from HTTP | Implemented | `NewInvoice.Run` checks biller/group claims, saves, and explicitly disables notification |
| Issue from private integration | Implemented | `IssueInvoiceCommandConsumer.Run` invokes issue flow, optionally notifying |
| Render HTML invoice | Implemented | `GetHTMLInvoice.Run` and `HTMLFlow.RunAsync` require a valid [recipient link](invoice-recipient-links.md) on the public route |
| Queue email notification | Implemented | `EmailFlow.RunAsync`; the enqueue timestamp alone cannot establish delivery |
| Biller direct table access | Implemented framework path | Q05. Preserve [ownership checks and existing grants](direct-storage-retirement.md) through a separately reviewed transition. |
| Tax-inclusive HTML grand total | Implemented | Subtotal plus tax produces final grand total; Q09 does not require tax-inclusive unit prices |
| Comprehensive billing validation | Partial | [Core validation](billing-validation.md) enforces identities, currency, dates and checked arithmetic. [New market-specific calculations](invoice-calculation-policy.md) remain proposed. |
| Replay-safe issuance and downstream email idempotency | Implemented safeguards; live B02 recovery verified | Conditional preparation, state-preserving replay and frozen content are implemented here. Notification requires durable submission for every queued tenant; its live scheduled recovery proof passed in [Notification PR #9](https://github.com/niobium-nz/Niobium.Notification/pull/9). |
| Edit before sending, freeze before enqueue | Implemented for cooperative Core flows | Q04/Q10/Q21. Upsert loads the existing aggregate and conditional preparation/freeze protects it. Uncoordinated direct storage writers remain outside that guarantee. |
| Cancel only before any payment | Implemented | Authenticated cancellation, preserved links and reconciliation for unknown history. [Lifecycle](invoice-lifecycle.md) |
| Delivery confirmation | Verified in Azure test and deployed | A verified recipient mail-server receipt updates invoice status. Legacy enqueue-only records retain unknown confirmation. [Release evidence](https://github.com/niobium-nz/Niobium.Invoicing/pull/36) |
| Manual bank-transfer settlement | Implemented | Authenticated immutable receipts, partial and full reversals, exact retries and committed balances record external payment evidence. [Payment contract](invoice-payments.md) |
| Processor collection/direct debit/reconciliation | Deferred by the owner | No processor or merchant arrangement selected. Manual records and payment-history reconciliation remain available. |
| Identity sign-up and biller registration | Implemented and verified in Azure TEST | [Two users in one group](implementation-progress.md#public-registration-verification). An additional group is optional. |
| MCP tools | Read/draft, billee directory, issuance and invoice browsing implemented | A private [ChatGPT client](authentication-rollout.md) can serve eligible users when enabled. See [verification evidence](implementation-progress.md#b10-invoicing-owned-mcp-oauth) for the difference between pilot and registration checks. |
| Ten-year retention and version audit | Committed history and authenticated browsing delivered. Audited soft deletion and a scoped TEST restore verified. | Ten-year retention clock, holds and operational recovery targets still need validation. [History](invoice-history.md) |
| Accounting | Out of scope | Q01 |

Evidence entry points: [Contracts](../src/Niobium.Invoicing.Contracts), [Core flows](../src/Niobium.Invoicing.Core/Flows), [Server](../src/Niobium.Invoicing.Server). Tests and their limits are mapped in [testing](testing-and-conventions.md).

## Confirmed business rules and acceptance statements

These are **Owner-confirmed requirements**, not claims that every row is enforced. The evidence column distinguishes implemented behavior from remaining acceptance work.

| ID | Required outcome | Current evidence / gap |
| --- | --- | --- |
| <a id="r01"></a>R01 | Each biller belongs to exactly one group and issues for its own billees. | Q02/Q12. [BillerHome and Profile checks](identity-business-binding.md#register-a-biller) enforce one group for an interactive biller. Queue senders have a separate trust boundary. |
| <a id="r02"></a>R02 | Stage 1 supports New Zealand and Australia, their currencies and tax rules. | Q03. Core checks NZD/AUD and supplied NZ/AU postal countries. It does not infer jurisdictional tax rules or establish legal compliance. |
| <a id="r03"></a>R03 | Final displayed grand total includes tax. Tax treatment is per biller; 0% represents exemption in the product. | Q09 clarified at approval; current subtotal + tax meets this arithmetic interpretation. |
| <a id="r04"></a>R04 | Default new invoices to seven days when the due date is omitted. Reject dates before issue. | Q03. [Billing validation](billing-validation.md) preserves existing dates and exact replay of historical invoices. |
| <a id="r05"></a>R05 | Manual bank transfers may overpay. Future automated collection charges the exact remaining balance. | Q03. The payment API records overpayment and bounded reversals. The live amount due has a minimum of zero. Automated collection remains planned. |
| <a id="r06"></a>R06 | Allow edits until the freeze commits before enqueue. | Q04/Q10/Q21. Core keeps content frozen on uncertain sends. Direct writers remain outside that guarantee. |
| <a id="r07"></a>R07 | Allow cancellation at any delivery stage before any payment has occurred. Preserve history and show Cancelled on existing links; a late delivery event cannot undo it. | Q28 #3/Q29. Conditional cancellation checks permanent payment history and requires reconciliation when historical eligibility is unknown. Email already in flight may still arrive. |
| <a id="r08"></a>R08 | Replay recognises the same invoice and preserves its state; the same outgoing message may be published again. | Q11; conditional preparation, stable identity and frozen replay content implemented. |
| <a id="r09"></a>R09 | Prevent replay from causing another email. Retry uncertain submissions multiple times with exponential backoff/jitter within 24 hours using the same key/payload; hold unknown outcomes afterward for operator resolution or explicit resend. | Q28 #1/Q29; Notification's durable inbox and bounded recovery are implemented and mandatory for all queued tenants. Live scheduled recovery is verified in Notification PR #9. Operator-controlled recovery and audited deliberate resends remain outstanding. Confirmed-send suppression outlives the provider window. |
| <a id="r10"></a>R10 | Delivered requires verified recipient mail-server acceptance; queue/provider acceptance remains Delivering. Track failures and delays separately from invoice state. | Q28 #2/#4. Authenticated Notification events project delivery status. The submission failure listener projects missing templates and definitive rejections after its queue and route are configured. [Lifecycle](invoice-lifecycle.md#provider-delivery-receipts) |
| <a id="r11"></a>R11 | Billees can view an invoice via a valid link without an account. | The owning biller can revoke or replace a [managed link](invoice-recipient-links.md#policy-for-new-links) and share the replacement through their usual communication channel with the billee. Each generation lasts 90 days. R14 covers legacy links. |
| <a id="r12"></a>R12 | Feature deployment and real test integration succeed before a reviewed PR merge triggers production and read-only verification. | See the [current delivery policy](pr-approval-handoff.md) for review and the [deployment guide](delivery-and-operations.md) for verification. Q28 #5 covers Notification safeguards. |
| <a id="r13"></a>R13 | Retain data for ten years with committed material-change snapshots, actor, reason and timestamps. Soft deletion retains history. | Q28 #6 sets ten years. A common invoice/history deadline and candidate financial-year clock need AU/NZ validation before purging. Targeted TEST restores cover invoice lines, committed history and manual payments. [Integration evidence](integration-tests.md) |
| <a id="r14"></a>R14 | Previously emailed links continue to work where the invoice has a saved token; resends preserve that token. | Q17; saved-token validation/reuse is implemented. No new expiry or legacy recovery for tokenless records is introduced. |

No advertised SLA is committed. Q28 #7 sets engineering targets to cost and test: one hour maximum data loss and four hours restoration time. Q28 #13 starts measurement with queue age, uncertain sends, delivery failures and processing latency; capacity and support thresholds follow actual usage.

The current template stays the default. Future approved versioned templates must handle legacy selectors and pin the version at freeze (Q28 #9). Keep historical totals and legacy links compatible. See [remaining work](implementation-progress.md#roadmap-status) for item isolation, calculation policy, production link signing and deferred payment integration.
