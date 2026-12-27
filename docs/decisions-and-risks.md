# Decisions, discrepancies and planned work

**Owner clarification, 16 December 2026 NZDT.** Each management group registers
its own Identity application with the same GUID. An interactive user registers
as exactly one biller with their User ID. The [two biller paths](identity-business-binding.md)
also cover trusted, manually provisioned website profiles. Apply the same rules
in TEST and PROD. Test accounts, invoice references and recipients are runner
inputs only. This supersedes earlier single-subject pilot assumptions.

## Registration and client decisions

| Decision | Practical consequence |
| --- | --- |
| ChatGPT is the first delegated client. The four-tool pilot has been extended. | Use the [current scope matrix](mcp-workflow-authorization.md). Opt-in directory, billee and reviewed issue permissions are independent. Issuance excludes sending, cancellation and payment. |
| One host can serve multiple groups. Each group's GUID is its Identity App ID. | Invoicing selects a supported group before sign-in. It checks that exact signed audience and application claim, then uses the group as the Profile partition. No separate reference-group setting is needed. |
| Identity handles the account. Invoicing handles free biller registration. | A verified account can exist without a billing Profile. The [registration form and API](identity-business-binding.md#register-a-biller) create one using the user's GUID. An existing biller continues directly. No operator assigns a user to the reference biller. |
| The same backend represents every group in a deployment. | Trust the runtime managed identity in the [Identity client list](identity-profile-environments.md). That grant spans every Profile partition in the environment. Invoicing enforces group and row ownership. A trusted website can use its preloaded Profile through the private queue without a login. |
| Both tiers admit users on the same terms. TEST obtains sign-up codes privately from Login. | Keep the [test inputs](environment-configuration.md#required-environment-settings) out of authorization. Production uses Notification for verification email. The invoice-test mailbox is unrelated to account creation. |
| Keep the plugin configured across eligible pushes. | The [access mode](environment-configuration.md#invoicing-owned-mcp-oauth-in-test) persists. Source and build checks still pin each deployment to its reviewed pipeline and expected SHA. No operator maintains a commit variable. |

See [public onboarding](https://github.com/niobium-nz/Niobium.Invoicing/issues/94),
[application isolation](https://github.com/niobium-nz/Niobium.Invoicing/issues/95),
[repeatable TEST login](https://github.com/niobium-nz/Niobium.Invoicing/issues/96)
and [biller registration](https://github.com/niobium-nz/Niobium.Invoicing/issues/98).
The dated discovery answers below explain the original sequencing.
The [status index](implementation-progress.md) links those decisions to source and dated evidence.

## Owner decisions

**Owner clarification, 28 December 2026 NZDT (#164, Q02/Q16/Q28 #8).** Accept the possibility of a reverse-millisecond invoice ID collision, not a conflicting invoice. Reject any conflicting fresh invoice ID before creating its header, history or items. Keep the original `Invoice` biller partition and `InvoiceItem` invoice-ID partition/line-row key; no separate business item table or new business partition scheme is wanted. The earlier scoped-layout rollout and migration direction is withdrawn. Preserve already committed scoped records, receipts and links. Disposition and direct storage permissions remain separately reviewed, not silent fallback, migration or deletion. [Current restoration contract](invoice-item-isolation.md#rule-placement) · [Issue #164](https://github.com/niobium-nz/Niobium.Invoicing/issues/164).

These answers preserve owner intent. A later decision supersedes only the affected clause. Use the [current review handoff](pr-approval-handoff.md) for delivery and the [implementation index](implementation-progress.md) for status. Q28 item numbers are independent of Q, R, B and U identifiers.

| ID | Owner-confirmed decision | Implication |
| --- | --- | --- |
| <a id="q01"></a>Q01 | Small-business invoicing with AI agents as first-class consumers. Calculation, issuance, simple tax and reconciliation are in scope. Accounting is outside this service. | MCP and manual payments are implemented. Payment processor integration is deferred under Q29. |
| <a id="q02"></a>Q02 | Tenant is a management group; billers are businesses with their own access/details/customers. Notification tenant is the individual sender/biller. Millisecond generation is not guaranteed globally unique. | Preserve the two meanings of tenant and exact reverse-timestamp wire encoding; the 28 December clarification prohibits committing a conflicting fresh ID even across billers. |
| <a id="q03"></a>Q03 | NZ/AU and NZD/AUD first. Manual overpayment is allowed. Any future automated collection must charge the exact remaining balance. | Apply [billing validation](billing-validation.md). A missing new due date keeps the seven-day default. |
| <a id="q04"></a>Q04 | Delivered requires verified recipient mail-server acceptance under Q28. Allow edits before sending and cancellation at any delivery stage before any payment has occurred. | Current enqueue timestamp is not delivery confirmation. Payment history, not just a zero balance, must govern cancellation. |
| <a id="q05"></a>Q05 | HTTP biller checks and the trusted Store queue differ. Recipients need public credentialed links without accounts. Direct Table SAS supported the historical UI. | Q26 supersedes the original debug email removal. Q27 adds a separate read-only debug route. Neither belongs in production verification. |
| <a id="q06"></a>Q06 | TEST and PROD use separate groups and prefixes. Production depends on successful TEST checks. | Current delivery runs TEST on eligible feature pushes and production on protected merge. See [promotion](reviewed-test-promotion.md). |
| <a id="q07"></a>Q07 | Tracked development examples contain public/demo values. Sensitive information still requires careful handling. | Do not copy values into documentation; use placeholders. |
| <a id="q08"></a>Q08 | Keep material audit versions and support recovery. Q28 item 6 supersedes five years with ten years. | Committed history and audited soft deletion exist. [Retention clock](#proposed-retention-review), backup coverage and recovery guarantees remain separate questions. |
| <a id="q09"></a>Q09 | **Final HTML grand total includes tax.** Separate subtotal/tax calculation is valid. Biller-specific tax treatment uses 0% for exemption. | Earlier inference that arithmetic conflicted with inclusive pricing was withdrawn. No requirement to treat unit prices as tax-inclusive was established. |
| <a id="q10"></a>Q10 | Freeze the content before enqueue. Delivering covers queued or submitted notifications. Delivered requires verified recipient mail-server acceptance (Q28). | Q21 covers the freeze. [Verified delivery receipts](invoice-lifecycle.md#provider-delivery-receipts) establish mail-server acceptance separately from enqueue. |
| <a id="q11"></a>Q11 | Exact invoice replay preserves the original identity and frozen payload. Eligible retries may republish the same message. | [Preparation and replay](invoice-recovery.md) govern Invoicing. Notification owns durable suppression and the Q28 item 1 retry window. |
| <a id="q12"></a>Q12 | Each biller belongs to exactly one management group. | Required ownership invariant; not proof of enforcement in upstream profile storage. |
| <a id="q13"></a>Q13 | Preserve saved matching-token links; implement versioned expiry/revocation for new links and a controlled replacement process after MCP (Q28). | Q17 preserves saved tokens. The later [90-day policy](invoice-recipient-links.md#policy-for-new-links) covers new managed links and replacements. |
| <a id="q14"></a>Q14 | Require real TEST integration before promotion. | [Current delivery](delivery-and-operations.md) requires both the candidate and independent pinned-main suites. |
| <a id="q15"></a>Q15 | Security follow-up: remove the InvoiceItem general entitlement and retain OwnershipControl; no personalized replacement. | Application registration uses the invoice ownership grant for item access. Existing credentials and externally managed grants require separate operational review. |
| <a id="q16"></a>Q16 | The original collision risk acceptance and later composite-key exploration are superseded by the 28 December clarification: retain original keys and reject conflicting fresh creation, not introduce another item layout. | [Restore original layout](invoice-item-isolation.md#rule-placement); admit new IDs before header/history/item writes and preserve committed historical scoped rows. No production migration/deletion authorized. |
| <a id="q17"></a>Q17 | Existing emailed links must remain usable where the invoice has a token saved in Table Storage. Assume no legacy emailed-link recovery is needed for tokenless records. | Preserve the case-insensitive legacy matcher without adding expiry. For new managed links, freeze the generation and digest before enqueue. Require a valid credential on every public view. |
| <a id="q18"></a>Q18 | Enhance HTML rendering to handle untrusted invoice and line values safely. | Encode text, restrict logo URL schemes, encode contact destinations separately, and leave downstream notification data unencoded. |

<a id="q19"></a><a id="q20"></a>

Q19/Q20 were confirmed during implementation on 2026-10-30 (Pacific/Auckland): zero settlement is currency-neutral; nonzero settlement must match invoice currency. Supplied Particulars/Reference/PaymentInstructions override defaults after trimming, null inherits defaults, and an empty string clears the value. Template selection remains deferred. See [billing validation](billing-validation.md).

Q15 through Q18 were confirmed on 30 October 2026. [Direct storage retirement](direct-storage-retirement.md) remains staged.

<a id="q21"></a>

Q21 was confirmed during implementation: persist preparation/freeze checkpoints, keep content frozen after uncertain enqueue outcomes, allow exact retries only, and treat legacy saved-token invoices as frozen even after failed sends. See [recovery](invoice-recovery.md) for the conservative abandoned-writer policy and compatibility limits.

<a id="q22"></a><a id="q23"></a><a id="q24"></a>

Q22 and Q23 supersede the original delivery restriction. Authorize feature verification, protected review, expected-head merge and production monitoring with read-only checks. The 26 December 2026 [independent review procedure](pr-approval-handoff.md) supersedes Q24’s previous any-approver wording. Retain one genuine independent current-head approval through the designated reviewer.

<a id="q25"></a>

Q25 assigns PR creation to the verified branch author after successful TEST verification. The previous native-first and reviewer-selection wording is superseded by the current [review handoff](pr-approval-handoff.md). Begin independent review on every push. Assignment and native findings alone do not authorize merge.

Under Q11, broker duplicate detection is disabled for cost reasons. Enabling it as usage grows is an option. The short-term downstream solution records message IDs in a table and uses partition/row-key uniqueness and concurrency checks. Q28 resolves the business outcome for uncertain submissions and the retry window. The [implementation ledger](implementation-progress.md#roadmap-status) records the later recovery release. No exactly-once guarantee is claimed.

<a id="q26"></a>

Q26 was confirmed after PR #7 merged on 2026-10-31: restore the historical function-key-guarded manual email endpoint for the owner's debug activity. The historical function is `EmailInvoice`, using `GET /email/{issuer}/invoices/{invoice}` and `AuthorizationLevel.Function`; no `SendEmail` function was found in history. This supersedes Q05's removal decision for that endpoint. Preserve the route and use the current `EmailFlow`, including persisted-token reuse and freeze/retry behavior. A successful enqueue is not confirmed email delivery. Function keys grant privileged notification access; this is not biller JWT authorization. Production verification must still never call this side-effecting GET route.

Restoration uses two reviewed steps because the original immutable-main suite required that route to return 404. PR #8 installed a test contract accepting route absence (404) or Functions key denial (401), using missing/invalid keys against an existing invoice and verifying no invoice change. The route remained absent in that preparatory change. The restoration then adds the function and strict candidate tests for its binding, key enforcement and authorized sending through the real test services. Both steps use ordinary feature CI, review and approval, with no protection exception or fabricated status.

<a id="q27"></a>

On 2026-10-31 (Pacific/Auckland), Q27 preserved legacy token matching and freeze semantics. The owner requested a separate Function-key-guarded route to debug invoice viewing without generating tokens on create or update. The implementation is `DebugInvoice`, `GET /debug/{issuer}/invoices/{invoice}`, rendering saved invoice/items without writes, token generation, freeze or notification. Its key grants operational access across billers, like the manual email function. Public requests still require a credential, including on managed rows without a legacy `Token` column. No package/schema changes or production test allowlist expansion are required.

<a id="q28"></a>

### Q28: business-decision follow-up

Recorded on **2026-11-06 (Pacific/Auckland)**. The owner accepted all recommendations in the preceding business-decision discussion and supplied the complete thirteen-item source in this conversation. The following register preserves its numbering, accepted recommendations and the owner's additions. These discussion numbers are not backlog B IDs or existing Q IDs. The earlier source-reconciliation blocker is closed; do not ask for these business approvals again.

| Discussion item / plan mapping | Accepted decision, including owner additions | Implementation and verification |
| --- | --- | --- |
| <a id="q28-1"></a>#1 / B02 / Q11 | Automatically retry an uncertain provider submission multiple times with exponential backoff and jitter within Resend's 24-hour idempotency window, using the same key and frozen payload. After that window, hold an unknown outcome for operator investigation; require an explicit resend decision if provider evidence cannot resolve it. | Persist a concurrency-safe inbox and attempt state in Notification. Durable suppression of confirmed submissions must outlive the provider window. Invoice replay remains a retry; deliberate sending of another copy needs a separate notification-operation identity. Test concurrency, restart, lost responses, time boundaries and exhaustion without duplicate sends. |
| <a id="q28-2"></a>#2 / B06 / Q04/Q10 | Delivered means a verified event confirming recipient mail-server acceptance. Queued/provider-submitted notifications remain Delivering; track failures and delays separately. | Provider acceptance alone is insufficient. Delivery does not prove inbox placement, reading or agreement; future customer acknowledgement needs a separate status. |
| <a id="q28-3"></a>#3 / B06 / Q04 | Permit cancellation at any delivery stage before any partial/full payment has occurred. Preserve history and show Cancelled through existing links. Attempt to suppress an in-flight send where possible, without promising recall. | Refunds/reversals do not erase payment history or restore cancellation eligibility. A late delivery event stays in notification history and cannot undo cancellation. Current Settled alone cannot establish eligibility. |
| <a id="q28-4"></a>#4 / B06 / U05 | Notification verifies provider webhook signatures, persists events and publishes authenticated internal confirmations through existing messaging. Correlate biller, invoice, notification attempt and provider event. Keep invoice state separate from notification progress; missing templates/definitive provider failures have explicit outcomes. | Handle duplicate/out-of-order events. Preserve old Delivered timestamps as enqueue evidence and report legacy confirmation as unknown; do not infer delivery or resend old invoices. Use additive fields and a compatibility period; concrete schemas belong in implementation review. |
| <a id="q28-5"></a>#5 / B02/B06/B07 | Bring Niobium.Notification delivery into line with Invoicing before sending changes there: verified feature/test deployment, real integration, author-created PR, current-head approval, protected merge, then production deployment and read-only verification. | Prepare concrete safeguards before administrative handoff. Recheck live rules, triggers, package publication and reviewer permissions; do not assume this approval installs controls or authorizes an unsafe PR-triggered production deployment. Scope test sends to the approved invoice recipient, not existing contact-form recipients. |
| <a id="q28-6"></a>#6 / B08 / Q08/R13/U04 | Retain invoice/history for **ten years**, superseding five years. Preserve committed material changes with invoice/line snapshots, actor, reason and timestamps, including edits, freeze, cancellation and settlement changes. Soft deletion hides ordinary use while retaining history. | Use a common invoice/history deadline. Validate the candidate clock (end of the relevant financial year associated with final settlement/cancellation), exceptions, legal holds and privacy handling for AU/NZ before automatic purging. Keep notification deduplication retention compatible so old messages cannot send again. |
| <a id="q28-7"></a>#7 / B08 / U04/U06 | Inventory actual backup protection and test restores using the existing test environment. Cost and test engineering targets of **one hour maximum data loss (RPO)** and **four hours restoration time (RTO)**; these are not an advertised SLA. | Establish operational ownership for uncertain sends, backup and recovery. Preserve the conservative abandoned-writer rule: prove the old writer cannot continue before repair. Hosting/replication alone is not evidence of recoverability. |
| <a id="q28-8"></a>#8 / B05 / Q16 | The post-MCP scoped-key direction is superseded by the 28 December clarification. Keep original invoice/item keys; generation may collide, but conflicting fresh creation must fail without business writes. | Atomically admit new IDs before writes, preserve historical scoped data and direct access compatibility, inventory ambiguous legacy records, verify restored writer and rollback boundaries. No production migration/deletion authorized. [Current placement](invoice-item-isolation.md#rule-placement). |
| <a id="q28-9"></a>#9 / B09 | Keep the current template as default. If customization is introduced, use approved versioned templates, default an omitted selector, reject an invalid explicit selector and pin the selected version at freeze. | Resolve compatibility for previously ignored selectors before enforcement. This remains deferrable and does not block notification reliability. |
| <a id="q28-10"></a>#10 / U01 | Preserve existing calculations and historical totals during reliability work. Plan further investigation **after MCP is released**, covering rounding, fractional quantities with explicit precision, and identifiable adjustments/credit notes instead of arbitrary negative invoices. | Version any new calculation policy and test agreed AU/NZ examples. Investigate applicable market and tax-authority requirements (the owner referred to IRS/IRD); this does not add US product scope or silently choose a new rounding rule. |
| <a id="q28-11"></a>#11 / U02 / Q13/Q17 | Preserve saved legacy tokens. The subsequent [managed link policy](invoice-recipient-links.md) sets 90-day expiry with revocation and replacement for managed links. | A usable link to a cancelled invoice shows cancellation. Existing legacy credentials retain their matching rules. |
| <a id="q28-12"></a>#12 / B10 / U05 | Start MCP with read/draft capabilities, reusing Core flows and identity conventions; explicitly scope sending, cancellation and payment authority. Start payments with durable records and manual reconciliation before one provider. | Preserve manual overpayment and exact remaining-balance automated charges. Provider/merchant ownership, methods, mandates, fees, refunds, webhooks and scheduling need concrete contracts. Recurrence needs timezone/missed-run/retry/cancellation rules; InvoiceCycle currently only controls presentation. |
| <a id="q28-13"></a>#13 / B07 / U06-U08 | Use designated test billers/principals in existing real services with fixture ownership/cleanup. Add Identity grants/token exchange, external profile, provider-receipt, recovery and lifecycle coverage as their contracts become available. | Configure fixture access without another Azure stack. Initially measure queue age, uncertain sends, delivery failures and processing latency; choose capacity/support targets from usage. Existing verified Invoicing protections do not require renewed approval. |

Q28 originally sequenced **Notification delivery protection and B02** before **B06**. The [release ledger](implementation-progress.md#roadmap-status) records the outcomes. The owner agreed to hold uncertain sends after the provider window, define delivery as recipient mail-server acceptance, and allow cancellation at any delivery stage before any payment. Administrative prerequisites and concrete wire/storage designs are implementation dependencies, not reasons to reopen those decisions.

For B02, a queue SDK retry is not the required durable provider schedule. Persist the first-submission/window boundary and next attempt so restarts cannot reset the window. Review concrete delay/cap/jitter configuration and terminal outcomes with the implementation; never resubmit an uncertain outcome automatically after the allowed window. Known accepted submissions remain suppressed independently of that window. No Notification runtime changes are made by this decision record.

For B08, ten years is the product retention requirement. The proposed financial-year clock still requires the accepted AU/NZ validation before purging; the duration alone is not evidence of statutory compliance. Record legacy/version compatibility, legal holds, privacy handling and tested recovery as part of implementation. No production migration or deletion is authorized by this record.

<a id="q29"></a>

### Q29: delivery follow-through and accepted business recommendations

The owner accepted the following recommendations on **2026-11-14
(Pacific/Auckland)** after distinguishing completed Notification work from the
unfinished overall Invoicing roadmap. They extend Q28 without reopening its
accepted requirements.

| Area | Accepted decision | Implementation boundary |
| --- | --- | --- |
| Uncertain notification recovery and deliberate resends | The service operator initially investigates and resolves held/uncertain submissions. Record the actor, reason, evidence and outcome; a deliberate extra copy is an audited action with a distinct operation identity. | Preserve prior submission history and suppression. Automatic retries retain their existing key, frozen payload and bounded provider window. Operator controls and resend auditing still need implementation. |
| Legacy cancellation eligibility | Where historical payments cannot be verified, show that uncertainty and require reconciliation before allowing cancellation. | A zero balance is not proof that no payment ever occurred. Refunds/reversals cannot restore eligibility. Reconciliation must preserve its evidence and must not erase a known payment. |
| MCP authority and sequence | Read and draft came first. Subsequent privileged operations require explicit scopes. | [Current grants](mcp-workflow-authorization.md) include reviewed issue without sending. No tool grants sending, cancellation or payment. |
| Payment implementation sequence | Establish durable payment records and manual reconciliation before integrating a processor. | Retain manual overpayment and exact outstanding-balance automated collection. The first provider and merchant-account ownership still need a concrete owner decision. |

On 4 December 2026 (Pacific/Auckland), the owner deferred payment processor
integration for this delivery stage. The delivered payment scope covers manual
records, reversals and reconciliation. Provider, merchant-account and automated
collection decisions apply when integration resumes.

The [status index](implementation-progress.md) links verification and remaining work. Continue under the [delivery and approval process](pr-approval-handoff.md).

Do not ask again about these four recommendations, mandatory durable submission
for every Notification tenant, the delivery definition, or the approved review/
merge/deployment process. Bring the validated retention clock, holds and privacy
policy before destructive retention work. Revisit provider, merchant-account and
recurrence decisions when their deferred work resumes. Production
migrations, data writes/deletes and notification sends remain outside read-only
production verification.

### Proposed retention review

The ten-year product requirement in Q28 applies to each invoice and its
committed history. The following review procedure remains a proposal.
A recipient URL can expire while the obligation and its history remain.

1. Use the biller's verified accounting calendar and jurisdiction in effect
   for the relevant year. A display time zone, currency or address alone
   cannot establish the accounting period.
2. Propose a common review date ten years after the financial year closes
   for final settlement or cancellation. Reassess a reopened balance. Check
   later reversals, adjustments and qualifying records for a later start.
   Compare [committed history](invoice-history.md) with the payment
   [event and recording dates](../src/Niobium.Invoicing.Contracts/InvoicePayments.cs).
   An opening balance or incomplete legacy history may leave the date unknown.
3. Recheck the committed revision if it changes during review. Refer missing
   evidence, disputes and audit notices to a records owner. Track the scope, authority, reason and release evidence
   for each hold. A proposed date cannot override an active hold.
4. Review lawful purposes for personal fields across invoices, history and
   backup copies. Account for Notification replay suppression before disposing
   of any evidence. Start with a read-only report of dates, supporting events
   and unresolved cases. No purge or production migration is authorized.

Before implementing the clock, confirm who can impose and release holds and
validate the rules applicable to each record class. Review [New Zealand tax
records](https://www.legislation.govt.nz/act/public/1994/166/en/latest/sections/DLM348343/DLM350462/)
and [privacy principle 9](https://www.privacy.org.nz/privacy-principles/9/),
[Australian business records](https://www.ato.gov.au/businesses-and-organisations/preparing-lodging-and-paying/record-keeping-for-business/overview-of-record-keeping-rules-for-business),
[company records](https://www.asic.gov.au/for-business-and-companies/companies/company-building-blocks/company-record-keeping)
and [Australian privacy principle 11](https://www.oaic.gov.au/privacy/australian-privacy-principles/australian-privacy-principles-guidelines/chapter-11-app-11-security-of-personal-information).
The product duration alone establishes no compliance finding.

## Current discrepancies and proposed backlog

The original B01 to B10 priorities are preserved in the [historical acceptance ledger](evidence/implementation-progress.md#plan-reconciliation-and-acceptance-ledger). Use the [current roadmap](implementation-progress.md#roadmap-status) for delivered behavior and remaining scope. B05 now follows the dated #164 original-key collision-admission decision rather than the archived composite-key proposal.

There is **no tax-pricing defect recorded solely because current helpers add tax to subtotal**. Current arithmetic and the clarified HTML-grand-total requirement agree. Detailed policy questions below remain open.

## Accepted unknowns

| ID | Deferred knowledge / decision | Documentation consequence |
| --- | --- | --- |
| <a id="u01"></a>U01 | Future rounding boundaries, fractional quantities and credit policy | The [calculation review](invoice-calculation-policy.md) records the AU and NZ rules, proposed quantity precision and adjustment examples. The new policy still needs a product decision before implementation. |
| <a id="u02"></a>U02 | New-link expiry and revocation | The owner approved 90-day links and owning-biller revocation, replacement and sharing on 4 December 2026 (Pacific/Auckland). The [hosted TEST checks](implementation-progress.md#u02-owning-biller-link-operations) used the dedicated signing key. Production activation is separate. [Recipient links](invoice-recipient-links.md) |
| <a id="u03"></a>U03 | Actual deployed revisions, GitHub/Azure approvals and branch restrictions | Source declares eligibility; no claim about external protections or production state. |
| <a id="u04"></a>U04 | Verified backup inventory/restores, retention-clock validation, purge/privacy/holds and operational ownership | Q28 #6/#7 establishes ten years and one-hour RPO/four-hour RTO engineering targets, not proven recovery or statutory compliance. |
| <a id="u05"></a>U05 | Further MCP authority, payment processing and recurrence | Manual payments, authenticated receipts and scoped MCP workflows exist. Sending, cancelling and paying through MCP remain outside current grants. Provider and recurrence policy are deferred. |
| <a id="u06"></a>U06 | Operational ownership, capacity/support targets and thresholds | Q28 #7/#13 sets recovery targets and initial measurements; assign ownership and derive remaining thresholds from usage. No advertised SLA. |
| <a id="u07"></a>U07 | Complete isolated application setup and clean-cache restore | Linux clean-cache restore and local Functions HTTP startup are verified. Full local issuance and delivery still need isolated Identity, Profile, application Table and Service Bus configuration. [Local smoke test](integration-tests.md#local-functions-http-smoke-test) |
| <a id="u08"></a>U08 | Exact runtime behavior of untested framework/host edges | Local tests cover adapter ETags, HTTP bindings and authorization. The deployed suites cover the configured Azure TEST host and services. [Integration tests](integration-tests.md) |

These entries distinguish remaining implementation or validation work from the business decisions settled by Q28. Do not request those approvals again. Record concrete contracts, operational evidence and any genuinely new material decision with its affected requirement and tests; never replace an unknown with an assumption.
