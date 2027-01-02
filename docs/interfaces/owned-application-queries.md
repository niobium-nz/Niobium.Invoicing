# Application-owned queries (#167)

<a id="rule-owned"></a>

<!-- rule:owned -->
For application queries and billee commands, derive the biller and group from the verified application bearer. Reject MCP tokens, caller-supplied owners and unverified host principals. Billee queries and commands use BilleeDirectoryFlow with BillerHome. Invoice queries use InvoiceBrowseFlow with the biller partition and stored tenant. Return detail lines only from verified committed history. Keep operator permissions separate. Never add a direct Table writer.
<!-- /rule -->

## Queries and authorization

[OwnedInvoicingQueries](../../src/Niobium.Invoicing.Server/OwnedInvoicingQueries.cs)
and [billee commands](owned-billee-commands.md) use the same
[HTTP adapter](../../src/Niobium.Invoicing.Server/OwnedInvoicingHttp.cs).
It reads the [application exchange](../identity-business-binding.md#application-exchange)
bearer through `PrincipalParser`. The shared
[`InvoiceApplicationAuthorization.Resolve`](../../src/Niobium.Invoicing.Server/InvoiceOperationsApi.cs)
checks the registered group, signed subject and configured resource. An operator role
is unnecessary for these owner operations.

[BilleeDirectoryFlow](../../src/Niobium.Invoicing.Core/Billees/BilleeDirectoryFlow.cs)
checks the biller’s registered home for directory reads and commands.
[InvoiceBrowseFlow](../../src/Niobium.Invoicing.Core/Flows/InvoiceBrowseFlow.cs)
isolates the invoice partition by biller and checks the stored owner and tenant.
The detail domain also validates the requested invoice ID.

| POST route | Request | Response |
| --- | --- | --- |
| `/billees/query` | `BilleeDirectoryQuery` | `BilleeApplicationPage` |
| `/billees/get` | `BilleeLookupQuery` | `BilleeRecord` |
| `/invoices/query` | `InvoiceDirectoryQuery` | `InvoiceApplicationPage` |
| `/invoices/get` | `InvoiceLookupQuery` | `InvoiceApplicationDetails` |

The public Contracts package defines these read-only views. Send filters and
continuations in the JSON body. Queries allow at most 4 KiB and JSON depth 3.
The adapter rejects URL queries, duplicate fields and unknown properties.
Responses use `no-store`. Continue even after an empty page if a continuation
is present. Keep the same operation, owner, filters and page size. MCP and
application continuations are separate.

## What callers can rely on

The directory cards include address and email. Invoice cards include time zone,
culture and currencies. Details add the stored settlement, particulars and
billing fields. The [browse domain](../../src/Niobium.Invoicing.Core/Domains/InvoiceBrowse.cs)
returns verified lines from the invoice's committed history, including eligible
legacy invoices. If line evidence is `Unverified`, lines are omitted. These
responses issue no HTML links, credentials or storage coordinates.

The [local query tests](../../src/Niobium.Invoicing.Integration.Tests/OwnedInvoicingQueryTests.cs)
and [historical v1 deployed TEST scenarios](https://github.com/niobium-nz/Niobium.Invoicing/blob/60cb27bda03a7297519fc5397b9932853c067432/src/Niobium.Invoicing.Deployment.Tests/DeployedOwnedApplicationQueryTests.cs)
cover owner isolation and response boundaries. Portal adoption requires its own
browser evidence for the selected revision. Existing direct grants, historical
layouts and logical line routes remain unchanged. Follow the
[retirement plan](../direct-storage-retirement.md) before any change to grants.
