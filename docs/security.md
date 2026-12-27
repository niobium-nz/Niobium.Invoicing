# Security and privacy boundaries

<a id="rule-rendering"></a>

<!-- rule:rendering -->
Q18. Encode invoice and line text once at HTML rendering, including stored values. Validate logo URLs separately and URI-escape contact values before HTML attribute encoding. Leave notification parameters unencoded for the downstream renderer. Never log credentials or invoice contents. Keep process-wide IdentityModel PII settings untouched during module registration.
<!-- /rule -->

Current cancellation/payment-history behavior and the versioned checkpoint fence are documented in [invoice lifecycle](invoice-lifecycle.md). Historical evidence below retains its original scope.

This page records controls and assumptions, not a security certification. Detailed suspected weaknesses remain in private discovery findings pending disclosure/remediation decisions; they are not reproduced as exploit instructions. Do not infer production readiness from passing unit tests.

## Identity and trust boundaries

Evidence: [Program](../src/Niobium.Invoicing.Server/Program.cs), [NewInvoice.Run](../src/Niobium.Invoicing.Server/NewInvoice.cs), [DependencyModule](../src/Niobium.Invoicing.Server/DependencyModule.cs), and [matched Niobium middleware](niobium-integration.md).

- [Registration and exchange](identity-business-binding.md#implementation-boundary) verify the Identity assertion against the selected app, exact audience and matching application claim, signature, issuer, lifetime and user ID. The [Identity assertion contract](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/authentication-contract.md#assertion-contract) describes strict validation. Keep assertion keys separate from service access-token, MCP and invoice-link signing keys.
- `NewInvoice` requires GUID Sid and GroupSid claims matching the requested biller and management group. An Anonymous trigger does not bypass these handler checks. It returns explicit 403 status results for mismatches. Local integration tests execute ASP.NET results with principals parsed by the installed framework; deployed test cases verify missing/invalid authentication and mismatched biller/group claims through the real Functions middleware. This does not audit direct-resource grants or all external identities.
- `POST /token` checks the registered biller before assigning application roles. `POST /oauth/token` redeems MCP codes and [rotates confidential-client refresh tokens](authentication-and-mcp-oauth.md#refresh-and-revocation). `POST /oauth/revoke` ends renewal for that session. `/rsas` obtains a scoped resource grant. Keep MCP and application grants separate.
- [Owned queries](interfaces/owned-application-queries.md) and [billee commands](interfaces/owned-billee-commands.md) require a verified application bearer. [Incident diagnosis](operations/invoice-incident-page.md) additionally requires the operator role and the exact group entitlement. Keep diagnostic requests read-only.
- Incoming Service Bus commands trust authorized infrastructure producers, intentionally without HTTP user-principal checks (Q05). Queue access control is therefore essential; no public producer access is intended. Deployed RBAC and all producer identities were not audited.
- Q26 supersedes Q05's debug-route removal: `EmailInvoice` is restored with host-enforced `AuthorizationLevel.Function`. A function key is privileged manual notification access, without a biller JWT check. Use the `x-functions-key` header and protect the key; bearer credentials alone do not satisfy this boundary. Local tests inspect the binding and flow behavior; deployed test cases require missing/invalid keys and bearer-only calls to return 401, and a valid test key to reach the real notification path. These cases never run against production. The side-effecting email GET remains excluded from the read-only production allowlist.
- Q27 adds `DebugInvoice`, a separate Function-key-protected, read-only HTML route at `/debug/{issuer}/invoices/{invoice}`. It intentionally permits operational viewing without a saved link token, including unsent invoices. It reuses encoded rendering, returns `Cache-Control: no-store`, never returns the saved token, and performs no save, freeze or notification. Host keys/function keys are privileged across billers; bearer credentials alone do not authorize this route. Public token checks remain mandatory and unchanged.
- Public HTML viewing requires a token matching the current saved invoice. It works without a recipient account. The read checks the current persisted row and sends `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. See [legacy and managed link validation](invoice-recipient-links.md).
- [MCP visual links](mcp-invoice-issuance.md#visual-links) are private 30-minute capabilities. Anyone holding one can open it while valid. Protect it like a credential. It cannot substitute for an invoice recipient link.
- [MCP access](invoice-mcp.md#access) requires an authorized principal. Invoicing OAuth tokens are scoped to the MCP resource. The application exchange token cannot authorize MCP. The biller sign-in flow does not replace the managed identity used for Profile access.

## Direct resource access

The matched framework's resource-signature default is one day. Invoice and Billee personalized grants use the biller or user identity. The application has no general entitlement for either item table. The item control checks the owning invoice and stored layout before granting Query access to one partition. Scoped grants also verify the management group and use a server-derived biller and invoice key. The control rejects invalid scoped requests before other controls can grant access. A generated invoice ID may collide, but under the 28 December decision the restored writer must reject a conflicting creation before invoice/history/item writes. The restored runtime must explicitly deny direct resource-token access to the existing private operation table; the proposed atomic admission metadata must remain service-only. Historical ambiguous original partitions still require independent attribution, and existing external grants/unguarded writers require a verified fence. See [original-layout restoration](invoice-item-isolation.md).
[Key mappings](domain-and-data.md) · [Permission table](api-and-messaging.md#resource-token-and-direct-table-contract)

Changing registration does not revoke existing access tokens or already-issued SAS credentials. Before an authorized rollout, review outstanding credential lifetimes and external entitlements. No revocation, credential rotation or deployed permission audit was performed here.

Server table access uses `DefaultAzureCredential` when an endpoint is configured. Table SAS signing separately needs `StorageTableOptions.Key`. Read/write cloud permissions, direct SAS access and service-principal profile retrieval are distinct trust paths. Infrastructure declarations alone do not prove deployed isolation.

B07 adds local ownership-control cases and deployed resource-token/SAS cases using synthetic invoices and principals. They check missing/invalid bearer credentials, unowned or unbounded requests, an owned partition's query-only grant, and rejection of cross-partition reads and writes by actual test storage. See [integration verification](integration-tests.md#invoice-item-resource-token-verification-b07) for the exact boundary and live-run evidence requirement. Those historical tests do not inventory external grants or prove the restored same-ID admission invariant; new exact local/deployed collision tests and the writer fence are separate evidence.

## Inputs and rendered output

`required` members, type conversion and the framework DataAnnotations helper do not provide comprehensive business validation. Core enforces the decided currency, ownership, item, date and overflow invariants described in [billing validation](billing-validation.md). Preserve current calculations until the [proposed calculation changes](invoice-calculation-policy.md) receive a decision. Stored profile/biller and billee data is still external input, even when submitted through a trusted path.

HTML uses an embedded template with single-pass, HTML-encoded substitution through `HtmlTemplate.Render`. Names, addresses, terms, payment instructions and line text are treated as text, including previously stored markup. Inserted values are not processed as further placeholders. Logo URLs must be absolute HTTP/HTTPS URLs without control characters; unsupported URLs render empty. Contact destinations are URI-escaped beneath fixed mailto/tel schemes and HTML-encoded separately from their displayed text. The template sets a no-referrer policy for browser requests. External logo/CSS/font resources still create browser dependencies; no server-side fetching or general rich-HTML sanitizer is introduced.

Notification parameters remain unencoded display data; the downstream renderer owns encoding for its own output. Do not pre-encode shared parameter dictionaries or assume this HTML change modifies Notification.

## Invoice-link compatibility

Public viewing checks the current persisted invoice on every request.
Under Q17 a stored legacy `Token` retains its case-insensitive comparison
and has no new expiry. Resends reuse it. Legacy issuance derives a `v2.`
HMAC credential using the configured salt and full invoice identity.

A [managed link](invoice-recipient-links.md#managed-link-validation) has no
legacy `Token`. Its exact credential must match the current digest and active
generation within the 90-day window. Replacement and revocation invalidate
the previous URL. The public recipient route denies invoices with neither representation. Freeze saves the selected representation before enqueue. If an
original managed generation becomes unusable, [notification replay](invoice-recipient-links.md#replacement-revocation-and-notification-replay)
stops. Keep all link credentials out of logs.

## Sensitive data and logging

Invoices snapshot business/billee names, addresses, email, identifiers, contacts, payment instructions and settlement amounts. Notification messages contain recipient details, invoice facts and access links. Protect table data, queue bodies, telemetry and backups according to their data content. Q28 requires ten-year invoice/history retention with material-change snapshots, actor/reason/timestamps and soft deletion. Validate the proposed financial-year clock, legal holds, exceptions and privacy handling before automatic purging. Keep notification deduplication retention compatible so deleted history cannot permit old sends.

Use synthetic names/identifiers and `.invalid` URLs in examples. Do not copy real credentials, private keys, biller/billee records, complete JWT/SAS/link tokens or raw production messages into issues, public docs or logs. Configuration catalogs identify keys and secret classification only. The owner confirmed tracked development values as public/demo examples (Q07); that is not permission to reuse them as real credentials.

[Core registration](../src/Niobium.Invoicing.Core/DependencyModule.cs)
leaves the process-wide IdentityModel PII switch unchanged, including in
development. [Container composition tests](../src/Niobium.Invoicing.Integration.Tests/ContainerCompositionTests.cs)
verify that registering independent hosts preserves the initial setting.
Keep diagnostics under host control. Treat broker messages, exception details
and storage responses as sensitive even in TEST. Use synthetic data and check
the actual telemetry path before relying on redaction.

The [production verifier](environment-configuration.md#production-read-only-verification)
uses protected fixture coordinates and an existing saved credential.
Keep the optional `TEST_INVOICE_TOKEN` fallback in the environment secret.
Never log either credential or use fixture data to authorize a user.

## Retention, recovery and review

Committed history records material changes. Soft deletion checks the owning biller and management group before recording its audit entry. Recipient link validation, owner-only history access and biller-scoped Table reads continue to apply. The ten-year requirement still depends on the validated AU/NZ retention clock, legal holds and privacy policy. Targeted TEST recovery exercises cover owned rows. The [TEST rehearsals](implementation-progress.md#b08-retained-copy-recovery-drill)
measured recovery of a single invoice. Operational ownership, sustained
backup coverage and whole-account recovery against the one-hour RPO and
four-hour RTO targets remain open. [Invoice history](invoice-history.md) · [Remaining validation work](decisions-and-risks.md#accepted-unknowns)

Notification authenticates provider webhooks before persisting events and
publishing [internal delivery evidence](api-and-messaging.md#incoming-delivery-evidence).
Protect access to both Service Bus queues. A legacy enqueue timestamp alone
cannot establish delivery.

Cancellation preserves an otherwise valid recipient link and shows the
Cancelled view. An owning biller can revoke a managed link, including
after archival, or [replace it before archival](invoice-recipient-links.md#replacement-revocation-and-notification-replay).
The 90-day limit applies to each new managed generation. Legacy saved
tokens keep their original behavior.

For a security-related change, trace both HTTP and direct-resource paths, the matched framework version and private integration assumptions. Add meaningful isolated authorization/contract/failure tests when implementation work is authorized. Report suspected exposures privately with file/symbol locations and no copied values; agree disclosure/remediation before publishing sensitive details.
