# API and messaging contracts

**Issuer identity.** An interactive biller signs in to the registered group
and completes [Invoicing registration](identity-business-binding.md#interactive-biller).
For a [trusted website](identity-business-binding.md#trusted-website-biller),
operations provisions `(A1, W1)` in Identity Profile. The website needs no
Login or User. Its RBAC-authorized backend supplies `Tenant=A1` and
`BillerID=W1` on `issueinvoicecommand`. The consumer still validates the command
and retrieves the billing profile when issuing a new invoice. Keep this bypass
exclusive to the private queue.

## Registering a biller

Use [`POST /biller/registration`](identity-business-binding.md#register-a-biller)
with a signed Niobium.Identity assertion for the selected registered app.
The server derives the biller, group and billing Profile keys. Hosts serving several
logical applications require `X-Invoicing-Application` on registration and
exchange. A missing Profile at `POST /token` returns `registration_required`.
The [MCP sign-in](authentication-and-mcp-oauth.md) handles this through
`POST /oauth/register` and resumes the original authorization request.

## Effective HTTP surface

The [deployed suites](integration-tests.md#deployed-test-environment-suite) exercise registration and application exchange in TEST, together with issuance, public links, health and the key-protected debug routes. Interactive OAuth checks depend on the configured client and scopes. [host.json](../src/Niobium.Invoicing.Server/host.json) sets an empty route prefix. The normal application exchange uses the shared `Niobium.Platform.Identity` middleware; MCP OAuth is a distinct protocol. Anonymous Functions triggers still have application checks.

| Method / path | Handler and input | Controls | Success / side effects |
| --- | --- | --- | --- |
| `POST /invoices` | [NewInvoice.Run](../src/Niobium.Invoicing.Server/NewInvoice.cs); JSON `IssueInvoiceRequest` | Access-token principal needs GUID Sid/GroupSid matching BillerID/Tenant; validation helper; decoded invoice age check | `OkResult` (200), no response invoice body. Persists invoice/items; forces NotifyBillee=false. |
| `GET /{issuer}/invoices/{invoice}?token=...` | [GetHTMLInvoice.Run](../src/Niobium.Invoicing.Server/GetHtmlInvoice.cs) | Anonymous. Rejects blank token, nonpositive ID or empty issuer with 404. The domain checks the token against the current saved invoice. | 200 `text/html` with `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. Reads invoice/items. No billee account required. |
| `GET /email/{issuer}/invoices/{invoice}` | [EmailInvoice.Run](../src/Niobium.Invoicing.Server/EmailInvoice.cs); no body | Functions host requires a valid function key; no application biller/JWT check | Empty 201 after EmailFlow completes, including its missing-recipient skip. May freeze/save the invoice, enqueue notification and persist Delivered. |
| `GET /debug/{issuer}/invoices/{invoice}` | [DebugInvoice.Run](../src/Niobium.Invoicing.Server/DebugInvoice.cs); no body or link token | Functions host requires a valid function key; no application biller/JWT check | 200 `text/html` with `Cache-Control: no-store`; reads saved invoice/items without creating a token, freezing, saving or notifying. |
| `POST /billees/query` | [OwnedInvoicingQueries](../src/Niobium.Invoicing.Server/OwnedInvoicingQueries.cs); Contracts `BilleeDirectoryQuery` | Verified ordinary application bearer; server derives owning biller and group, validates list filters/limits and opaque cursor | 200 `BilleeApplicationPage`, no storage coordinates or writes. |
| `POST /billees/get` | Same; `BilleeLookupQuery` | Same owner/group; caller selects only Billee ID | 200 `BilleeRecord` (application details/version), no writes. |
| `POST /billees/create` | [OwnedBilleeCommands](../src/Niobium.Invoicing.Server/OwnedBilleeCommands.cs); Contracts `BilleeCreateRequest` | Same verified normal bearer; chosen ID and complete typed details; create-only, exact retry | 200 minimal `BilleeMutationReceipt` (no directory details), creates one owned Billee. No invoice/notification. |
| `POST /billees/update` | Same; `BilleeUpdateRequest` | Complete active profile replacement with observed version | 200 mutation receipt; stale version or incompatible lifecycle refused. No invoice/notification. |
| `POST /billees/disable` | Same; `BilleeDisableRequest` | Observed version fences first soft-disable transition; persistent original marker on already-disabled/exact retry | 200 mutation receipt; no physical Billee deletion or prior invoice change/notification. |
| `POST /invoices/query` | [OwnedInvoicingQueries](../src/Niobium.Invoicing.Server/OwnedInvoicingQueries.cs); `InvoiceDirectoryQuery` | Same owner/group; bound continuation and optional owned Billee filter | 200 `InvoiceApplicationPage`, no storage coordinates or writes. |
| `POST /invoices/get` | [OwnedInvoicingQueries](../src/Niobium.Invoicing.Server/OwnedInvoicingQueries.cs); `InvoiceLookupQuery` | Same owner/group; committed logical invoice snapshot, never infer unattributed legacy lines | 200 `InvoiceApplicationDetails`, including verified logical lines when available, regional/currency/settled presentation fields; no writes or recipient-link token. |
| `GET /{issuer}/invoices/{invoice}/items` | [GetInvoiceItems](../src/Niobium.Invoicing.Server/InvoiceItemsFunctions.cs) | Application bearer, same owning biller and stored management group; biller-scoped layout only | 200 plain camel-case `InvoiceItem[]` in numeric line-ID order, with no storage metadata, `Cache-Control: no-store`. No writes. |
| `GET /{issuer}/invoices/{invoice}/status` | `InvoiceLifecycleFunctions.GetInvoiceStatus` | Authenticated biller Sid and invoice management-group GroupSid | Non-cacheable lifecycle summary. Returns 404 after soft deletion. |
| `GET /{issuer}/invoices/{invoice}/recipient-link` | [GetInvoiceRecipientLink](../src/Niobium.Invoicing.Server/InvoiceRecipientLinkFunctions.cs) | Owning biller and invoice management group | Current managed generation, issue and expiry times, and any revocation time. |
| `POST /{issuer}/invoices/{invoice}/recipient-link/replace` | `ChangeInvoiceRecipientLinkRequest` | Same checks, expected generation, operation UUID and reason | Audited conditional replacement and a non-cacheable URL valid for 90 days. |
| `POST /{issuer}/invoices/{invoice}/recipient-link/revoke` | `ChangeInvoiceRecipientLinkRequest` | Same checks, expected generation, operation UUID and reason | Audited conditional revocation and current link metadata. |
| `GET /{issuer}/invoices/{invoice}/history?cursor=...` | `InvoiceLifecycleFunctions.GetInvoiceHistory` | Same owning-biller/group checks on every request; optional bound continuation | One verified committed snapshot and an optional continuation, `Cache-Control: no-store`; no write |
| `POST /{issuer}/invoices/{invoice}/soft-delete` | `SoftDeleteInvoiceRequest` | Same owning-biller/group checks, stable operation and reason | Conditional archive with committed audit evidence. Exact replay returns the original result. |
| `POST /{issuer}/invoices/{invoice}/cancel` | `CancelInvoiceRequest` | Same owning-biller/group boundary; stable operation/reason and known no-payment history | Conditional cancellation plus atomic audit; exact replay returns status |
| `POST /{issuer}/invoices/{invoice}/payment-history/reconcile` | `ReconcileInvoicePaymentHistoryRequest` | Same boundary; stable operation, historical finding, reason and evidence reference | Records immutable eligibility evidence; known payments cannot be erased |
| `POST /mcp` | [Invoice MCP](invoice-mcp.md) over Streamable HTTP | Signed-in biller/group, registered client and each tool's explicit [scope/eligibility](mcp-workflow-authorization.md) | Owned invoice/Billee browse, preview, draft, directory lifecycle and explicitly authorized reviewed issuance. Issuance does not automatically notify. |
| `GET /oauth/authorize` and `POST /oauth/login` | [Browser sign-in](authentication-and-mcp-oauth.md#browser-authorization-sequence) | Registered client, exact callback, resource, scopes and S256, followed by a browser-bound login for the chosen app | Continue to registration or return a single-use authorization code after authentication and authorization. |
| `POST /oauth/register` | [Biller form](identity-business-binding.md#register-a-biller) | Bound user, transaction, cookie and CSRF proof | Register and resume authorization, or cancel without issuing a code. |
| `POST /oauth/token` | [MCP code redemption and renewal](authentication-and-mcp-oauth.md#refresh-and-revocation) | Registered client plus code, callback, resource and PKCE verifier, or confidential client plus current refresh token | Scoped access token and a rotating refresh token for confidential clients. |
| `POST /oauth/revoke` | Revoke a refresh session | Confidential client and refresh token | HTTP 200 for revoked and unknown tokens. |
| `POST /biller/registration` | [Registration API](identity-business-binding.md#register-a-biller) | Identity assertion for the selected app | 201 on creation, 200 on identical retry. Does not issue a token. |
| `GET /health` | [DeploymentInfo.Run](../src/Niobium.Invoicing.Server/DeploymentInfo.cs) | Anonymous, no credentials or runtime settings returned | 200 JSON readiness, source commit, release run/attempt/publisher and wire/persistence/challenge versions; deployed tests require exact release identity. Not a dependency health probe. |
| `POST /token` | Shared `Niobium.Platform.Identity` middleware handles [RFC 8693 form exchange](identity-business-binding.md#application-exchange) | Registered client and resource, valid Identity assertion, active billing profile | Application access token in JSON. GET returns 405. The [fallback binding](../src/Niobium.Invoicing.Server/Placeholder.cs) fails with 503 if reached. |
| `GET /rsas` | [Placeholder.RSAS](../src/Niobium.Invoicing.Server/Placeholder.cs), intercepted by ResourceTokenMiddleware | Access principal, requested resource entitlement/control | 200 JSON StorageSignature; fallback placeholder returns empty 200. |

Middleware endpoint names are configurable, but placeholder trigger routes are compiled from default constants. Invoice listing historically used direct table access. The [history guide](invoice-history.md#authenticated-history-reading) describes bounded revision pagination and cursor compatibility. The [manual payments guide](invoice-payments.md) describes receipt, reversal and balance routes.

The current local-development [Portal](https://github.com/niobium-nz/Niobium.Invoicing.Portal/blob/main/docs/invoice-line-layout.md) uses the four normal application POST queries. It no longer requests SAS or reads Table Storage, and does not choose physical invoice layout. `/invoices/get` reads the verified committed logical snapshot for either legacy or scoped invoices and does not present unverified legacy lines as known. The older GET `/items` route remains available to existing eligible clients only for scoped layout: 400 malformed IDs, 401 missing/ineligible authentication, 403 wrong biller/group, 404 missing/soft-deleted invoice, 409 legacy layout/uncommitted or concurrently changed parent. It never falls back to another table. No existing direct grant is retired by Portal adoption. MCP OAuth tokens are not ordinary application bearers.

Normal owned query bodies use strict camel-case JSON, a 4 KiB body bound/depth 3 and no URL query inputs or caller-selected ownership. Commands use the same [verified application boundary](../src/Niobium.Invoicing.Server/OwnedInvoicingHttp.cs), strict unmapped/duplicate property rejection with a separately declared 8 KiB body bound/depth 8 for nested typed Billee details, not MCP grants or prepopulated host principals. Responses are `Cache-Control: no-store`; malformed input is 400, missing/ineligible authentication 401, unmatched registered application/resource authority 403, unavailable owned/foreign records 404, version/semantic conflict 409 and classified dependency unavailable 503. The domain owns the continuation and authoritative content; clients must preserve it across pages, not construct physical coordinates. The exact [server and Portal acceptance](https://github.com/niobium-nz/Niobium.Invoicing/issues/167#issuecomment-8097944730) includes real deployed synthetic legacy and scoped logical reads plus local Release browser verification, rather than a manual QA requirement. The three additive command DTOs are in the signed public Contracts 2.0.145. [Exact #180 acceptance](https://github.com/niobium-nz/Niobium.Invoicing/issues/164#issuecomment-8099235128) establishes protected candidate/pinned-main 123/123 each, exact reviewed normal PROD read-only delivery, and the synthetic command sequence's mandatory inclusion from exact source (not separately observed per-case logs). Existing direct grants and clients are not yet retired.

`NewInvoice.Run` rejects an issue time more than 30 minutes old; it does not implement a symmetric clock-skew window. It returns 401 for missing claims and explicit 403 for identity/age mismatches. Invalid date encoding returns 400. Local tests parse signed synthetic access tokens through the installed PrincipalParser and execute ASP.NET results. The deployed suite exercises missing/invalid credentials, identity mismatches, successful issuance, validation errors and frozen-update rejection through the real middleware/binding pipeline.

## Requests, serialization and errors

The complete [field catalog](domain-and-data.md#field-catalog) covers `IssueInvoiceRequest`, `InvoiceItem`, party snapshots and the derived `IssueInvoiceCommand`. Ordinary invoice request binding is provided by Functions; the owned application query and Billee command adapter separately validates the applicable bounded strict JSON body. Queue serialization is established by matched Niobium `JsonMarshaller`: camelCase output, case-insensitive input, ordinary System.Text.Json values, with null/default values included. Dates are ISO-8601 strings, GUIDs are strings, IDs/cents are JSON integers, cycles/tax kinds are numeric, and `Amount` is an object such as `{"cents":0,"currency":"NZD"}`. `Occurried`, `Source`, `Target` are ignored on command JSON. Required C# members do not validate currencies, relationships or amount ranges.

The invoice HTTP endpoint invokes DataAnnotations validation, but the request/items have no comprehensive business validators. `IssueInvoiceCommand.Sanitize` copies embedded `Billee.ID` into `BilleeID`. No recursive item ownership/currency validation is established by this helper.

Error paths differ:

- `NewInvoice` validation failure returns 400 `application/json`, a dictionary mapping member names to arrays of messages.
- Framework HTTP error middleware catches Niobium `ApplicationException`, returns numeric `code`, `message`, and `reference` (or a validation payload for a validation reference), using HTTP status equal to its code when valid, otherwise 500.
- Missing biller/billee causes the domain's NotFound error; delivered-domain update causes Conflict; a rejected link credential causes Forbidden in the domain; missing embedded template causes InternalServerError.
- Framework/Azure/JSON/timezone/culture exceptions outside that exception type propagate to the host. Do not promise one universal error schema.
- Queue handlers throw on invalid parse/validation; HTTP middleware does not turn queue failures into HTTP responses.

A synthetic generic framework error shape is `{"code":404,"message":"Biller does not exist.","reference":null}`. Do not log actual error bodies indiscriminately: references and underlying failures can contain identifiers or input data.

## Safe contract construction example

This is an offline construction example, not a live request or proof of valid service configuration. Replace the synthetic identities only in an approved isolated environment; biller profile, billee record and matching principal must exist. Generating IDs at execution time avoids teaching callers to replay an expired timestamp example.

```csharp
using Niobium.Finance;
using Niobium.Invoicing;

long invoiceId = Invoice.ParseID(DateTimeOffset.UtcNow);
InvoiceItem item = InvoiceItem.BuildNew(invoiceId, "NZD");
item.Subject = "Example service";
item.UnitPriceCents = 10000;
item.Quantity = 1;
IssueInvoiceRequest request = new()
{
    InvoiceID = invoiceId,
    Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111"),
    BillerID = Guid.Parse("22222222-2222-2222-2222-222222222222"),
    BilleeID = Guid.Parse("33333333-3333-3333-3333-333333333333"),
    InvoiceItems = [item],
    DueBy = DateTimeOffset.UtcNow.AddDays(7),
    Settled = new Amount(0L, "NZD"),
    NotifyBillee = false,
};
```

HTTP issuance credentials are `Authorization: Bearer <ACCESS_TOKEN>`; never embed real tokens in examples. The manual email route instead requires `x-functions-key: <FUNCTION_KEY>`. Example public link shape: `https://invoice.example.invalid/<BILLER_GUID>/invoices/<INVOICE_ID>?token=<LINK_TOKEN>`.

## Manual payment records

The payment candidate adds owner-authenticated `POST /{issuer}/invoices/{invoice}/payments`,
`POST /{issuer}/invoices/{invoice}/payments/reversals`, and read-only
`GET /{issuer}/invoices/{invoice}/payments/balance` and
`GET /{issuer}/invoices/{invoice}/payments/{operation}`. See the
[manual payment contract and rollout](invoice-payments.md#application-candidate-manual-receipt-api)
for exact retry, reversal, opening-balance, authorization and verification limits.
These routes record evidence; they do not move money or send notifications.
Production verification retains its existing five GET checks.

## Manual debug email

Q26 restores the historical `EmailInvoice` function, which the owner referred to as SendEmail. Call `GET /email/<BILLER_GUID>/invoices/<INVOICE_ID>` on the intended environment, with its existing Functions key in the `x-functions-key` header. There is no `/api` prefix, request body or recipient override. The invoice ID uses the existing reverse-timestamp encoding. Keep the key out of URLs, logs and saved examples. A bearer token alone does not authorize this route.

The handler calls [EmailFlow](../src/Niobium.Invoicing.Core/Flows/EmailFlow.cs). It skips a blank recipient, freezes verified content and its link before the first enqueue, and records acknowledgement after enqueueing. Eligible retries keep the original notification link. An expired, revoked or replaced managed generation cannot be sent again. An empty 201 can include a skipped notification and cannot confirm recipient delivery. Exceptions and cancellation propagate. The Functions key grants privileged operational access across billers.

This historical GET has side effects. Invoke it deliberately for authorized debugging; never use it as a health check, preview link or read-only production integration target. The restoration introduces no new key, Azure resource, package version or alternate sending implementation.

## Read-only debug invoice view

Q27 adds `DebugInvoice`, `GET /debug/<BILLER_GUID>/invoices/<INVOICE_ID>`, with the existing Functions authorization model. Supply a valid key for this function (or an existing host key) in `x-functions-key`; no `/api` prefix, body, bearer token or invoice-link token is required. Use the reverse-timestamp invoice ID. A bearer token alone does not grant access. Keys are privileged operational credentials across billers, not invoice-recipient links; keep them out of URLs and logs.

The endpoint renders saved draft or frozen invoice data using the same HTML encoding and template as public viewing. It returns 200 `text/html` with `Cache-Control: no-store`. Empty biller/nonpositive ID and missing invoices return 404; other domain/rendering errors propagate through the existing middleware. It never generates or exposes a saved link token, freezes an invoice, changes storage, or sends a notification. A draft remains editable after debug viewing.

Public `GET /{issuer}/invoices/{invoice}` requires a matching saved legacy token or a valid current [managed link](invoice-recipient-links.md#managed-link-validation), even with a Functions key. Separate invoice and item reads can observe an update in progress. Production verification stays on the GET-only health and designated-invoice allowlist and never calls the privileged debug route.

## Resource-token and direct-table contract

`GET /rsas` requires integer `type` and nonempty URL-encoded `resource`; `partition` and `id` are optional inputs to controls. Azure Storage Table is resource type `1`. The matched response has `signature` (SAS string), `control` (resource, numeric permission, start/end partition/row keys), `expiry` (Unix seconds) and computed `expires` (DateTimeOffset). It is not an invoice JSON response. Treat the complete response as a credential.

Default Server registrations ([DependencyModule](../src/Niobium.Invoicing.Server/DependencyModule.cs)) are:

| Resource | Default entitlement | Additional scope/control |
| --- | --- | --- |
| Invoice | Query | Personalized to user/biller partition |
| InvoiceItem | No table entitlement descriptor | Query for the specified legacy partition after checking the invoice under Sid and verifying its legacy layout |
| BillerInvoiceItem | No table entitlement descriptor | Query for the server-derived biller-scoped partition after checking the invoice under Sid and GroupSid and verifying its scoped layout |
| Billee | Query, Add, Delete, Update | Personalized user/biller partition |
| Billable | Query, Add, Delete | Personalized user/biller partition |

SignatureService evaluates suitable controls in registration order and accepts the first non-null grant. Default table control and custom ownership control are alternative grant providers, not automatically cumulative checks. Role/Entitlement data can add externally managed grants; this table is the source registration, not an inventory of deployed permissions. Resource SAS defaults to one day in matched SignatureService, while access tokens default to eight hours. Intended link-token lifetime is a separate deferred policy. The direct-table client's query/paging implementation is outside this repository.

For the scoped layout, request `GET /rsas?type=1&resource=BillerInvoiceItem&partition=<INVOICE_ID>` with the canonical invoice row key in `partition`. Use the returned table and its exact `startPartitionKey` for queries. The application checks item layout before evaluating general grants. It returns 403 for missing or mismatched scoped ownership and for requests on an owned scoped invoice through the legacy layout. Legacy grant requests retain the existing owner and invoice-key inputs. Current SAS credentials and external permissions require inventory before a wider rollout.
[Item storage compatibility](invoice-item-isolation.md#compatible-key-and-access)

## Incoming command

| Contract detail | Observed behavior |
| --- | --- |
| Queue / consumer | `issueinvoicecommand`; `IssueInvoiceCommandConsumer.Run` |
| Producer | Niobium.Store private integration, Owner-confirmed Q05; additional deployed producers Unknown |
| Body | Direct serialized `IssueInvoiceCommand`, not a JSON wrapper with `value`; all request fields plus embedded Billee and event ID |
| Media type | Exactly `application/json`; nonmatching/empty body fails parsing; malformed JSON may throw |
| Identity | Infrastructure-controlled producer trust; no user-principal validation in this handler |
| Validation | `TryValidate` invokes Sanitize/DataAnnotations; errors logged then InvalidOperationException thrown |
| Side effects | IssueFlow upserts invoice/items, optionally queues notification |
| Correlation | Service Bus MessageId logged for parsing failures; InvoiceID for validation failures; command.ID is not used as a replay record |
| Settlement | No manual message actions or application dead-letter/replay handler. Functions host owns completion/redelivery on return/failure; runtime behavior not exercised. |

Declared incoming queue settings: lock 5 minutes, TTL 14 days, max delivery count 10, dead-letter on expiry, no sessions, no duplicate detection. A configured 10-minute duplicate history window has no effect while detection is disabled. Session ordering and exactly-once processing are not promised. Functions concurrency/lock renewal defaults are not explicitly overridden in `host.json`; actual host settings remain unverified.

## Outgoing notification and retries

`EmailFlow.RunAsync` sends to the lower-case type-name queue `notifycommand` using `NotificationQueueOptions`. Body is `NotifyCommand`: `id = invoiceID@biller`, `tenant = issuer/biller`, `channel = "Invoice"`, destination email/name and `parameters`. Parameters contain unencoded invoice display strings plus `INVOICE_URL` and an `INVOICE_ITEM` array of subject/description/unit-price/quantity/line-total dictionaries. Its optional contract `Token` is not assigned by this app; the saved invoice-link token is URI-escaped inside the URL.

The current Core consumes Notification.Contracts 2.0.26: [exact published NotifyCommand source](https://github.com/niobium-nz/Niobium.Notification/blob/f7376907c25a614e05fddcb8f79beccb58af964a/src/Niobium.Notification.Contracts/NotifyCommand.cs) and [receipt dependency baseline](niobium-integration.md#dependency-baseline-for-provider-delivery-receipts). The earlier 2.0.7 baseline is historical.

| NotifyCommand field | Type / default / validation | Invoicing value |
| --- | --- | --- |
| ID (inherited) | string event ID | Full invoice identity; also used as transport MessageId |
| Tenant | required Guid with Required attribute; the attribute alone does not reject Guid.Empty | Biller/issuer, not management group |
| Channel | required string, Required and MaxLength(50) | Invoice |
| Destination | nullable string, MaxLength(50); sanitized by trimming | Captured recipient email |
| DestinationDisplayName | nullable string, MaxLength(50); sanitized by trimming | Captured billee name |
| Parameters | required Dictionary<string, object> with Required attribute | Invoice strings and line dictionaries |
| Token | nullable string, MaxLength(5000) | Not assigned |

Inherited NotifyCommand domain-event metadata (Occurried, Source, Target) is ignored in JSON; its base constructor sets current UTC occurrence time and Internal audiences. Invoicing does not invoke NotifyCommand validation before enqueueing. The [matched durable downstream consumer](https://github.com/niobium-nz/Niobium.Notification/blob/f7376907c25a614e05fddcb8f79beccb58af964a/src/Niobium.Notification.Server/NotifyCommandConsumer.cs) validates the command and tenant, rejects a missing stable envelope ID, and delegates the accepted message to its durable notification flow (parse/validation failures return after logging). Provider success is not inferred from an enqueue; definitive submission failures, including missing templates, have a separate typed event. Invoicing registers delivery and submission-failure event consumers using its Notification namespace and same-tier receiver configuration.

Both `MessagingEntry.ID` and `NotifyCommand.ID` use the full invoice identity. The matched broker maps the envelope ID to ServiceBus `MessageId`, sends JSON and may include a type marker and available bearer token in application properties. This app sets no explicit correlation ID, session ID, schedule or retry counter. SDK send retries default to five attempts beyond the original request with configured maximum delay; they do not create business idempotency.

The flow skips blank recipient email. A failed freeze prevents publication. Enqueue failure leaves the frozen state for an eligible retry. Saving the legacy `Delivered` timestamp can fail after the queue has accepted the message. [Delivery receipts](invoice-lifecycle.md#provider-delivery-receipts) track mail-server acceptance separately. See [link compatibility](security.md#invoice-link-compatibility).

**Q11 replay** preserves the snapshot, item order, formatting culture, original link and endpoint. Changed frozen content receives 409. Eligible exact retries republish the same message, including after an uncertain enqueue result. [Managed-link changes](invoice-recipient-links.md#replacement-revocation-and-notification-replay) can prevent further enqueues. Notification owns downstream inbox and provider recovery. See [preparation and recovery](invoice-recovery.md).

**Q28 requirements:** Notification must retry uncertain provider submissions multiple times with exponential backoff and jitter within the 24-hour provider window using the same idempotency key and frozen payload. Persist the attempt/window state across restarts. After the window, hold unknown outcomes for investigation; require an explicit resend decision when provider evidence cannot resolve them. Durable suppression of confirmed submissions outlives that window. A deliberate extra copy needs a separate operation identity. Verify concurrency, restart, lost-response and time-boundary cases; SDK send retries and Functions redelivery do not implement this policy.

The implemented B06 confirmation and definitive submission-failure paths consume [NotificationDeliveryEvent](https://github.com/niobium-nz/Niobium.Notification/blob/f7376907c25a614e05fddcb8f79beccb58af964a/src/Niobium.Notification.Contracts/NotificationDeliveryEvent.cs) and [NotificationSubmissionFailureEvent](https://github.com/niobium-nz/Niobium.Notification/blob/f7376907c25a614e05fddcb8f79beccb58af964a/src/Niobium.Notification.Contracts/NotificationSubmissionFailureEvent.cs) on `notificationdeliveryevent-invoicing` and `notificationsubmissionfailureevent-invoicing`. The shared [InvoiceNotificationDeliveryFlow](../src/Niobium.Invoicing.Core/Flows/InvoiceNotificationDeliveryFlow.cs) verifies the original invoice notification operation before applying the event to its separate conditional `InvoiceNotificationDelivery` projection. Notification owns webhook verification, persistence and internal publication; Invoicing is not a new webhook receiver. Envelope ID, channel, biller and frozen operation must agree. The domain retains earliest verified submission/recipient-mail-server acceptance and latest delay/failure by event time; exact replays preserve evidence. Definitive submission failures include TemplateMissing and ProviderRejected, supported by version-2 rows while reading existing version-1 receipt rows. Verified Delivered means recipient mail-server acceptance, not reading or inbox placement. Legacy Delivered remains first enqueue acknowledgement with unknown confirmation absent further evidence; cancellation and payment state stay independent. See [the implemented lifecycle contract](invoice-lifecycle.md#provider-delivery-receipts). This is current source/package and normal integration coverage, not an observed live provider outcome for a particular notification or an assertion that every tier is currently connected.

No OpenAPI/AsyncAPI generation, route version prefix or message-version field is configured. Contract/package changes need consumer compatibility review and targeted serialization tests. Machine-readable specifications and new tooling were outside the approved documentation scope.

See [cancellation and historical payment evidence](invoice-lifecycle.md) for request limits, conflict semantics, legacy compatibility, receipt evidence and its limits.
