# Application-owned queries (#167)

The normal Invoicing application bearer channel can use these bounded, read-only JSON operations rather than obtain a direct storage repository for query results:

| POST route | Request | Response |
| --- | --- | --- |
| `billees/query` | `BilleeDirectoryQuery` | `BilleePage` |
| `billees/get` | `BilleeLookupQuery` | `BilleeRecord` |
| `invoices/query` | `InvoiceDirectoryQuery` | `InvoiceBrowsePage` |
| `invoices/get` | `InvoiceLookupQuery` | `InvoiceBrowseDetails` |

The public Contracts package owns these DTOs. The underlying application flows, directory lifecycle and invoice browse behavior are the same as the existing MCP use cases. There is no new token issuer, write operation, storage-coordinate API, browser capability issuance or change in MCP scopes/tool schema. Existing application identity supplies the owner context; no owner is a request argument. Filter and continuation inputs are in bodies, not URL query values. Replies are non-cacheable, and known application failure outcomes are mapped to fixed HTTP statuses.

A caller follows the returned opaque continuation until it is absent, including filtered pages with zero rows. The detail response's line evidence is explicit: unverified historical lines are not returned, and a consumer must not silently fall back to an unverified direct-table read. The existing normal issuance and logical-line routes remain unchanged.

This is an incremental query contract, not proof that every current Portal presentation field is covered. Portal #5 must verify and, if required, extend the appropriate owned application read model before adopting it. Existing direct read and mutation permissions and historical layout remain unchanged; no legacy retirement, real mutation, production policy change or new Portal deployment is authorized by this implementation.
