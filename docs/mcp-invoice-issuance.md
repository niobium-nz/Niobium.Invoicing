# Prepare and issue a billee invoice over MCP

<a id="rule-issue"></a>

<!-- rule:issue -->
Use read plus directory access to preview. After biller confirmation, issue with read plus issue permission, the exact reviewed input, due date and revision. Retry a lost response with the same operation UUID and reviewed values. The 28 December owner decision requires original item keys and fresh-ID admission before creation; retain existing scoped documents without selecting that layout for new restored issuance. Verifier preparation does not activate the new writer. Issuing never sends email or creates a recipient link.
<!-- /rule -->

<a id="rule-preview"></a>

<!-- rule:preview -->
Only a biller with read and directory access can request an MCP visual link. Treat it as a private 30-minute capability that anyone holding it can open. Keep it separate from recipient links. Recheck ownership, visibility and committed lines on each saved invoice view. Never issue or notify from a view.
<!-- /rule -->

[Scope matrix](mcp-workflow-authorization.md) | [Tool arguments](invoice-mcp.md#additional-opt-in-biller-workflows) | [Retry and placement tests](../src/Niobium.Invoicing.Integration.Tests/InvoiceMcpIssueStorageTests.cs)

Tracks [#112](https://github.com/niobium-nz/Niobium.Invoicing/issues/112). This path issues
an invoice without sending it. It does not collect payment, cancel an invoice, or create a recipient link.

1. Use `list_billees` or `get_billee` with the directory permission to select
   an active billee. The tool resolves biller and management group from the signed-in
   account, never from model-supplied owner IDs.
2. Call `preview_invoice_issue` with the selected `billeeId`, lines (subject, description,
   unit price in integer cents, and whole-unit quantity), and any due date, billing cycle,
   billing period start/end, terms or payment instructions. The quote includes the effective due date,
   applied payment instructions, and exact tax, subtotal, total and currency. Set
   `includeHtmlLink: true` on that call to return `htmlPreview.url` and `expiresAt`.
   Open the link to see the actual invoice and line template with a deliberate
   “Preview — not issued” label and reference assigned only upon issue. It is optional
   and requires no saved server draft. Correct the input and preview again as needed. An existing saved draft can provide the starting billee, lines and due
   date; it is neither modified nor automatically marked issued. Omit the due date for the existing
   seven-day default. Omit instructions to keep the biller default; an empty value clears them.
3. After the biller confirms the reviewed content and amounts, call `issue_invoice` with the
   same input, the quote's exact `reviewedDueBy` and `reviewRevision`, and a new UUID
   `operationId`. It needs explicit `invoicing.mcp.issue` authority as well as the basic
   MCP permission, not merely read or draft authority. If editable input, currency, tax treatment
   or the effective due date changed, review the new quote before issuing with a new operation ID.
   The revision is a comparison value, not an access token; scope and authenticated ownership
   are checked separately. The revision also covers the biller and billee identities,
   addresses and contact fields that appear on the final invoice, tax identity and treatment,
   logo/template, currency, culture and time zone. Changes to those fields invalidate the
   quote even when the total is unchanged; the revision does not expose the underlying
   private values. The saved invoice ID, issue time and derived reference are allocated
   when issuing and do not invalidate an otherwise identical quote.
4. Save the invoice ID returned in the receipt. Use `get_invoice_status` with it.
   Call `get_invoice` with `invoiceId` and `includeHtmlLink: true` to get
   `htmlView.url` for the actual owned saved invoice; it renders current authoritative
   invoice data and verified committed lines without creating a recipient link or
   notifying the billee. If an issue
   call times out or returns a concurrent preparation conflict, retry with the **same** operation
   ID, reviewed values and input. Never start a replacement operation merely because the first
   response was lost. If a crashed writer leaves incomplete preparation, the existing invoice
   recovery procedure applies. A completed operation returns its original receipt even if the
   billee is later disabled; a new issue of that billee is refused.

### Visual links

The links are optional 30-minute opaque browser capabilities minted only for a
biller/management group with the directory permission. They do not contain
invoice IDs, business data, an OAuth credential or a recipient-link token. Treat
each link as private: whoever possesses it may view that document until expiry.
No additional public MCP tool or OAuth scope is introduced. Preview links cache
bounded, exact rendered HTML in the private `InvoiceVisualLink` table; an
actual invoice link stores only the owned invoice identity and rechecks ownership,
visibility and verified committed lines whenever opened. Unavailable or unverified
historical line evidence does not expose other billers' legacy rows.

The browser link uses an opaque URL fragment (`/invoice-views#…`). Its
same-origin opening page submits only the random capability in a bounded form
POST and displays the server-rendered HTML. The fragment is never in an HTTP
request path/query/referrer or request-URL telemetry. The route returns
no-store HTML, does not redirect to a recipient credential, and never issues
or sends anything. The private cache stores only digest keys, never the raw
handle. Expired links return 404 immediately;
a bounded rotating cleanup frees expired preview/header/part rows with exact
ETags. The original recipient and key-protected debug routes are unchanged.
Existing biller data and invoice history are not changed by either link. If a
business detail or quote changes, request a fresh visual preview and confirm the
new reviewed quote before creating the actual invoice.

The operation ID, saved draft ID and reverse-millisecond invoice ID have separate meanings.
The operation checkpoint is conditionally stored in the new private `InvoiceIssueOperation`
table, keyed by biller and operation UUID. The first invoice checkpoint conditionally creates the
parent with a storage-only operation marker. An occupied invoice ID is never treated as a request
to edit it, including when another writer had the same clock millisecond. The allocator advances to another ID only after reading a different parent proven to occupy the candidate or a definitive pre-business-write admission refusal with no matching parent. An uncertain outcome is not reallocation authority. Invoice preparation,
audited content snapshots, item readiness and explicit no-notification behavior still use
`IssueFlow`; MCP does not create invoice rows independently. The
[issue-operation domain](../src/Niobium.Invoicing.Core/Drafts/InvoiceIssueOperationDomain.cs)
owns the conditional checkpoint transitions and bounded slot advancement. It never advances an unresolved matching or uncertain allocation. It confirms completion from an
acknowledged issue flow or an independently read ready invoice for that operation.

New issue operations preserve the submitted line order in stored rows,
invoice details, HTML and any later notification. Line IDs are opaque.
Version-2 issue operations use a fixed-width sequence for documents with ten
to 100 lines. Shorter documents keep their original line IDs. Existing version-1 issue operations keep their original line IDs
and retry behavior, including any older display order. Existing invoices,
fingerprints, history and previously frozen notifications are not rewritten.
Use a compatible publisher on rollback: older MCP issue code does not resume
version-2 operation records.

**Rollout boundary (28 December 2026 owner correction):** New MCP, HTTP and
queue invoices must use the original invoice-ID item partition in the restored
writer, with atomic ID admission before any conflicting invoice is created.
A definitive pre-write collision may use another bounded MCP allocation slot;
uncertain outcomes retain the original operation. The issue scope still
controls access and does not select a layout. Previously issued scoped invoices
keep their recorded layout and exact receipt/replay behavior; do not reset
a committed checkpoint. The legacy Portal reader retains its compatible
service-details route for existing scoped invoices. The new release contract
and rollback fence need independent protected TEST evidence before activation.
[Original layout](invoice-item-isolation.md).
