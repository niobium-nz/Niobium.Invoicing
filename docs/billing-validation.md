# Billing validation and display defaults

<a id="rule-defaults"></a>

<!-- rule:defaults -->
Q03/Q19/Q20 apply to HTTP and queue issuance. Trim `Particulars`, `Reference` and `PaymentInstructions`. A null override inherits the original snapshot default. Empty or whitespace clears it. Preserve `DueBy` on replay, including undated frozen legacy invoices. New invoices default to seven days. Reject dates before issue. Zero settlement is currency-neutral. Nonzero settlement must match the invoice currency. Allow manual overpayment.
<!-- /rule -->

B03 is enforced in Core for both HTTP and private Service Bus issuance. Validation
runs before invoice or item writes. Invalid billing inputs return 400. A disabled
billee cannot be used for a new invoice and results in a conflict (409).
The queue path propagates the error to Functions redelivery/dead-letter handling.
No recipient notification is queued after validation or persistence failure.

- Tenant, biller and billee IDs must be nonempty. Returned profile identities and
  embedded or retrieved billee ownership must agree with the request.
- Stage one accepts NZD/AUD, with matching biller, billee, invoice and line
  currencies. Provided postal country codes must be NZ/AU; addresses remain
  optional. No country-specific tax rate or cross-border tax rule is inferred.
- The item collection and entries must be nonnull, item subjects cannot be null,
  item IDs must be unique, and every parent ID must match the requested invoice.
  Recalculate caller-supplied totals. Preserve the [committed line layout](invoice-item-isolation.md).
- Invoice IDs must be positive and decode to a supported date. InvoiceCycle must be defined and a
  supplied billing-period end cannot precede its start.
- Without an override, use the invoice due date, falling back to issue time plus
  seven days if missing. [Preparation](../src/Niobium.Invoicing.Core/Domains/InvoicePreparation.cs)
  preserves a missing date on exact replay of an already frozen legacy invoice.
- A supplied `ChangeReason` must be nonblank and at most 500 characters.
- Line multiplication, subtotal/tax/grand-total and outstanding-balance arithmetic
  must fit integer cents. The contract line/grand-total helpers now throw on
  overflow. Core translates arithmetic overflow into BadRequest.
- The omitted zero-USD settlement remains valid under Q19. Once a ledger exists,
  preserve the [opening settlement and currency](invoice-payments.md).

Negative amounts, zero/negative integer quantities and midpoint-to-even tax
rounding retain their prior behavior. U01 credit, quantity and rounding policy is
still undecided; validation does not claim to settle those rules.

[InvoiceDomain.ApplyPreparedCommercialContent](../src/Niobium.Invoicing.Core/Domains/InvoicePreparation.cs)
uses captured defaults when edits omit display overrides, even if the current
profile has changed. The 12-character limit on generated Particulars and Reference
does not truncate explicit overrides. Template selection remains deferred.
Encode HTML at rendering and leave notification parameters unencoded for the
downstream renderer.

Tests: `InvoiceValidationTests` exercises failure before persistence, both billee
input paths, overflow, currency-neutral zero, unchanged rounding/quantity behavior,
and display values through persisted invoice rendering. `UpsertFlowTests` covers
normal persistence, replacement, lookup failures, cancellation forwarding, totals
and overpayment. [InvoiceReplayTests](../src/Niobium.Invoicing.Core.Tests/Flows/InvoiceReplayTests.cs)
covers edits after a live profile change. See [testing](testing-and-conventions.md)
for validation commands.
