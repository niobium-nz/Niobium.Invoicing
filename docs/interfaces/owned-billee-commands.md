# Application billee commands (#164)

The three [command handlers](../../src/Niobium.Invoicing.Server/OwnedBilleeCommands.cs)
share the [application bearer and ownership checks](owned-application-queries.md#queries-and-authorization).
Each passes the signed owner and group to the same
[BilleeDirectoryFlow](../../src/Niobium.Invoicing.Core/Billees/BilleeDirectoryFlow.cs)
used by [MCP](../invoice-mcp.md#additional-opt-in-biller-workflows).
It verifies the biller's management group against `BillerHome`.

| POST route | JSON request | Effect |
| --- | --- | --- |
| `/billees/create` | `BilleeCreateRequest` | Create once with a chosen UUID. Retry with the same ID and details. |
| `/billees/update` | `BilleeUpdateRequest` | Replace the complete active profile using the observed version. Omitted optional fields are cleared. |
| `/billees/disable` | `BilleeDisableRequest` | Use the observed version to start disablement. A completed disable returns the original durable marker receipt on retry. |

Commands accept at most 8 KiB and JSON depth 8 for nested profile details.
The [command serializer](../../src/Niobium.Invoicing.Server/OwnedInvoicingHttp.cs)
is classified separately from the query serializer in the
[application release contract](../../src/Niobium.Invoicing.Integration.Tests/ApplicationReleaseContractTests.cs).
Keep the existing strict field and URL checks. Responses use `no-store`.
Success returns `BilleeMutationReceipt`. Missing and foreign data stay concealed.
No command sends email, deletes a profile or modifies historical invoices.

## Disablement and verification

Only the verified private stop establishes durable disablement. A conditional
profile change alone may be interrupted. Preserve that distinction and check
[concurrent edits and retries](../invoice-mcp.md#additional-opt-in-biller-workflows).
Keep existing personalized grants until [retirement](../direct-storage-retirement.md)
has its own approval and consumer evidence.

[PR #180](https://github.com/niobium-nz/Niobium.Invoicing/pull/180) added these
handlers after the [descriptor classifier](https://github.com/niobium-nz/Niobium.Invoicing/pull/178).
Use [command tests](../../src/Niobium.Invoicing.Integration.Tests/OwnedBilleeCommandTests.cs)
for ownership, validation and lifecycle cases. Check the exact release run for
deployment status.

The [historical v1 deployed TEST scenario](https://github.com/niobium-nz/Niobium.Invoicing/blob/60cb27bda03a7297519fc5397b9932853c067432/src/Niobium.Invoicing.Deployment.Tests/DeployedOwnedApplicationQueryTests.cs)
uses a dedicated synthetic subject and one fresh billee. It checks create,
exact retry, update and disable receipts, the durable marker, existing own
and foreign record versions, and invoice identities and versions. Clean up
only after complete verification. Confirm profile removal and immediate
absence before deleting the exact marker. Preserve evidence on uncertainty.
This fixture grants no authority for real billee changes, production migration,
original-key writer transition, historical scoped-record disposition, Portal cutover or permission retirement.
