# Invoice calculation and corrections

Q28 #10 calls for this investigation after the first MCP release. Current
invoices use whole quantities, GST-exclusive integer cents, one biller tax rate
and midpoint-to-even rounding on invoice-level tax. Preparation stores the
calculated amounts, and replay compares the frozen invoice and line content.
This review uses Invoicing main at `6c197ce`.
[Owner decision](decisions-and-risks.md#q28-business-decision-follow-up) ·
[Current arithmetic](domain-and-data.md#money-tax-and-settlement) ·
[Preparation](../src/Niobium.Invoicing.Core/Domains/InvoicePreparation.cs)

## Market rules

**Australia.** GST Act section 9-90 rounds GST on one taxable supply to the
nearest cent, with an exact half-cent rounded up. For several taxable
supplies, one permitted method adds the unrounded amounts before applying
that rule to the total. The other permits calculation at the accounting
system's precision for each supply before summing and rounding the total.
[GST Act section 9-90](https://www.legislation.gov.au/C2004A00446/latest/text) ·
[ATO rounding guidance](https://www.ato.gov.au/businesses-and-organisations/gst-excise-and-indirect-taxes/gst/tax-invoices#ato-RoundingofGST)

**New Zealand.** The standard GST rate is 15%. Section 19O permits optional
rounding when taxable supply or supply correction information must show a tax
amount with a fractional cent. A fraction up to and including half a cent can
be disregarded. More than half a cent can be shown as one cent. A registered
person can round individual tax amounts relating to a supply or the total of
those amounts. The chosen approach must be consistent within the taxable
period. The linked consolidated Act is dated 30 June 2026.
[GST Act section 19O](https://www.legislation.govt.nz/act/public/1985/141/en/latest/sections/LMS849298/) ·
[IRD calculation guidance](https://www.ird.govt.nz/gst/filing-and-paying-gst-and-refunds/calculating-your-gst)

**Corrections.** In Australia, changing consideration or cancelling a supply
can trigger a GST adjustment. For an attributed supply, compare the corrected
and previously attributed GST. The ATO's adjustment-note ruling includes the
reason, issue date, price difference and GST adjustment. New Zealand supply
correction information, where required, identifies the original supply
information and records the seller, date and correction, including any change
to the amount of tax.
[Australian GST Act sections 19-10 and 19-40 to 19-55](https://www.legislation.gov.au/C2004A00446/latest/text) ·
[ATO adjustment-note ruling](https://www.ato.gov.au/law/view/document?DocID=GST%2FGSTR20132%2FNAT%2FATO%2F00001) ·
[NZ GST Act section 19N](https://www.legislation.govt.nz/act/public/1985/141/en/latest/sections/LMS849297/) ·
[IRD supply corrections](https://www.ird.govt.nz/gst/tax-invoices-for-gst/credit-and-debit-notes)

## Proposed calculation and adjustment version

1. Start with GST-exclusive standard-rate invoices and the existing zero-tax
   treatment. Select the version from the biller's verified jurisdiction and
   tax treatment. Pin the policy, rate and calculation inputs in the invoice
   snapshot. Use the same Core calculation in preview, preparation and issue.
   Existing requests and invoices keep their current calculation. Replay,
   rendering and history use the committed version and amounts.
2. Allow non-negative quantities exactly representable to three decimal
   places in the new contract. Keep unit prices in integer cents. Multiply
   price and quantity exactly, then round each extended price to cents with
   an exact half-cent up. Use those cents as the charged line amounts so the
   subtotal is the sum of the displayed amounts. Reject quantities outside
   the chosen precision and amounts outside the stored cents range before
   saving a draft or invoice. Store the exact scaled quantity and the
   extended cents.
3. In Australia, calculate unrounded GST on the taxable consideration,
   sum it across the taxable supplies and round once with an exact half-cent
   up. In New Zealand, start with the section 19O individual-amount approach
   and round exact half-cents down. Confirm that each taxable amount and
   its supply grouping match the biller's accounting treatment. Adopt the
   method at a taxable-period boundary when needed to keep the period consistent.
4. Give each adjustment its own operation identity, source invoice and
   committed before-and-after amounts. Record the biller, reason, actor and
   dates, and render the applicable market's correction document. A retry
   reuses that identity and result. Later adjustments use the latest
   committed corrected position and retain the original amounts. Legacy
   corrections use the original tax evidence and need review where the old
   rounding affects attribution. Payment receipts and reversals continue to
   represent cash movements. Define the credit-balance and refund treatment
   before enabling adjustments on settled invoices.

## Calculation examples and checks

| Case | Expected result for the proposed policy |
| --- | --- |
| AU taxable supply of AUD 0.05 at 10% | GST of AUD 0.01. The current midpoint-to-even helper yields AUD 0.00. |
| AU two taxable supplies of AUD 0.05 at 10% | The unrounded GST sums to AUD 0.01 for one invoice-total rounding. |
| NZ taxable amount of NZD 0.10 at 15% | A GST amount shown under section 19O rounds from NZD 0.015 to NZD 0.01. The current helper yields NZD 0.02. |
| Two individual NZ tax amounts on NZD 0.10 each at 15% | Each tax amount rounds to NZD 0.01 under the proposed individual method. If both amounts relate to one supply, applying section 19O to the total would give NZD 0.03 instead of NZD 0.02. |
| Quantity 0.125 at a unit price of 0.12 | The exact extended price is 0.015. Proposed price rounding displays 0.02, or two cents. |
| Quantity 0.1251 at a unit price of 0.12 | Reject the quantity because it cannot be represented exactly at three decimal places. |
| AU taxable price corrected from AUD 10.00 to AUD 8.00 | GST decreases from AUD 1.00 to AUD 0.80. The credit is AUD 2.20 including AUD 0.20 GST. |
| AU taxable price corrected from AUD 0.10 to AUD 0.05 | Under the proposed rule the GST is AUD 0.01 both times. The AUD 0.05 credit has a zero GST adjustment. |

An independent exact-decimal calculation reproduced the examples. The
Release Core suite passed all 316 cases against the current implementation.

Verify the approved policy against quantity precision and overflow,
preview-to-issue agreement, stored rendering, exact replay, sequential
corrections, authorization and concurrent commits. Before implementation,
confirm the AU and NZ methods and biller eligibility, the three-decimal
quantity contract and the settlement effect of an approved credit.
