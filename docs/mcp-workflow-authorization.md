# Opt-in biller workflow access

The billee directory, invoice browsing and invoice issuance use the existing
Invoicing MCP authorization server, not the Portal token exchange. Each tool
must check its grant and the authenticated biller and management group. List
filtering is not a substitute for authorizing a direct call.

| Scope requested in addition to `invoicing.mcp.read` | Tools enabled |
| --- | --- |
| None | Existing `get_invoice_status`, `preview_invoice_draft`, `get_invoice_draft` |
| `invoicing.mcp.draft` | `create_invoice_draft` |
| `invoicing.mcp.directory` | `list_billees`, `get_billee`, `list_invoices`, `get_invoice`, `preview_invoice_issue` |
| `invoicing.mcp.billees` | `create_billee`, `update_billee`, `disable_billee` |
| `invoicing.mcp.issue` | `issue_invoice` |

The three new permissions are independent; a directory-only client cannot
write, a billee-management client cannot issue, and issuance does not grant
draft or billee-management permissions. Request directory and issue access
together for an end-to-end preview and issue flow. A client that manages
billees may also request directory access to find or verify them. No grant
adds sending, payment or cancellation. See [Invoice MCP](invoice-mcp.md) for
how the operations work.

The protected-resource and authorization-server metadata list the scopes
allowed by at least one configured client. They are not grants. The
unauthenticated Bearer challenge keeps the existing default of read (and draft
only if every registered client permits it). New workflow permissions must
be explicitly requested by the client, allowed in that client's
`InvoiceMcpOAuthOptions:Clients:<index>:AllowedScopes` registration, and
authorized through the browser flow. The browser names the additional access
before sign-in finishes. Existing access and refresh tokens cannot acquire
new permissions; reconnect after a server/client configuration change. Removing
a grant from a client registration stops refresh of that grant; any already
issued access token retains its original short expiry.

## Verification and deployment

For an isolated synthetic host, configure a client with an explicit
`AllowedScopes` list and matching resource/callback for that host. For example,
a read-only directory connection requests
`invoicing.mcp.read invoicing.mcp.directory`; for the whole workflow add only
the additional permissions the client needs. Check both discovery documents,
the tool list for the granted token, and an attempted direct call without each
required scope. For issuance, verify an owned synthetic invoice was committed
without a notification. Never reuse a TEST registration or credentials in PROD.

The reviewed GitHub publisher now supports `MCP_OAUTH_WORKFLOW_PERMISSIONS`
as the environment-specific comma-separated subset of
`directory,billees,issue`, in addition to enabled base `read` or
`read-draft`. Deploying code or granting new server scopes alone does not
change existing ChatGPT tokens. Update the existing private plugin's requested
scopes and reconnect to obtain its new grant. A metadata scope advertisement
does not establish an authenticated grant. Do not hand-edit Function App
settings.

The owner approved the production opt-in after TEST synthetic acceptance
([#111](https://github.com/niobium-nz/Niobium.Invoicing/issues/111),
[#112](https://github.com/niobium-nz/Niobium.Invoicing/issues/112),
[#113](https://github.com/niobium-nz/Niobium.Invoicing/issues/113)).
Directory/billee permissions can be enabled independently. Historical MCP
issuance used scoped lines ([#120](https://github.com/niobium-nz/Niobium.Invoicing/issues/120)).
The 28 December owner clarification supersedes that new-write layout, not
the scope authorization: the restored writer places new MCP, HTTP and queue
lines in the original invoice-ID partition and refuses conflicting creation.
Preserve compatible historical scoped readers and receipts. Existing
production rows are not automatically migrated; deployment and writer-fence
acceptance are separate. [Current storage decision](invoice-item-isolation.md). Use only the
existing registered PROD client, separate from TEST, and retain the ordinary
read-only production checks. No notifications, payment or cancellation scopes
are included. See [production deployment](delivery-and-operations.md#production-mcp-oauth).
