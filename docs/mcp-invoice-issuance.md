# Prepare and issue a customer invoice over MCP

Tracks [#112](https://github.com/niobium-nz/Niobium.Invoicing/issues/112). This path issues
an invoice without sending it. It does not collect payment, cancel an invoice, or create a recipient link.

1. Use `list_customers` or `get_customer` with the directory permission to select
   an active customer. The tool resolves biller and management group from the signed-in
   account, never from model-supplied owner IDs.
2. Call `preview_invoice_issue` with the selected `customerId`, lines (subject, description,
   unit price in integer cents, and whole-unit quantity), and any due date, billing cycle,
   billing period start/end, terms or payment instructions. The quote includes the effective due date,
   applied payment instructions, and exact tax, subtotal, total and currency. Correct the input and
   preview again as needed. An existing saved draft can provide the starting customer, lines and due
   date; it is neither modified nor automatically marked issued. Omit the due date for the existing
   seven-day default. Omit instructions to keep the biller default; an empty value clears them.
3. After the biller confirms the reviewed content and amounts, call `issue_invoice` with the
   same input, the quote's exact `reviewedDueBy` and `reviewRevision`, and a new UUID
   `operationId`. It needs explicit `invoicing.mcp.issue` authority as well as the basic
   MCP permission, not merely read or draft authority. If editable input, currency, tax treatment
   or the effective due date changed, review the new quote before issuing with a new operation ID.
   The revision is a comparison value, not an access token; scope and authenticated ownership
   are checked separately. The revision also covers the biller and customer identities,
   addresses and contact fields that appear on the final invoice, tax identity and treatment,
   logo/template, currency, culture and time zone. Changes to those fields invalidate the
   quote even when the total is unchanged; the revision does not expose the underlying
   private values. The saved invoice ID, issue time and derived reference are allocated
   when issuing and do not invalidate an otherwise identical quote.
4. Save the invoice ID returned in the receipt. Use `get_invoice_status` with it. If an issue
   call times out or returns a concurrent preparation conflict, retry with the **same** operation
   ID, reviewed values and input. Never start a replacement operation merely because the first
   response was lost. If a crashed writer leaves incomplete preparation, the existing invoice
   recovery procedure applies. A completed operation returns its original receipt even if the
   customer is later disabled; a new issue of that customer is refused.

The operation ID, saved draft ID and reverse-millisecond invoice ID have separate meanings.
The operation checkpoint is conditionally stored in the new private `InvoiceIssueOperation`
table, keyed by biller and operation UUID. The first invoice checkpoint conditionally creates the
parent with a storage-only operation marker. An occupied invoice ID is never treated as a request
to edit it, including when another writer had the same clock millisecond. The allocator advances
to another ID only after reading a parent proven to occupy the candidate. Invoice preparation,
audited content snapshots, item readiness and explicit no-notification behavior still use
`IssueFlow`; MCP does not create invoice rows independently. The
[issue-operation domain](../src/Niobium.Invoicing.Core/Drafts/InvoiceIssueOperationDomain.cs)
owns the conditional checkpoint transitions. It advances a conflicted allocation
only after verifying another invoice occupies it. It confirms completion from an
acknowledged issue flow or an independently read ready invoice for that operation.

New issue operations preserve the submitted line order in stored rows,
invoice details, HTML and any later notification. Line IDs are opaque.
Version-2 issue operations use a fixed-width sequence for documents with ten
to 100 lines. Shorter documents keep their original line IDs. Existing version-1 issue operations keep their original line IDs
and retry behavior, including any older display order. Existing invoices,
fingerprints, history and previously frozen notifications are not rewritten.
Use a compatible publisher on rollback: older MCP issue code does not resume
version-2 operation records.

**Rollout boundary:** Fresh MCP-issued invoices always select biller-scoped
line storage, in both TEST and PROD. Existing scope configuration controls
access. Ordinary HTTP/queue issuance still follows its existing TEST-only scoped
pilot; existing invoices keep their saved layouts. The legacy line partition
contains only the timestamp-based invoice ID, so new MCP invoices must never
use it. The old Portal line reader requires the compatible service-details path
for scoped invoices. Rollback must retain a compatible layout reader and may
withdraw the issue scope; never reset an issued invoice to the legacy layout.
