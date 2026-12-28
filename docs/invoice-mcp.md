# Invoice MCP

Start with the [tool and scope matrix](mcp-workflow-authorization.md) for
all 13 registered tools. The [four-tool acceptance check](authentication-rollout.md#check-the-four-tools-in-chatgpt)
covers only the original read and draft grants.

For a browser document preview, pass `includeHtmlLink: true` to
`preview_invoice_issue`; for an actual saved invoice, pass that option to
`get_invoice`. The returned private HTML link expires after 30 minutes, is not
a recipient delivery link, and creates no invoice, durable draft or email.
See [visual links](mcp-invoice-issuance.md#visual-links).

The Invoicing MCP endpoint lets a signed-in biller inspect invoice status,
preview totals and save and retrieve drafts. With explicit additional grants it also
manages the biller's billee directory, issues an invoice without emailing it, and
browses committed invoices. Deploying code alone does not grant these permissions.
The stateless Streamable HTTP
endpoint is `/mcp`. The Azure Functions route delegates protocol handling to the
[MCP .NET SDK 2.4.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.4.0).

## Access

For ChatGPT, use separate private plugins for [TEST](authentication-rollout.md#chatgpt-verification-before-cutover)
and [production](authentication-rollout.md#production-chatgpt-connection).
Existing static clients use the exact registered ChatGPT callback. A separate
read-only [signed TEST pilot](signed-chatgpt-client-test.md#accepted-test-pilot-evidence-29-december-2026)
has verified private metadata-based setup, an owned synthetic read and
same-connection continuity beyond the maximum access-token lifetime, without a
manually copied client secret or repeated sign-in. Its renewal evidence and
limits are recorded in that guide; no existing or published client is replaced.
Invoicing hosts the sign-in form and authenticates the user through Niobium.Identity.
The [public registration
contract](identity-business-binding.md) derives the group from the verified
registered app and the biller from the authenticated user. A first-time user
completes registration before OAuth can continue. Interactive biller Entra registrations and account mappings have
no role in this flow. The separate Profile workload identity is still required.

Send the access token in the `Authorization` header using the Bearer scheme.
The OAuth token must target this environment's exact MCP resource. It grants
only the requested scopes allowed by the registered client for this biller. Each tool also
checks the biller and management group. A read-only token cannot create a draft.

The service continues to accept an authenticated Invoicing principal with
valid `Sid`, `GroupSid` and the appropriate MCP application roles. A token
from the application exchange at `POST /token` is ineligible for MCP access.
See the [two token endpoints](authentication-and-mcp-oauth.md#endpoint-and-discovery-contract).

An unauthenticated request receives 401. An authenticated biller without the role
receives 403. Use a direct HTTP client that omits the `Origin` header. Requests
with an Origin receive 403. Authorized GET and DELETE requests return 405.
POST accepts the SDK's Streamable HTTP protocol with both `application/json`
and `text/event-stream` in `Accept`. Responses carry `Cache-Control: no-store`.
[Streamable HTTP](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)

## Tools

<a id="rule-drafts"></a>

<!-- rule:drafts -->
Preview and retrieval require read access. Saving a draft also requires draft permission. For a new draft verify the active billee belongs to the signed biller. Check biller, group and draft UUID on reads and replays. Retry with the same UUID and content. Preserve the original actor and creation time. Drafts never issue an invoice or send email.
<!-- /rule -->

The invoice recipient belongs to the biller and is called a **billee**.
The MCP contract uses `billee` and `billees` throughout. The older names are intentionally removed; reconnect after updating the requested scope. See the [terminology and cutover guide](biller-billee-terminology.md).

| Tool | Arguments | Result |
| --- | --- | --- |
| `get_invoice_status` | `invoiceId`, the reverse-millisecond identifier supplied by Invoicing | Preparation, delivery, payment history and cancellation status. The owning biller and stored management group must match the signed claims. |
| `preview_invoice_draft` | `billeeId`, 1 to 100 `lines` with `unitPriceCents` and `quantity`, and optional ISO 8601 `dueBy` | Currency, subtotal, tax, grand total and due time. The calculation uses the biller's current profile, its stored billee and the existing whole-unit and tax rules. The seven-day default uses the server's draft calculation time. |
| `get_invoice_draft` | `draftId`, the UUID used to create the draft | Saved billee, lines, optional due time and creation time. The owning biller and management group must match the claims. |
| `create_invoice_draft` | Client-generated UUID `draftId` and `draft` with `billeeId`, `lines` and optional `dueBy`. Lines include `subject`, optional `description`, `unitPriceCents` and `quantity`. | Saves the draft for an existing billee of the signed-in biller. Requires draft permission. |

### Additional opt-in biller workflows

| Tool | What to supply | What to expect |
| --- | --- | --- |
| `list_billees` | Optional `name`, `includeDisabled`, `limit` (1–100; defaults to 25), and `cursor` | Matching named billees with IDs and distinguishing business/location fields. Disabled billees are hidden by default. |
| `get_billee` | Selected `billeeId` | Full biller-owned profile, edit version and disabled state. |
| `create_billee` | New client-generated UUID and `details` | Creates a billee of this biller, not an Identity account; retry the same ID and identical input if the response is lost. |
| `update_billee` | `billeeId`, current `version`, complete `details` | Replaces the profile. Read it first: omitted optional values are cleared. If the version changed, re-read before applying the edit. |
| `disable_billee` | `billeeId`, current `version` | Soft-disables without sending email or erasing historical invoices. Disabled billees cannot be used for new drafts/issuance. |
| `preview_invoice_issue` / `issue_invoice` | Owned active billee, lines, reviewed quote and retained operation ID | [Detailed example, retry rules and environment limits](mcp-invoice-issuance.md). Issue does not send. |
| `list_invoices` | Optional `billeeId`, `pageSize` (1–50; defaults to 25), and `continuation` | Committed biller-owned invoice headers with billee, issue date, totals and preparation/cancellation state. |
| `get_invoice` | Selected `invoiceId` | Frozen parties/addresses, dates, terms, amounts and lines from verified committed history. Legacy rows whose lines cannot be verified return `lineStatus: Unverified` and no guessed line items. No recipient link or token is returned. |

**Example:** Find billees named “Acme”. If two names match, choose by business ID or location,
not by the first result. Use the chosen ID to preview the invoice, check the tax, total and due date,
then issue and save the receipt. To see that billee's history later, pass the ID to `list_invoices`
and the returned invoice ID to `get_invoice`. Creating or disabling a billee does not modify
already-issued invoice snapshots.

Billee mutations return a receipt (billee ID, version and disabled timestamp), not the
full current profile. Reading contact details requires `get_billee` and directory access.
Edits and disables compete on the same billee-row ETag: only one transition can win a version.
Disabling first conditionally marks the profile, remembering the input version so an interrupted
request can finish on retry. The service only reports success after it independently verifies
a permanent stop for that biller/billee ID in service-owned storage. A lost race with an edit
returns a conflict, not an acknowledged disable. The profile fence alone is **pending**:
if a call is interrupted before the private stop is written and an older client replaces or
deletes that profile before a retry, the pending fence can be lost. A failed call is not a
disable receipt. Read the billee again and, if it still exists and should be disabled,
retry with its current version. After the private stop exists, even a lost success response
or an old client deleting and recreating the profile cannot re-enable that billee ID.
Older Portal clients can replace their editable billee row, but those writes cannot make a
disabled ID eligible for a new draft or invoice. The disable operation does not revoke the
Portal's existing table permissions or delete the historical invoice's own snapshot.

For a new billee, `details` requires `name`, `currency`, `culture` and `timeZone` (for example,
`NZD`, `en-NZ` and `Pacific/Auckland`); provide business ID, address or contact fields as needed.
A list can return fewer matches than the page size, even zero; continue while it returns
a cursor. Use each token only with the same tool, signed-in biller, filters and page size.
See [the scope matrix and deployment prerequisites](mcp-workflow-authorization.md).

For a concrete synthetic demonstration, suppose you selected a billee ID from the directory
and the applicable biller tax is 15%. The following is the `arguments` object for
`preview_invoice_issue`; it does not send or save anything:

```json
{
  "input": {
    "billeeId": "40000000-0000-4000-8000-000000000001",
    "lines": [{"subject": "Fixture consultation", "unitPriceCents": 10000, "quantity": 2}]
  }
}
```

At that tax rate on tax-exclusive unit prices, expect 20,000 subtotal, 3,000 tax and
23,000 total in the billee's currency, in minor units. These are example amounts;
use the server's returned totals, due date and review revision for the selected biller.
In TEST, substitute the selected synthetic billee’s actual ID. Only after confirmation
call `issue_invoice` with the same `input`, its review values, and one new operation UUID.

Draft previews calculate invoice totals in memory. Saved drafts retain original
input in the `InvoiceDraft` table and record the creating principal. A repeat
with the same draft ID and content returns the original draft. Reusing that ID
with changed content returns a conflict. Draft creation uses a separate table
from issued invoices and their lines. A biller creates a draft with a token
carrying both `invoicing.mcp.read` and `invoicing.mcp.draft`. No current grant permits sending,
cancellation or payment. Q29 requires a separate permission decision for each.
[Business decisions](decisions-and-risks.md#q29-delivery-follow-through-and-accepted-business-recommendations)

## Finding an expected invoice or billee

An empty list, an unavailable invoice, or a sign-in prompt is not proof that
an invoice or customer record was deleted. Use the existing read-only tools
to investigate before creating another record.

1. Check that the connection is for the intended TEST or PROD service and
   that the account and management group selected in the normal sign-in
   flow are the intended ones. The same email address or display name can
   identify different application-bound accounts. The proposed stable MCP
   account-identification tool ([#183](https://github.com/niobium-nz/Niobium.Invoicing/issues/183))
   is not a currently established tool or evidence that two connections own
   the same data.
2. Clear unintended list filters. Disabled billees are hidden by default;
   a list can return zero matches on a page while still returning a cursor.
   Continue with the original signed-in biller, filters and page size until
   the cursor is absent. A completed empty search means no matches for that
   authorized search, not a statement about another account's data.
3. If you have an existing known record identifier, use its corresponding
   read tool with the intended account. An unavailable or denied record is
   not evidence of deletion. Do not create, issue, send or change a record
   solely to check whether sign-in worked.
4. If the client actually requests sign-in again, use its supported reconnect
   flow on the same intended connection. A wrong account, unavailable
   record or missing business permission is not resolved by repeatedly
   requesting consent, expanding scopes, or creating a new connector.
   See [connection and recovery guidance](authentication-rollout.md).

Record the observed behavior and environment for support without including
email codes, access tokens, private account or record data. In particular,
do not treat a healthy deployment or a successful sign-in as proof of
a successful owned-data read.

## Discovery and verification

With OAuth enabled, an unauthenticated request to `/mcp` returns a Bearer
challenge pointing to `/.well-known/oauth-protected-resource/mcp`. Its issuer
publishes `/.well-known/oauth-authorization-server`. With OAuth disabled,
both metadata routes return HTTP 404 with `Cache-Control: no-store` and
the MCP challenge is just `Bearer`. Old interactive biller authentication settings cannot enable
an alternate issuer.

Local HTTP tests check both modes, including rejection of a synthetic
token matching the retired interactive biller authentication configuration. Azure TEST verifies the registered client, sign-in, separate scope
grants, replay and ownership when [interactive OAuth](environment-configuration.md#invoicing-owned-mcp-oauth-in-test)
is enabled. Verify the real ChatGPT connection separately. The [completed deployment-continuity issue #96](https://github.com/niobium-nz/Niobium.Invoicing/issues/96) is historical; record current private connection and reauthorization evidence in [#130](https://github.com/niobium-nz/Niobium.Invoicing/issues/130), published same-listing update evidence in [#135](https://github.com/niobium-nz/Niobium.Invoicing/issues/135), and stable account-identification acceptance in [#183](https://github.com/niobium-nz/Niobium.Invoicing/issues/183).
Automated production verification remains limited to the [five read-only checks](integration-tests.md#read-only-production-suite).
For the private production plugin, verify an authorized invoice status read separately.
