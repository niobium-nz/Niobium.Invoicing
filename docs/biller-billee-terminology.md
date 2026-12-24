# Biller, billee and Identity user

Use existing Invoicing domain language across product screens, code, documentation,
MCP tool names and JSON contracts.

| Term | Meaning |
| --- | --- |
| Identity user | An authenticated account in Niobium.Identity; a Login references its User GUID. |
| Management group (Invoicing tenant) | The registered logical Identity application. Distinct from the authenticated user or a Billee. |
| Biller | Business issuing invoices. For an interactive biller, its ID is the verified Identity User GUID. A trusted queue producer can also use a manually provisioned website biller. |
| Billee | Recipient billed by the biller. Its record is held in the biller's own `Billee` partition. It need not be an Identity account or service user. |

Avoid the ambiguous word “customer” for these specific roles: it can mean the
service user (biller) or invoice recipient (billee). See
[Identity application and account binding](identity-business-binding.md).

## Canonical names after cutover

| Surface | Required name |
| --- | --- |
| MCP directory tools | `list_billees`, `get_billee`, `create_billee`, `update_billee`, `disable_billee` |
| MCP JSON/draft/issue/browse fields | `billeeId`, `billeeName`, `billees` and corresponding Billee contracts |
| OAuth scope and deployment setting | `invoicing.mcp.billees`; `billees` member of `MCP_OAUTH_WORKFLOW_PERMISSIONS` |
| Durable disablement | `BilleeDisablement` table and `BilleeVersion` field |
| Private draft/issuance persistence | Existing JSON bytes and request/review hashes (private ABI 1), not public aliases |
| Local Portal | `/billees` route; Billees screen and navigation |

The owner explicitly selected a coordinated breaking naming correction.
There are no legacy MCP aliases, legacy JSON fields, legacy scope aliases or
obsolete Portal directory route. The application exchange, Identity sign-in,
billers, Invoice and Billee tables, business ownership and all commercial
data remain unchanged. The old client must authorize again using the new scope.
OAuth refresh grants keep their original scope; removal of the old scope
requires fresh browser authorization, rather than silently expanding or mapping a grant.
The wire-2 access-token validator rejects even a still-unexpired signed grant
containing the retired scope, and a refresh of that family returns `invalid_grant`
and conditionally revokes the family. No blanket signing-key or client-secret
rotation or operator deletion is required. Both conditions are exercised in
isolated token and storage tests.

OAuth reauthorization and client tool-definition refresh are separate. For the
private development MCP, update its configured scope set and [refresh its metadata](https://developers.openai.com/plugins/deploy/connect-chatgpt#refresh-metadata)
so its tool names and request/response definitions match the running server.
A published plugin can deliver a staged OAuth configuration update through the
[client's in-chat reconnect prompt](https://developers.openai.com/plugins/deploy/submission#update-your-mcp-server)
when a user next needs authorization; it does not require reinstalling the plugin.
The resource's 401 discovery challenge lets the client initiate sign-in, but does
not itself replace cached schemas or guarantee silent consent. This was a
one-time owner-approved breaking terminology correction before customer-facing
release, not the default upgrade model. Keep the new permission identifier
stable for unchanged semantics; see the [plugin update runbook](authentication-rollout.md#chatgpt-mcp-plugin-updates).

## One-time transition

The old protocol used `list_customers`, `get_customer`, `create_customer`,
`update_customer`, `disable_customer`, `customerId`, `customerName`,
`customers` and `invoicing.mcp.customers`. These are migration identifiers
only and must not appear in the new application contract. The old
`CustomerDisablement` table is relocated; prove it empty or migrate
exact durable markers before cutover. `InvoiceDraft`, `InvoiceIssueOperation`
and Billee creation fingerprints keep their existing private JSON/hash
representation (private persistence ABI 1). Do not rewrite or discard saved
drafts, operation allocations, or receipts merely because the public field
names changed. The private storage codec maps to canonical Billee DTOs at the
MCP boundary; it does not accept old public tool, property, or scope names.
Retain original tables/evidence; never drop a table to make the rename pass.
Perform the transition per environment. Coordinate TEST and PROD client scope
and environment variable changes with the exact deployed build, after
independent tests of the expected schema. Keep private registered client
credentials and configured callbacks separate per environment.
