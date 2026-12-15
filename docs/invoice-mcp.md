# Invoice MCP

The Invoicing MCP endpoint lets a signed-in biller inspect invoice status,
preview totals and save and retrieve drafts. The stateless Streamable HTTP
endpoint is `/mcp`. The Azure Functions route delegates protocol handling to the
[MCP .NET SDK 2.4.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.4.0).

## Access

For ChatGPT, use separate private plugins for [TEST](authentication-rollout.md#chatgpt-verification-before-cutover)
and [production](authentication-rollout.md#production-chatgpt-connection).
The client uses a static registration and the exact callback from ChatGPT.
Invoicing hosts the sign-in form and authenticates the user through Niobium.Identity.
The current pilot uses a fixed binding. The [public registration
contract](identity-business-binding.md) derives the group from the verified
registered app and the biller from the authenticated user. A first-time user
completes registration before OAuth can continue. Customer Entra registrations and account mappings have
no role in this flow. The separate Profile workload identity is still required.

Send the access token in the `Authorization` header using the Bearer scheme.
The OAuth token must target this environment's exact MCP resource. It grants
only the requested scopes allowed by the client and account. Each tool also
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

| Tool | Arguments | Result |
| --- | --- | --- |
| `get_invoice_status` | `invoiceId`, the reverse-millisecond identifier supplied by Invoicing | Preparation, delivery, payment history and cancellation status. The owning biller and stored management group must match the signed claims. |
| `preview_invoice_draft` | `customerId`, 1 to 100 `lines` with `unitPriceCents` and `quantity`, and optional ISO 8601 `dueBy` | Currency, subtotal, tax, grand total and due time. The calculation uses the biller's current profile, its stored customer and the existing whole-unit and tax rules. The seven-day default uses the server's draft calculation time. |
| `get_invoice_draft` | `draftId`, the UUID used to create the draft | Saved customer, lines, optional due time and creation time. The owning biller and management group must match the claims. |
| `create_invoice_draft` | Client-generated UUID `draftId` and `draft` with `customerId`, `lines` and optional `dueBy`. Lines include `subject`, optional `description`, `unitPriceCents` and `quantity`. | Saves the draft for an existing customer of the signed-in biller. Requires draft permission. |

Draft previews calculate invoice totals in memory. Saved drafts retain original
input in the `InvoiceDraft` table and record the creating principal. A repeat
with the same draft ID and content returns the original draft. Reusing that ID
with changed content returns a conflict. Draft creation uses a separate table
from issued invoices and their lines. A biller creates a draft with a token
carrying both `invoicing.mcp.read` and `invoicing.mcp.draft`. Sending,
cancellation and payment tools require their own approved scopes under Q29.
[Business decisions](decisions-and-risks.md#q29-delivery-follow-through-and-accepted-business-recommendations)

## Discovery and verification

With OAuth enabled, an unauthenticated request to `/mcp` returns a Bearer
challenge pointing to `/.well-known/oauth-protected-resource/mcp`. Its issuer
publishes `/.well-known/oauth-authorization-server`. With OAuth disabled,
both metadata routes return HTTP 404 with `Cache-Control: no-store` and
the MCP challenge is just `Bearer`. Old customer settings cannot enable
an alternate issuer.

Local HTTP tests check both modes, including rejection of a synthetic
token matching the retired customer configuration. Azure TEST verifies the registered client, sign-in, separate scope
grants, replay and ownership when the [pilot](environment-configuration.md#invoicing-owned-mcp-oauth-test-pilot)
is selected. Verify the real ChatGPT connection separately and record the
result in [issue #74](https://github.com/niobium-nz/Niobium.Invoicing/issues/74).
Automated production verification remains limited to the [five read-only checks](integration-tests.md#read-only-production-suite).
For the private production plugin, verify an authorized invoice status read separately.
