# Biller, billee and Identity user

Use the existing Invoicing domain language in product screens, documentation,
MCP descriptions, and all newly introduced Invoicing business names.

| Term | Meaning |
| --- | --- |
| Identity user | An authenticated account in Niobium.Identity; a Login references its User GUID. |
| Management group (Invoicing tenant) | The registered logical Identity application. Distinct from the authenticated user or a Billee. |
| Biller | Business issuing invoices. For an interactive biller, its ID is the verified Identity User GUID. A trusted queue producer can also use a manually provisioned website biller. |
| Billee | Recipient billed by the biller. Its record is held in the biller's own `Billee` partition. It need not be a registered Identity user or service user. |

Avoid using “customer” for these specific roles: it could mean either the service
user (the biller) or the invoice recipient (the billee). The role determines
ownership, not the email address. For the exact account, application and data
relationships see [Identity applications and biller registration](identity-business-binding.md).

## Current compatibility while preparing the one-time cutover

Some previously published or persisted identifiers use the older
word “customer”. They refer to the **billee**, not the logged-in biller.
This table is a compatibility map, not a second domain model.

| Surface | Existing identifier kept for compatibility |
| --- | --- |
| MCP directory tools | `list_customers`, `get_customer`, `create_customer`, `update_customer`, `disable_customer` |
| MCP JSON and draft/issue/browse contract | `customerId`, `customerName`, `customers`, and existing related JSON properties. Their values are billee data. |
| OAuth scope and deployment setting | `invoicing.mcp.customers`; the `customers` member of `MCP_OAUTH_WORKFLOW_PERMISSIONS`. This scope grants billee maintenance to the signed-in biller. |
| Durable disablement evidence | `CustomerDisablement` table, `CustomerVersion` and existing marker schema. The marker is for a Billee and remains effective across edits and retries. |
| Existing Core CLR types and serialized values | `CustomerDirectoryFlow`, `CustomerDetails` and related names; persisted draft/issue/cursor formats and fingerprints. |
| Local Portal | The directory uses Billees at `/billees`; the old route was intentionally removed. |

Renaming any of these identifiers is a contract migration, not a wording
correction. The ordinary terminology correction must not change the actual
table name, saved data, ownership, signed scope semantics, JSON schema or tool
availability. Do not interpret a version/name change as authorization to
discard durable disablement or reassign biller ownership. A future coordinated
migration must preserve old stored data and manage plugin rediscovery or
reauthorization and callers of already-published contracts.

The owner has selected the full breaking MCP naming correction, including no former tool, JSON or scope aliases. This reviewed preparation lets the trusted publisher and independent test harness verify one exact schema at a time. The follow-up application release will activate only the new Billee wire identifiers. Private draft and issuance JSON and review/content hashes remain on their existing persistence ABI, independent of the public DTO names. This preserves saved drafts, completed receipts and in-flight allocation/retry identities without rewriting valid records; it is not a public compatibility alias. The Billee creation fingerprint is unchanged. The old physical disablement marker table is different: prove it empty or migrate exact markers without losing evidence before relocating it to the canonical table.
