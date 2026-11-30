# Invoice MCP

The first B10 increment lets a signed-in biller inspect invoice status and
calculate a draft. The stateless Streamable HTTP endpoint is `/mcp`. The Azure
Functions route delegates protocol handling to the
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

Draft previews calculate an unsaved invoice in memory. Persisted drafts and
dedicated machine delegation are subsequent B10 work. Sending, cancellation and
payment tools require their own approved scopes under Q29.
[Business decisions](decisions-and-risks.md#q29-delivery-follow-through-and-accepted-business-recommendations)

## Verification

Local component tests run the SDK through the same Functions result adapter with
signed synthetic access tokens. Core tests cover the calculation, due dates,
profile ownership, currency and bounds. Candidate Azure tests use the existing
test signing configuration and owned invoice fixtures to exercise role checks,
ownership, status and an unchanged invoice ETag. The preview's external profile
lookup has local coverage with controlled service responses. Production
verification continues to use the [five read-only checks](integration-tests.md#read-only-production-suite).
