# Invoice MCP

> **Authentication redesign approved 11 December 2026:** use the [Invoicing OAuth design](authentication-and-mcp-oauth.md) and [migration checklist](authentication-rollout.md) for new authentication work. Invoicing owns its MCP authorization server; Identity remains headless; clients are statically registered and no separate scope-consent page is required. The Entra customer setup below documents the existing implementation pending verified cutover, not the target architecture. Entra workload authentication for Profile remains separate and must be preserved.

The Invoicing MCP endpoint lets a signed-in biller inspect invoice status,
preview totals and save and retrieve drafts. The stateless Streamable HTTP
endpoint is `/mcp`. The Azure Functions route delegates protocol handling to the
[MCP .NET SDK 2.4.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.4.0).

## Access

Supply the signed-in biller's Invoicing access token in the `Authorization`
header using the Bearer scheme. Its signed `Sid` and `GroupSid` identify the
biller and management group. The token must carry the application role
`invoicing.mcp.read`. The existing role lookup for that biller and group supplies
the role when Invoicing issues a fresh access token. Treat role assignment as
an explicit service-access grant.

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

## Existing ChatGPT with Entra OAuth - superseded target

The owner selected ChatGPT with Entra OAuth on 1 December 2026. That target was superseded by the 11 December redesign linked above; this section is retained to describe the pre-cutover implementation, not as new onboarding guidance.

The MCP endpoint can validate Entra v2 access tokens for a dedicated Invoicing resource app. This
path uses a single authorized Entra tenant and ChatGPT OAuth client, the
delegated `Invoicing.Read` scope, and an explicit mapping from each approved
Entra object ID to a biller and management group. The mapping is applied after
token validation and only within the MCP request. Multiple approved Entra
accounts can share a biller when they map to the same management group.

Set the `InvoiceMcpEntraConfiguration` application setting to one JSON object
for the target service environment. The existing Key Vault reference path
supports supplying the whole settings object in one deployment binding.

| JSON field | Value |
| --- | --- |
| `Enabled` | `true` when the reviewed Entra registration and mappings are ready |
| `TenantId` | Approved Entra tenant ID |
| `ResourceAppId` | Dedicated Invoicing API registration's application ID |
| `ChatGptClientId` | OAuth client registration's application ID used by ChatGPT |
| `ResourceUrl` | Canonical HTTPS URL ending in `/mcp`, also registered as the Application ID URI |
| `Billers[].ObjectId` | Approved user's Entra object ID in the configured tenant |
| `Billers[].BillerId` and `Billers[].ManagementGroupId` | The authorized Invoicing identity for that account |
| `Billers[].MayCreateDrafts` | `true` for an account approved to create drafts |

In the resource app manifest, set `api.requestedAccessTokenVersion` to `2`.
Set the Application ID URI to the same canonical endpoint as `ResourceUrl`.
Expose `<ResourceUrl>/Invoicing.Read` and `<ResourceUrl>/Invoicing.Draft`.
Entra uses that URI for the OAuth resource and scopes. The v2 token audience
is the resource app's `ResourceAppId` GUID. [Microsoft Entra MCP guidance](https://learn.microsoft.com/en-us/entra/agent-id/secure-mcp-server-with-entra-id) · [Microsoft Graph application API](https://learn.microsoft.com/graph/api/resources/apiapplication?view=graph-rest-1.0)

Add both delegated scopes to the ChatGPT client registration and use the
redirect URI from the actual ChatGPT custom MCP configuration. Enter any OAuth
client secret in ChatGPT's connection setup. The initial challenge asks ChatGPT
to obtain consent for both scopes. Draft creation also requires
`MayCreateDrafts` on the approved account mapping. Reconnect an existing
read-only connection to consent to the draft scope.

When enabled, the server advertises protected resource metadata at
`/.well-known/oauth-protected-resource/mcp` and in the 401 challenge. Its
authorization server is the tenant's versioned Entra OAuth 2.1 endpoint
`https://login.microsoftonline.com/<tenant-id>/oauth21/2026-08`, whose discovery
metadata advertises PKCE with `S256` for ChatGPT. Entra v2 access tokens carry
`https://login.microsoftonline.com/<tenant-id>/v2.0` as their issuer, which the
API validates along with the signature, audience and lifetime. A valid token
also needs the approved client, account mapping and delegated read scope.
[ChatGPT OAuth](https://developers.openai.com/plugins/build/auth) ·
[Entra discovery and token validation](https://learn.microsoft.com/en-us/entra/agent-id/secure-mcp-server-with-entra-id)

The TEST deployment reads the optional GitHub environment secret
`APPSETTING_INVOICEMCPENTRACONFIGURATION` and supplies the JSON to
`InvoiceMcpEntraConfiguration` through the existing Key Vault hooks. Set the
approved Entra account object ID and the existing test biller in the mapping.
Verify that ChatGPT completes consent, reads status, previews totals and saves
and retrieves a draft for an approved TEST customer. Repeat creation with
the same ID and input to verify that it returns the original draft. The
local tests use synthetic signing keys to verify the challenge and token
boundaries.
[Reviewed activation](delivery-and-operations.md#chatgpt-entra-test-workflow-activation) ·
[Live ChatGPT TEST results](implementation-progress.md#b10-live-chatgpt-test-access)

## Verification

Local component tests run signed synthetic access tokens through the installed
platform bearer middleware and the Functions result adapter. The bearer
middleware passes unrecognized tokens downstream to the MCP handler.
[Niobium 4.2.80 bearer middleware](https://github.com/niobium-nz/Niobium/blob/e82065df679af28d78b02ce1b25d78b970c57172/Niobium.Platform.Identity/BearerTokenMiddleware.cs)

Core tests cover the calculation, due dates,
profile ownership, currency and bounds. Candidate Azure tests use the existing
test signing configuration and owned invoice fixtures to exercise role checks,
ownership, status and an unchanged invoice ETag. The preview's external profile
lookup has local coverage with controlled service responses. Production
verification continues to use the [five read-only checks](integration-tests.md#read-only-production-suite).
