# Application-owned queries (#167)

The normal Invoicing application bearer channel can use these bounded, read-only JSON operations rather than obtain a direct storage repository for query results:

| POST route | Request | Response |
| --- | --- | --- |
| `billees/query` | `BilleeDirectoryQuery` | `BilleeApplicationPage` |
| `billees/get` | `BilleeLookupQuery` | `BilleeRecord` |
| `invoices/query` | `InvoiceDirectoryQuery` | `InvoiceApplicationPage` |
| `invoices/get` | `InvoiceLookupQuery` | `InvoiceApplicationDetails` |

The public Contracts package owns these DTOs. The underlying application flows, directory lifecycle and invoice browse behavior are the same as the existing MCP use cases. There is no new token issuer, write operation, storage-coordinate API, browser capability issuance or change in MCP scopes/tool schema. Each query verifies the actual normal application-exchange bearer via the existing shared `PrincipalParser`, then applies the same registered application/group and configured exchange-resource binding used by the normal Invoicing application policy. It does not require an operator entitlement or accept a different channel's credential. The verified user/group supplies the owner context; no owner is a request argument. Existing legacy endpoints keep their existing contract. Filter and continuation inputs are in bodies, not URL query values. Replies are non-cacheable, and known application failure outcomes are mapped to fixed HTTP statuses.

A caller follows the returned opaque continuation until it is absent, including filtered pages with zero rows. Application query and MCP continuation purposes are distinct while preserving the original MCP cursor representation. The detail response's line evidence is explicit: unverified historical lines are not returned, and a consumer must not silently fall back to an unverified direct-table read. The existing normal issuance and logical-line routes remain unchanged.

The application projections cover the current Portal directory card address/email, invoice card time zone/culture and amount currencies, and invoice edit presentation's settled amount, particulars and billing details in addition to the shared invoice summary/detail and verified line data. These are explicit view contracts rather than raw storage entities. This is not yet browser acceptance. Portal #5 must verify and, if required, extend the appropriate owned application read model before adopting it. Existing direct read and mutation permissions and historical layout remain unchanged; no legacy retirement, real mutation, production policy change or new Portal deployment is authorized by this implementation.
