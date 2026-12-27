# API and messaging contracts

[Compiled functions, triggers, authorities and wire revisions](interfaces/release-contracts.md) · [MCP permissions](mcp-workflow-authorization.md)

<a id="rule-grants"></a>

<!-- rule:grants -->
Q15. Check the parent invoice and its stored layout before granting item access. For scoped items verify biller and management group and derive the partition on the server. Grant Query only for the exact partition. Keep the ownership control ahead of general controls. Never add a blanket entitlement to either item table.
<!-- /rule -->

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

The [deployed suites](integration-tests.md#deployed-test-environment-suite) exercise registration and application exchange in TEST, together with issuance, public links, health and the key-protected debug routes. Interactive OAuth checks depend on access mode. [host.json](../src/Niobium.Invoicing.Server/host.json) sets an empty route prefix. [Program.cs](../src/Niobium.Invoicing.Server/Program.cs) configures the shared Identity middleware as the sole application exchange. Anonymous Functions triggers still have application checks.

| Method / path | Handler and input | Controls | Success / side effects |
| --- | --- | --- | --- |
| `POST /billees/query`, `POST /billees/get` | [Directory queries](interfaces/owned-application-queries.md) | Application bearer, verified biller and registered group, matching BillerHome | Read-only page or record with version and disabled state. |
| `POST /invoices/query`, `POST /invoices/get` | [Invoice queries](interfaces/owned-application-queries.md) | Application bearer, verified biller and stored group | Read-only page or details. Return only verified historical lines. |
| `POST /billees/create`, `POST /billees/update`, `POST /billees/disable` | [Directory commands](interfaces/owned-billee-commands.md) | Application bearer and matching BillerHome. Updates and disablement require the observed version. | Mutation receipt. No email or historical invoice changes. |
| `POST /invoices` | [NewInvoice.Run](../src/Niobium.Invoicing.Server/NewInvoice.cs); JSON `IssueInvoiceRequest` | Access-token principal needs GUID Sid/GroupSid matching BillerID/Tenant; validation helper; decoded invoice age check | `OkResult` (200), no response invoice body. Persists invoice/items; forces NotifyBillee=false. |
| `GET /{issuer}/invoices/{invoice}?token=...` | [GetHTMLInvoice.Run](../src/Niobium.Invoicing.Server/GetHtmlInvoice.cs) | Anonymous. Rejects blank token, nonpositive ID or empty issuer with 404. The domain checks the token against the current saved invoice. | 200 `text/html` with `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. Reads invoice/items. No billee account required. |
| `GET /email/{issuer}/invoices/{invoice}` | [EmailInvoice.Run](../src/Niobium.Invoicing.Server/EmailInvoice.cs); no body | Functions host requires a valid function key; no application biller/JWT check | Empty 201 after EmailFlow completes, including its missing-recipient skip. May freeze/save the invoice, enqueue notification and persist Delivered. |
| `GET /debug/{issuer}/invoices/{invoice}` | [DebugInvoice.Run](../src/Niobium.Invoicing.Server/DebugInvoice.cs); no body or link token | Functions host requires a valid function key; no application biller/JWT check | 200 `text/html` with `Cache-Control: no-store`; reads saved invoice/items without creating a token, freezing, saving or notifying. |
| `GET /{issuer}/invoices/{invoice}/items` | [GetInvoiceItems](../src/Niobium.Invoicing.Server/InvoiceItemsFunctions.cs) | Application bearer, same owning biller and stored management group; biller-scoped layout only | 200 plain camel-case `InvoiceItem[]` in numeric line-ID order, with no storage metadata, `Cache-Control: no-store`. No writes. |
| `GET /{issuer}/invoices/{invoice}/status` | `InvoiceLifecycleFunctions.GetInvoiceStatus` | Authenticated biller Sid and invoice management-group GroupSid | Non-cacheable lifecycle summary. Returns 404 after soft deletion. |
| `GET /{issuer}/invoices/{invoice}/recipient-link` | [GetInvoiceRecipientLink](../src/Niobium.Invoicing.Server/InvoiceRecipientLinkFunctions.cs) | Owning biller and invoice management group | Current managed generation, issue and expiry times, and any revocation time. |
| `POST /{issuer}/invoices/{invoice}/recipient-link/replace` | `ChangeInvoiceRecipientLinkRequest` | Same checks, expected generation, operation UUID and reason | Audited conditional replacement and a non-cacheable URL valid for 90 days. |
| `POST /{issuer}/invoices/{invoice}/recipient-link/revoke` | `ChangeInvoiceRecipientLinkRequest` | Same checks, expected generation, operation UUID and reason | Audited conditional revocation and current link metadata. |
| `GET /{issuer}/invoices/{invoice}/history?cursor=...` | `InvoiceLifecycleFunctions.GetInvoiceHistory` | Same owning-biller/group checks on every request; optional bound continuation | One verified committed snapshot and an optional continuation, `Cache-Control: no-store`; no write |
| `POST /{issuer}/invoices/{invoice}/soft-delete` | `SoftDeleteInvoiceRequest` | Same owning-biller/group checks, stable operation and reason | Conditional archive with committed audit evidence. Exact replay returns the original result. |
| `POST /{issuer}/invoices/{invoice}/cancel` | `CancelInvoiceRequest` | Same owning-biller/group boundary; stable operation/reason and known no-payment history | Conditional cancellation plus atomic audit; exact replay returns status |
| `POST /{issuer}/invoices/{invoice}/payment-history/reconcile` | `ReconcileInvoicePaymentHistoryRequest` | Same boundary; stable operation, historical finding, reason and evidence reference | Records immutable eligibility evidence; known payments cannot be erased |
| `POST /{issuer}/invoices/{invoice}/payments`, `POST /{issuer}/invoices/{invoice}/payments/reversals` | [Manual payment records](#manual-payment-records) | Owning biller and group, stable operation identity | Record evidence with history. No money movement or notification. |
| `GET /{issuer}/invoices/{invoice}/payments/balance`, `GET /{issuer}/invoices/{invoice}/payments/{operation:guid}` | [Payment queries](../src/Niobium.Invoicing.Server/InvoicePaymentFunctions.cs) | Owning biller and group | Read committed balance or a selected operation. |
| `POST /mcp` | [Invoice MCP](invoice-mcp.md) over Streamable HTTP | Verify biller, group, read and [tool-specific grants](mcp-workflow-authorization.md). Authorized GET and DELETE return 405. | Status and draft workflows, plus opt-in browsing, billee management and reviewed issuance. No notification, payment or cancellation. |
| `GET /invoice-views`, `POST /invoice-views` | [MCP visual links](mcp-invoice-issuance.md#visual-links) | Private 30-minute capability submitted by form | Open the page, then view the preview or verified saved invoice. No recipient link is issued. |
| `GET /.well-known/oauth-authorization-server`, `GET /.well-known/oauth-protected-resource/mcp` | [OAuth discovery](authentication-and-mcp-oauth.md#endpoint-and-discovery-contract) | Anonymous | Authorization metadata if enabled, otherwise 404. |
| `GET /oauth/authorize` and `POST /oauth/login` | [Browser sign-in](authentication-and-mcp-oauth.md#browser-authorization-sequence) | Registered client, exact callback, resource, scopes and S256, followed by a browser-bound login for the chosen app | Continue to registration or return a single-use authorization code after authentication and authorization. |
| `POST /oauth/register` | [Biller form](identity-business-binding.md#register-a-biller) | Bound user, transaction, cookie and CSRF proof | Register and resume authorization, or cancel without issuing a code. |
| `POST /oauth/token` | [MCP code redemption and renewal](authentication-and-mcp-oauth.md#refresh-and-revocation) | Registered client plus code, callback, resource and PKCE verifier, or authenticated refresh client plus current refresh token | Scoped access token and, for refresh clients, a rotating refresh token. |
| `POST /oauth/revoke` | Revoke a refresh session | Authenticated refresh client and refresh token | HTTP 200 for revoked and unknown tokens. |
| `POST /biller/registration` | [Registration API](identity-business-binding.md#register-a-biller) | Identity assertion for the selected app | 201 on creation, 200 on identical retry. Does not issue a token. |
| `GET /operations`, `GET /operations/page.js`, `GET /operations/page.css`, `GET /operations/config` | [Operations page](../src/Niobium.Invoicing.Server/InvoiceOperationsPage.cs) | Anonymous | Packaged assets and limited sign-in configuration. No invoice data. |
| `POST /operations/challenge`, `POST /operations/session` | [Operator sign-in](operations/invoice-incident-page.md#existing-identity-and-entitlement) | Same origin and registered group. Session requires verified email, active biller and operator access. | Start the Identity challenge or obtain the authorized application bearer. |
| `GET /operations/access`, `POST /operations/incident` | [Read-only diagnosis](operations/invoice-incident-page.md#single-operation) | Application bearer, operator role and group-specific read entitlement | Verify access or classify one incident. No recovery action. |
| `GET /health` | [DeploymentInfo.Run](../src/Niobium.Invoicing.Server/DeploymentInfo.cs) | Anonymous, no credentials or runtime settings returned | Build commit, public release metadata and contract versions. Verify the exact pushed SHA separately from dependency health. |
| `POST /token` | Shared `Niobium.Platform.Identity` middleware handles [RFC 8693 form exchange](identity-business-binding.md#application-exchange) | Registered client and resource, valid Identity assertion, active billing profile | Application access token in JSON. GET returns 405. The [fallback binding](../src/Niobium.Invoicing.Server/Placeholder.cs) fails with 503 if reached. |
| `GET /rsas` | [Placeholder.RSAS](../src/Niobium.Invoicing.Server/Placeholder.cs), intercepted by ResourceTokenMiddleware | Access principal, requested resource entitlement/control | 200 JSON StorageSignature; fallback placeholder returns empty 200. |

Middleware endpoint names are configurable, but placeholder trigger routes are compiled from default constants. Invoice listing historically used direct table access. The [history guide](invoice-history.md#authenticated-history-reading) describes bounded revision pagination and cursor compatibility. The [manual payments guide](invoice-payments.md) describes receipt, reversal and balance routes.

The Portal uses the logical line route only when the loaded invoice declares biller-scoped items. Older legacy invoices retain their existing direct item reader. The application route returns 400 for malformed IDs, 401 for missing or ineligible authentication, 403 for another biller or management group, 404 for missing or soft-deleted invoices, and 409 for legacy layout, unfinished preparation, or a concurrent parent version change. It does not fall back to the legacy table, change storage permissions, or alter the invoice edit-age rule. MCP OAuth tokens are not application bearers.

`NewInvoice.Run` rejects an issue time more than 30 minutes old; it does not implement a symmetric clock-skew window. It returns 401 for missing claims and explicit 403 for identity/age mismatches. Invalid date encoding returns 400. Local tests parse signed synthetic access tokens through the installed PrincipalParser and execute ASP.NET results. The deployed suite exercises missing/invalid credentials, identity mismatches, successful issuance, validation errors and frozen-update rejection through the real middleware/binding pipeline.

## Requests, serialization and errors

The selected [field catalog](domain-and-data.md#field-catalog) covers `IssueInvoiceRequest`, `InvoiceItem`, party snapshots and the derived `IssueInvoiceCommand`. Functions binds the ordinary invoice request. The [owned application routes](interfaces/owned-application-queries.md) use separate bounded JSON readers. Queue serialization is established by matched Niobium `JsonMarshaller`: camelCase output, case-insensitive input, ordinary System.Text.Json values, with null/default values included. Dates are ISO-8601 strings, GUIDs are strings, IDs/cents are JSON integers, cycles/tax kinds are numeric, and `Amount` is an object such as `{"cents":0,"currency":"NZD"}`. `Occurried`, `Source`, `Target` are ignored on command JSON. Required C# members do not validate currencies, relationships or amount ranges.

The HTTP endpoint invokes DataAnnotations validation. On the queue,
[`IssueInvoiceCommand.Sanitize`](../src/Niobium.Invoicing.Contracts/IssueInvoiceCommand.cs)
fills an empty `BilleeID` from the embedded `Billee.ID` when present. It preserves
a conflicting explicit ID so Core can reject the request.
Both paths then use [Core billing validation](billing-validation.md)
to check ownership, line identities, currency, dates and arithmetic before writing.

Error paths differ:

- `NewInvoice` validation failure returns 400 `application/json`, a dictionary mapping member names to arrays of messages.
- Framework HTTP error middleware catches Niobium `ApplicationException`, returns numeric `code`, `message`, and `reference` (or a validation payload for a validation reference), using HTTP status equal to its code when valid, otherwise 500.
- A missing biller or billee can produce NotFound. Changing frozen content produces Conflict. The domain rejects an invalid link credential with Forbidden and a missing embedded template with InternalServerError.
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

The [manual payment contract and rollout](invoice-payments.md#application-candidate-manual-receipt-api)
defines the retry, reversal, opening-balance, authorization and verification limits
for the payment routes above.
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
| BillerInvoiceItem | No table entitlement descriptor | Historical committed scoped documents only: Query for the server-derived partition after checking Sid/GroupSid and its stored layout |
| InvoiceIssueOperation | Existing server-private operation records; no direct entitlement descriptor | Explicit resource-token denial and immutable ID-admission metadata are planned in the separate restored runtime, not deployed by verifier preparation. |
| Billee | Query, Add, Delete, Update | Personalized user/biller partition |
| Billable | Query, Add, Delete | Personalized user/biller partition |

`SignatureService` accepts the first applicable grant. Keep
[InvoiceItemAccessControl](../src/Niobium.Invoicing.Server/InvoiceItemAccessControl.cs)
ahead of general grants. The table describes source registrations. External
roles and outstanding SAS grants require their own inventory. Neither a
resource SAS nor an application bearer determines [recipient link expiry](invoice-recipient-links.md#policy-for-new-links).
Consult the [direct storage retirement plan](direct-storage-retirement.md)
before changing a grant or an existing client's access path.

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
| Settlement | Functions owns completion and redelivery. The handler leaves failures to the host. Check the deployed suite for runtime evidence. |

Declared incoming queue settings: lock 5 minutes, TTL 14 days, max delivery count 10, dead-letter on expiry, no sessions, no duplicate detection. A configured 10-minute duplicate history window has no effect while detection is disabled. Session ordering and exactly-once processing are not promised. Functions concurrency/lock renewal defaults are not explicitly overridden in `host.json`; actual host settings remain unverified.

## Outgoing notification and retries

[EmailFlow](../src/Niobium.Invoicing.Core/Flows/EmailFlow.cs) publishes
`NotifyCommand` to `notifycommand` through `NotificationQueueOptions`.
[Core](../src/Niobium.Invoicing.Core/Niobium.Invoicing.Core.csproj) references
[Notification.Contracts 2.0.26](niobium-integration.md#dependency-baseline-for-provider-delivery-receipts).

| Field | Invoicing mapping |
| --- | --- |
| `MessagingEntry.ID` and `NotifyCommand.ID` | Full `invoiceID@biller` identity, also used as the transport MessageId |
| `Tenant` | Issuing biller. The Invoicing management group is separate. |
| `Channel` | `Invoice` |
| `Destination`, `DestinationDisplayName` | Captured recipient email and billee name |
| `Parameters` | Unencoded display strings, `INVOICE_URL` with its URI-escaped credential and `INVOICE_ITEM` dictionaries for subject, description, unit price, quantity and line total |
| `Token` | Unassigned. The link credential is part of the URL. |

Use the [compiled application contract](../src/Niobium.Invoicing.Integration.Tests/ApplicationReleaseContractTests.cs)
for the envelope, serializer and payload when changing a wire contract. Preserve the
semantic revision and [rollback checks](release-rollback.md) for unchanged behavior.
Revise the contract and tests together when behavior changes.

The flow skips blank recipient email. A failed freeze prevents publication. Enqueue failure leaves the frozen state for an eligible retry. Saving the legacy `Delivered` timestamp can fail after the queue has accepted the message. [Delivery receipts](invoice-lifecycle.md#provider-delivery-receipts) track mail-server acceptance separately. See [link compatibility](security.md#invoice-link-compatibility).

**Q11 replay** preserves the snapshot, item order, formatting culture, original link and endpoint. Changed frozen content receives 409. Eligible exact retries republish the same message, including after an uncertain enqueue result. [Managed-link changes](invoice-recipient-links.md#replacement-revocation-and-notification-replay) can prevent further enqueues. Notification owns downstream inbox and provider recovery. See [preparation and recovery](invoice-recovery.md).

**Q28 requirements:** Notification must retry uncertain provider submissions multiple times with exponential backoff and jitter within the 24-hour provider window using the same idempotency key and frozen payload. Persist the attempt/window state across restarts. After the window, hold unknown outcomes for investigation; require an explicit resend decision when provider evidence cannot resolve them. Durable suppression of confirmed submissions outlives that window. A deliberate extra copy needs a separate operation identity. Verify concurrency, restart, lost-response and time-boundary cases; SDK send retries and Functions redelivery do not implement this policy.

## Incoming delivery evidence

Notification authenticates provider webhooks and publishes internal events
through its own Service Bus namespace. Invoicing consumes both queues using
`NotificationQueueOptions`. No public callback handles these events.

| Queue | Event and handler |
| --- | --- |
| `notificationdeliveryevent-invoicing` | [NotificationDeliveryEvent](../src/Niobium.Invoicing.Server/InvoiceNotificationDeliveryConsumer.cs) for provider progress including verified mail-server acceptance |
| `notificationsubmissionfailureevent-invoicing` | [NotificationSubmissionFailureEvent](../src/Niobium.Invoicing.Server/InvoiceNotificationFailureConsumer.cs) for definitive template or provider failures |

Both consumers check the envelope ID against the event ID. The
[delivery projection](invoice-lifecycle.md#provider-delivery-receipts)
correlates the original frozen notification and preserves evidence across
duplicates and out-of-order events. A saved `Delivered` timestamp on the
invoice is enqueue evidence. Only verified recipient mail-server acceptance
establishes Delivered in authenticated status. Late receipts cannot reverse
cancellation or alter payment history.

Check [receipt tests](../src/Niobium.Invoicing.Integration.Tests/InvoiceNotificationDeliveryTests.cs),
[failure tests](../src/Niobium.Invoicing.Integration.Tests/InvoiceNotificationFailureTests.cs)
and [listener configuration](environment-configuration.md#notification-receipt-consumer).
Confirm the actual receiver deployment and the producer's selected route separately.
