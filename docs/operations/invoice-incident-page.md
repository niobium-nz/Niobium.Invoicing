# Incident diagnosis in the existing WebAPI (#140)

The operator-facing surface is part of the existing Invoicing Functions artifact. It is not the separate development-only Portal, a public workflow dispatch accepting business identifiers, or a new private repository. After deployment and verification, use the same tier's `/operations` page:

- TEST: `https://test.api.invoicing.niobium.co.nz/operations`
- PROD: `https://api.invoicing.niobium.co.nz/operations`

The aggregate alert/diagnostic path has a separate purpose: signal sustained queue health without exact invoice, biller, or message identifiers. It cannot select a particular invoice or grant recovery authority.

## Existing identity and entitlement

Sign in with an existing registered operator account in the relevant Invoicing application/management group. The same-host sign-in invokes the published `Niobium.Channel.Identity` native verified-email and RFC 8693 client, and exchanges the signed Identity assertion at the existing shared `POST /token` endpoint. No private token issuer, OAuth schema rewrite, additional application secret, function key, automatic Biller enrollment or separate Portal deployment. The signed application-access token is verified by the existing shared parser/middleware. The raw Identity assertion remains on the server and is discarded after exchange, and the browser keeps the returned access bearer only in memory; closing/reloading/signing out clears it, with fresh login required on expiry.

The application must already be in the existing `InvoiceIdentityOptions:Applications` registry with the exact same-tier `ExchangeResource`, Identity origin and registered public exchange client. A single configured `IdentityServiceOptions:TokenExchangeClientIds` entry is reused automatically. When more than one public client is configured, `InvoiceOperations:PublicClientId` must select an exact already-registered entry. The feature stays unavailable when these prerequisites are absent or mismatched; do not silently copy TEST settings into PROD or use the unrelated MCP confidential client.

The authorized application administrator must provision `INVOICING.OPERATIONS.READ` through the existing Role repository for the exact registered application/subject. The new `IEntitlementDescriptor` describes the exact management-group custom resource `invoicing-operations/{group:D}` with READ permission. There is no default role, implicit admin grant, browser SAS/table key or privilege inferred from the identity's email. Ordinary biller tokens and unsigned or wrong-resource/wrong-group credentials do not qualify. A normal already-issued application token follows the shared token lifetime and revocation policy; this surface does not invent a new instantaneous revocation mechanism.

## Single operation

1. Select the management group, sign in using the existing verified-email code. In TEST, Identity uses its established TEST verification mechanism rather than sending real email.
2. Enter one exact reference: `<numeric invoice ID>@<biller GUID>` or `<issue operation GUID>@<biller GUID>`. The group comes only from the signed access token, never from incident input.
3. Inspect. The actual selected-tier server returns six fixed enum classifications, not business data or a resubmission token. Sign out when done.

POST input is bounded JSON, not a URL, workflow argument, public log, persistent browser storage or command line. The page serves only three packaged static assets from the same Functions assembly. Browser credentials are memory-only; same-origin login requests use JSON, an exact Origin check, redirect-disabled shared HTTP transport and no cookies. The diagnostic reads only existing owner partitions through the installed table repository; it cannot read legacy invoice-only item partitions, write records, read general business profiles, send notification or operate other management groups. A private application audit event records a stable SHA-256 pseudonym of the signed actor/context and fixed observation, never the target reference, invoice body, raw actor/group, emailed code, bearer or storage failure detail. Table dependency tracing is suppressed for the exact lookup. Audit correlation is not a complete regulated retention or immediate token-revocation implementation.

## Interpreting observations

- Stable Ready/Frozen plus verified line fingerprint is evidence, not permission to retry a notification.
- Preparing is an unknown in-progress writer: verify fencing/quiescence; do not recover solely because of elapsed time.
- Retryable/pending reserved issue requires the unchanged original request and normal domain idempotency checks. A stale/changed version, malformed checkpoint, missing committed parent or incompatible fingerprint is not retry authority.
- Legacy invoice-only lines are intentionally unverified; do not read other billers' lines.
- Queue accepted, provider submitted and confirmed delivered are different observations. Notification owns provider acceptance, failure and retry semantics; never blindly resend or report queue acceptance as delivery.
- The page does not perform recovery mutations, issue an invoice, send, settle, alter customer/account data or revoke a session. Any future bounded safe action must use the normal verified domain and authorization, with its own conditional tests and exact operation consent.

## Verification scope and follow-up

The public-source synthetic build verifies packaged assets and exact config, signed-token operator/group/resource restrictions, actual installed shared Role-table entitlement issuance, same-origin guards, real shared client POST contracts against intercepted synthetic transport, read-only owner table adapter and domain cases, sanitized response and audit. Run the standard protected TEST pipeline against the independent feature head and verify same-tier operator role acceptance with an approved synthetic TEST registration; ordinary biller and wrong-tier tokens must fail. Confirm the actual public exchange registration and private application Role setup in each environment before enabling use. Until that live proof exists, this source is not a deployed operations endpoint. No separate operator GitHub repo, manual encryption workflow, command-line reference or real notification is needed.
