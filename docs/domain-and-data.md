# Domain and data model

Use this guide for invoice fields and storage relationships. Before editing,
check the relevant [billing defaults](billing-validation.md), [item layout](invoice-item-isolation.md),
[lifecycle](invoice-lifecycle.md), [manual payments](invoice-payments.md),
[committed history](invoice-history.md) and [recipient links](invoice-recipient-links.md).
The invoice domain owns business decisions and conditional commits. Each
[model](model-contracts.md) owns its keys and serialized representation.

## Money, tax and settlement

Observed arithmetic is in [Contracts.InvoiceExtensions](../src/Niobium.Invoicing.Contracts/InvoiceExtensions.cs) and [InvoiceDomain.UpdateAsync](../src/Niobium.Invoicing.Core/Domains/InvoicePreparation.cs):

```text
line cents = UnitPriceCents * Quantity
subtotal cents = sum(line cents)
tax cents = Round(subtotal cents * TaxRatePercentile / 10000, 0)
grand total cents = subtotal cents + tax cents
live settlement cents = committed payment balance if present, otherwise SettledCents
displayed due cents = max(grand total cents - live settlement cents, 0)
```

`long` amounts represent cents; `int` quantities are whole units. Tax rate `1500` means 15%, not 1500% or 0.15%. `Math.Round` uses midpoint-to-even unless specified otherwise. Decimal display helpers round to two decimals; stored totals are recalculated on update. The helpers may enumerate input more than once, so callers need repeatable item sequences. Core now validates ownership, currency consistency, date ordering and checked arithmetic before persistence; see [billing validation](billing-validation.md). Quantity signs and credit policy remain unchanged. A stored line total is overwritten during update; rendering uses stored values.

**Q09 clarification:** tax-inclusive means the final HTML grand total includes tax. It does not mean tax must be backed out of `UnitPriceCents`. For a synthetic line of 10,000 cents, quantity 1 and rate 1500, current subtotal is 10,000, tax 1,500 and final total 11,500 cents. This is consistent with that clarification. Biller-level 0% represents exemption in this product, not a universal statement about legal tax classifications.

The issuance request's `Settled` field records an amount without creating a payment transaction. Zero is currency-neutral. Nonzero settlement requires matching currency. Manual bank-transfer overpayment is allowed (Q03). The displayed amount due stops at zero. Automated collection remains deferred. The [U01 proposal](invoice-calculation-policy.md) for new rounding, fractional quantities and credits remains undecided.

For an invoice with a committed payment position, live HTML and the balance API
use that position's settlement instead of the frozen `SettledCents` column.
The original column becomes the observed opening amount and cannot be changed by
an ordinary edit while the ledger exists. New receipts/reversals retain their
operation, actor and evidence in immutable records. Only the invoice's conditional
reference makes a posting and index root committed; scanning receipt rows would
also expose abandoned candidates and must not determine a balance.

## Identifiers, tables and mapping

Evidence: [Invoice](../src/Niobium.Invoicing.Contracts/Invoice.cs), [InvoiceItem](../src/Niobium.Invoicing.Contracts/InvoiceItem.cs), [Billee](../src/Niobium.Invoicing.Contracts/Billee.cs), and matched `EntityMappingHelper` / `DBEntityHelper` / `CloudTableRepository` in [Niobium integration](niobium-integration.md).

| Type / default table | Partition key | Row key | Access patterns |
| --- | --- | --- | --- |
| Invoice | `Invoice.BuildPartitionKey(biller)`: standard GUID string | `Created` mapped to reverse Unix milliseconds, padded to at least 12 characters; `BuildRowKey(id)` | Retrieve one biller+invoice; direct biller-partition query |
| InvoiceItem (original, called legacy by the current software) | Reverse invoice timestamp without biller or group | Decimal `ID` | Query only when the invoice selects original storage |
| [BillerInvoiceItem](../src/Niobium.Invoicing.Core/Items/BillerInvoiceItem.cs) | `InvoiceIdentity` combines the biller GUID, underscore and invoice row key | Decimal `ID` | Read or replace the selected biller-scoped partition |
| Billee | `Biller.ToKey()` | `ID.ToKey()` | Retrieve billee within biller; direct personalized CRUD |
| Billable | No key attributes or PartitionKey property declared | No key attribute or RowKey property declared | Direct resource entitlement exists; no app catalog flow or complete mapped schema established |
| Biller | External IProfile PartitionKey = group = registered App ID | External IProfile RowKey = [biller](identity-business-binding.md), a user or trusted website | Retrieved via profile HTTP service, not a local Biller repository |
| Role / Entitlement | Framework-managed schema | Framework-managed schema | Access-token role and entitlement lookup; lifecycle/administration external |

Default keys use hyphenated GUID strings. Framework legacy GUID formatting can differ, but this app does not enable it. Reverse invoice IDs use `anchorUnixMilliseconds - createdUnixMilliseconds`, with anchor **2100-01-01 UTC** in the matched default; a framework legacy option uses 2050. The app does not enable that option. `Invoice.ParseID` encodes/decodes; `GetFullID` is `invoiceID@biller`. Owner shorthand “timestamp ID” must not be substituted for this wire encoding. `InvoiceItem.BuildNew` uses ordinary Unix milliseconds for the line ID; its public `BuildRowKey` takes `int` even though ID is `long`.

Q02 establishes that global invoice-ID uniqueness is not guaranteed. Exactly one group per biller (Q12) does not add biller identity to item keys. Q16 originally accepted this risk. The 28 December 2026 owner clarification requires original keys and atomic rejection of a conflicting new invoice before invoice/history/item writes, not a new line layout. See [original-key restoration](invoice-item-isolation.md); prior scoped checkpoints remain historical compatibility. Do not invent relational foreign keys or transactions. Item inputs are not rewritten to the request invoice key by `UpsertFlow`. Validation rejects mismatched line parents.

Mapping uses public properties, with `EntityKey` renaming the partition/row/timestamp/ETag properties. Keys are strings in storage; non-key scalar properties retain Azure-supported scalar types (such as GUID, integer, string and DateTimeOffset). Null properties are not stored as ordinary null-valued table columns. Timestamp is service metadata and is skipped on writes. ETag is separate SDK metadata. Ordinary JSON ignores table-key attributes: it uses model property names rather than renaming `Biller` to `partitionKey`.

[Infrastructure](../infra/main.bicepparam) declares the application tables. The repository obtains clients for existing table names. Adding a nullable property is still a compatibility change for serializers, existing entities and direct table clients. There is no automatic backfill/version migration mechanism.

## Persistence and concurrency

`UpsertFlow.RunAsync` loads the existing aggregate and preserves its snapshots. A conditional preparation claim precedes item replacement; read-back verification precedes readiness; content and token are frozen before enqueue. Exact replays avoid business writes and may republish the same notification. See [preparation and recovery](invoice-recovery.md) for states, failure handling, compatibility and limitations.

The 4.0.60 adapter used at discovery lost ETags on write results. If a returned version is missing, the domain reloads and verifies persisted content before continuing. Local Azurite tests establish stale-ETag rejection and real adapter behavior. These checks do not establish live Azure deployment behavior or atomicity across tables and messaging.

The table adapter groups transactions by partition and at most 100 operations, executing batches sequentially. Separate groups can partially complete. Invoicing cannot assume atomic publication or take over an uncertain writer. Notification owns the [downstream inbox and retries](invoice-recovery.md#accepted-downstream-recovery-requirements).

## Lifecycle, dates and presentation

`Invoice.BuildNew` snapshots biller contact/address/tax data and billee identity/address/email/currency/culture/timezone. It creates particulars/reference and sets `DueBy = UtcNow + 7 days`. Update preserves the default due date when no override is supplied and rejects dates before issue. Terms, billing period, totals and settlement are applied. Particulars, Reference and PaymentInstructions accept trimmed overrides; null inherits defaults and an empty string clears the value. Replays preserve the stored snapshots and original defaults (Q11/Q20).

The legacy `Invoice.Delivered` field records enqueue acknowledgement. Authenticated Delivered status requires verified recipient mail-server acceptance. [Delivery receipts and cancellation](invoice-lifecycle.md), [payment records](invoice-payments.md) and [committed history](invoice-history.md) have separate evidence. A refund or reversal preserves prior payment history and cannot restore cancellation eligibility.

Q28 replaces five-year retention with ten years and requires committed material-change versions with invoice/line snapshots, actor, reason and timestamps for edits, freeze, cancellation and settlement changes. Soft deletion hides ordinary use while retaining history. Invoice/history share a deadline; validate the candidate financial-year clock and hold/privacy handling for AU/NZ before any automatic purge. No version store, expiry, migration or backup mechanism is inferred from table storage.

`InvoiceCycle` values are `Once=0`, `Daily=1`, `Monthly=2`, **`Anually=3`** (existing spelling), `Range=4`. They only choose date presentation: none, start day, start month, start year or start/end range. They do not schedule recurring invoices. Range needs both endpoints; missing inputs omit the billing-period label. DueBy null omits its label.

`TimeZoneInfoHelper` converts IANA IDs to Windows IDs then resolves system timezone data. Missing/invalid zones fail; culture/country/currency parsing can also fail during rendering. The template has English labels and external CSS/font dependencies, so localized dates/currencies do not imply a fully translated invoice. InvariantGlobalization is declared in class libraries but was not enabled in the inspected Server/test runtime configs.

[InvoiceTemplate.html](../src/Niobium.Invoicing.Core/InvoiceTemplate.html) is the embedded resource actually selected; saved `Template` is not used. `BuildTemplateParameters` creates upper snake-case strings, blank strings for optional text and special keys including INVOICE_ID, BILL_DATE, BILLING_PERIOD, SUBTOTAL, TAX_AMOUNT, TAX_RATE, TAX_KIND, GRAND_TOTAL, SETTLED, DUE and DUE_BY. Notification adds INVOICE_URL and INVOICE_ITEM arrays. The renderer extracts the marked invoice-item block, renders each line and replaces that block. No general-purpose localization or template-selection engine is present.

`HtmlTemplate.Render` encodes values once at HTML output and does not expand placeholders contained in supplied text. The HTML path prepares logo and contact URLs separately. Shared notification parameter values remain unencoded. Text fields containing stored markup are displayed as literal text. Public rendering requires either a matching saved legacy token or the current
[managed credential](invoice-recipient-links.md#managed-link-validation). A managed
invoice stores the digest and lifecycle metadata. The public reader never
regenerates a saved token from totals or line data. See [security](security.md#invoice-link-compatibility).

HTML and newly frozen emails format line and invoice amounts directly from stored
integer cents using the currency's existing display convention.

## Field catalog

This is a selected catalog of the issuance models. `required` identifies a C#
modifier and `?` a nullable field. Review the current
[Contracts sources](../src/Niobium.Invoicing.Contracts) and [wire behavior](api-and-messaging.md)
for complete shapes. JSON and Table mappings differ. For example, the
`JsonIgnore` attribute keeps lifecycle checkpoints, directory metadata and
command event metadata out of ordinary JSON. It does not exclude Table columns.

### Biller

Source: [Biller.cs](../src/Niobium.Invoicing.Contracts/Biller.cs).

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `PartitionKey` | `Guid` | Management-group identifier exposed by IProfile.GetTenant; profile storage is external. |
| `RowKey` | `Guid` | Billing Profile ID exposed by IProfile.GetUser. Interactive users use their User ID. A trusted website may use a dedicated GUID. Copied to Invoice.Biller. |
| `Timestamp` | `DateTimeOffset?` | Optional upstream profile modification timestamp. |
| `ETag` | `string?` | Optional upstream profile concurrency metadata. |
| `AddressLine1` | `string?` | First postal-address line. |
| `AddressLine2` | `string?` | Optional second postal-address line. |
| `Suburb` | `string?` | Optional postal suburb or locality. |
| `BusinessID` | `string?` | Optional business identifier copied into invoices. |
| `BusinessName` | `string` required | Business display name copied into the issued invoice snapshot. |
| `City` | `string?` | Optional postal city. |
| `State` | `string?` | Optional postal state or region. |
| `Country` | `string?` | Optional country code; invoice rendering parses it to a country name. |
| `Email` | `string?` | Biller contact email copied to the invoice, not the notification destination. |
| `Logo` | `string?` | Optional logo reference copied into the invoice template parameters. |
| `PaymentInstructions` | `string?` | BuildNew captures the default. A null override inherits the snapshot, while an explicit blank clears the text. |
| `ContactName` | `string?` | Biller contact person copied into the invoice. |
| `Phone` | `string?` | Biller contact telephone copied into the invoice. |
| `TaxID` | `string?` | Tax registration identifier copied into the invoice; no jurisdictional validation is implemented. |
| `TaxRatePercentile` | `int` | Tax rate in hundredths of one percent: 1500 means 15%; copied to invoices. Zero represents exemption in the product. |
| `TaxKind` | `int?` | Optional numeric Niobium.Finance.TaxKind value used as a display label. |
| `Zipcode` | `string?` | Optional postal code. |
| `Template` | `string?` | Optional template reference copied to invoices; current HTML rendering uses the embedded resource instead. |
| `TimeZone` | `string` required | Biller timezone profile value; BuildNew currently selects the billee timezone for the invoice. |
| `Currency` | `string` required | Biller currency profile value; BuildNew currently selects the billee currency for totals. |
| `Culture` | `string` required | Biller culture profile value; BuildNew currently selects the billee culture for the invoice. |

### Billee

Source: [Billee.cs](../src/Niobium.Invoicing.Contracts/Billee.cs).

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `Biller` | `Guid` | Owning biller identifier, mapped to the table partition key. |
| `ID` | `Guid` | Billee identifier within the biller partition, mapped to the row key. |
| `Timestamp` | `DateTimeOffset?` | Storage modification timestamp, distinct from Created. |
| `ETag` | `string?` | Optional storage ETag for precondition-aware repository operations. |
| `Created` | `DateTimeOffset?` | Optional creation time, populated by the framework on create when absent. |
| `DisabledAt`, `DisableRequestVersion` | `DateTimeOffset?`, `string?` | Directory disablement and conditional retry evidence. Preserve the separate durable marker. |
| `CreationFingerprint`, `DirectoryActor` | `string?`, `Guid?` | Initial create fingerprint and latest verified directory actor. |
| `AddressLine1` | `string?` | First postal-address line. |
| `AddressLine2` | `string?` | Optional second postal-address line. |
| `Suburb` | `string?` | Optional postal suburb or locality. |
| `BusinessID` | `string?` | Optional business identifier copied into invoices. |
| `Name` | `string` required | Billee display name copied to new invoices and notification destination display name. |
| `City` | `string?` | Optional postal city. |
| `State` | `string?` | Optional postal state or region. |
| `Country` | `string?` | Optional country code; invoice rendering parses it to a country name. |
| `Email` | `string?` | Optional invoice recipient address; blank causes EmailFlow to skip enqueueing. |
| `InstantMessaging` | `string?` | Optional billee messaging contact; unused by current invoice flows. |
| `Phone` | `string?` | Optional billee telephone contact; not copied into invoice biller contact fields. |
| `Zipcode` | `string?` | Optional postal code. |
| `Culture` | `string` required | Culture name used for invoice date formatting, for example en-NZ. |
| `Currency` | `string` required | Currency code copied to all invoice total-currency fields; Core requires matching supported biller/item currencies. |
| `TimeZone` | `string` required | IANA timezone used for invoice dates, for example Pacific/Auckland. |

### Billable

Source: [Billable.cs](../src/Niobium.Invoicing.Contracts/Billable.cs).

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `Biller` | `Guid` | Biller identity associated with this catalog entry; this type has no explicit table-key mapping. |
| `ID` | `Guid` | Catalog-entry identifier; this type has no explicit row-key mapping. |
| `Timestamp` | `DateTimeOffset?` | Optional storage modification time supplied by infrastructure. |
| `Created` | `DateTimeOffset?` | Optional creation time; the framework fills it on create for ITrackable entities when absent. |
| `ETag` | `string?` | Optional storage concurrency metadata; not a business version number. |
| `Subject` | `string?` | Optional reusable line subject; no catalog-to-invoice lookup is implemented here. |
| `Description` | `string?` | Optional reusable line description. |

### Invoice

Source: [Invoice.cs](../src/Niobium.Invoicing.Contracts/Invoice.cs).

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `Biller` | `Guid` required | Issuing business identifier and table partition key. |
| `Created` | `DateTimeOffset` required | Issue instant encoded in the consumer-supplied reverse-millisecond invoice ID; mapped to the row key. |
| `Timestamp` | `DateTimeOffset?` | Storage modification timestamp, distinct from issue time. |
| `ETag` | `string?` | Optional storage ETag; force-save does not use it as an update precondition. |
| `Tenant` | `Guid` required | Invoicing management-group identifier copied from the biller profile; not part of the table key. |
| `BillerLogo` | `string?` | Biller logo reference captured when the invoice is built. |
| `BillerName` | `string` required | Biller business display name captured when the invoice is built. |
| `BillerAddressLine1` | `string?` | Biller first address line snapshot copied when the invoice is built. |
| `BillerAddressLine2` | `string?` | Biller second address line snapshot copied when the invoice is built. |
| `BillerAddressSuburb` | `string?` | Biller suburb/locality snapshot copied when the invoice is built. |
| `BillerAddressCity` | `string?` | Biller city snapshot copied when the invoice is built. |
| `BillerAddressState` | `string?` | Biller state/region snapshot copied when the invoice is built. |
| `BillerAddressCountry` | `string?` | Biller country code snapshot copied when the invoice is built. |
| `BillerAddressZipcode` | `string?` | Biller postal code snapshot copied when the invoice is built. |
| `BillerBusinessID` | `string?` | Optional biller business identifier snapshot. |
| `BillerTaxID` | `string?` | Optional biller tax registration identifier snapshot. |
| `Billee` | `Guid` required | Billee identifier captured from the billee; no storage foreign key enforces this relationship. |
| `BilleeName` | `string` required | Billee display name snapshot used in the invoice and notification. |
| `BilleeAddressLine1` | `string?` | Billee first address line snapshot copied when the invoice is built. |
| `BilleeAddressLine2` | `string?` | Billee second address line snapshot copied when the invoice is built. |
| `BilleeAddressSuburb` | `string?` | Billee suburb/locality snapshot copied when the invoice is built. |
| `BilleeAddressCity` | `string?` | Billee city snapshot copied when the invoice is built. |
| `BilleeAddressState` | `string?` | Billee state/region snapshot copied when the invoice is built. |
| `BilleeAddressCountry` | `string?` | Billee country code snapshot copied when the invoice is built. |
| `BilleeAddressZipcode` | `string?` | Billee postal code snapshot copied when the invoice is built. |
| `BilleeBusinessID` | `string?` | Optional billee business identifier snapshot. |
| `Particulars` | `string?` | Payment particulars generated from the billee name, uppercased with LIMITED/spaces removed and truncated to 12 characters; a nonnull request overrides this default. |
| `Reference` | `string?` | Payment reference derived from the invoice ID, retaining its last 12 characters; a nonnull request overrides this default. |
| `InvoiceCycle` | `int` | Numeric InvoiceCycle used only for billing-period presentation; it does not schedule recurring invoices. |
| `BillingPeriodStartDay` | `DateTimeOffset?` | Optional start instant used for daily, monthly, annual or range presentation. |
| `BillingPeriodEndDay` | `DateTimeOffset?` | Optional end instant used only for custom-range presentation. |
| `SubtotalCurrency` | `string` required | Currency code for displaying the subtotal, initially copied from the billee. |
| `SubtotalCents` | `long` | Stored sum of unit-price cents multiplied by integer quantities, before invoice-level tax. |
| `TaxCurrency` | `string` required | Currency code for displaying tax, initially copied from the billee. |
| `TaxCents` | `long` | Stored invoice-level tax rounded to whole cents using midpoint-to-even. |
| `TaxRatePercentile` | `int` | Biller tax rate in hundredths of one percent; 1500 means 15%. |
| `TaxKind` | `int?` | Optional numeric Niobium.Finance.TaxKind used as a display label. |
| `GrandTotalCurrency` | `string` required | Currency code for the grand total, settlement and due display, initially copied from the billee. |
| `GrandTotalCents` | `long` | Stored subtotal plus tax in cents; the displayed final total includes tax. |
| `DueBy` | `DateTimeOffset?` | Optional due instant in the current contract. BuildNew defaults to UTC now plus seven days; Core preserves it for a null override and rejects dates before issue. |
| `ContactName` | `string?` | Biller contact person snapshot. |
| `ContactPhoneNumber` | `string?` | Biller contact telephone snapshot. |
| `ContactEmailAddress` | `string?` | Biller contact email snapshot, not the notification destination. |
| `Terms` | `string?` | Optional request terms, trimmed during update. |
| `PaymentInstructions` | `string?` | Optional payment text; a nonnull trimmed request overrides the profile default; empty clears it and null inherits it. |
| `TimeZone` | `string` required | Billee IANA timezone captured for invoice date presentation. |
| `Culture` | `string` required | Billee culture name captured for invoice date presentation. |
| `RecipientEmail` | `string?` | Captured billee email address; a blank value skips notification enqueueing. |
| `SettledCents` | `long` | Reported amount already settled in cents; nonzero settlement must use the invoice currency; zero is currency-neutral and overpayment remains allowed. |
| `Delivered` | `DateTimeOffset?` | UTC time recorded after notification enqueueing succeeds and this invoice is saved; not recipient-delivery confirmation. |
| `Token` | `string?` | Legacy bearer token, reused on resend. Absent for a [managed link](invoice-recipient-links.md#managed-link-validation), whose digest, dates, generation and revocation live in lifecycle state. |
| `Template` | `string?` | Saved profile selector. The renderer uses the embedded template. |
| `IssuanceState`, `LifecycleData` | `string?` | [Checkpoint and lifecycle codec](invoice-lifecycle.md#representation-and-compatibility), including the item layout and references to committed history and payments. |
| `IssuanceFingerprint`, `IssuanceOperation`, `IssuanceNotificationEndpoint` | `string?` | [Preparation and freeze](invoice-recovery.md#preparation-and-freeze) evidence. |
| `IssuanceDefaultParticulars`, `IssuanceDefaultReference`, `IssuanceDefaultPaymentInstructions` | `string?` | Captured defaults for later edits. |
| `McpIssueOperation` | `string?` | Durable identity of the reviewed MCP operation that created the invoice. |

### InvoiceItem

Source: [InvoiceItem.cs](../src/Niobium.Invoicing.Contracts/InvoiceItem.cs).

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `Invoice` | `DateTimeOffset` required | Parent issue instant. Only the legacy layout uses its reverse timestamp alone as a partition key. |
| `ID` | `long` required | Line identifier mapped to the row key; BuildNew uses current ordinary Unix milliseconds. |
| `UpdatedAt` | `DateTimeOffset?` | Storage modification timestamp for the line. |
| `ETag` | `string?` | Optional storage ETag for precondition-aware operations. |
| `Subject` | `string` required | Line subject shown in invoice and notification templates. |
| `Description` | `string?` | Optional line description. |
| `UnitPriceCurrency` | `string` required | Currency code for unit-price display; Core requires a supported currency matching the invoice. |
| `UnitPriceCents` | `long` | Unit price in cents used by line arithmetic before invoice-level tax. |
| `Quantity` | `int` | Integer number of units; BuildNew sets one, with no range validator here. |
| `LineTotalCurrency` | `string` required | Currency code for stored line-total display; BuildNew copies the supplied currency; Core requires it to match the invoice. |
| `LineTotalCents` | `long` | Stored unit-price cents times quantity, recalculated by InvoiceDomain.UpdateAsync. |

### IssueInvoiceRequest

Source: [IssueInvoiceRequest.cs](../src/Niobium.Invoicing.Contracts/IssueInvoiceRequest.cs).

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `ChangeReason` | `string?` | Optional reason for a material change, nonblank and at most 500 characters when supplied. |
| `InvoiceID` | `long` | Positive reverse Unix millisecond identifier. HTTP issuance checks a 30-minute upper age limit. |
| `Tenant` | `Guid` required | Invoicing management group; HTTP issuance requires equality with the GroupSid claim. |
| `BillerID` | `Guid` required | Issuing business; HTTP issuance requires equality with the Sid claim. |
| `BilleeID` | `Guid` required | Billee row identifier used when no embedded billee is supplied. |
| `Particulars` | `string?` | Optional requested payment particulars; nonnull trimmed values override the generated default; empty clears it. |
| `Reference` | `string?` | Optional requested payment reference; nonnull trimmed values override the generated default; empty clears it. |
| `InvoiceCycle` | `int` | Numeric InvoiceCycle used for billing-period display, not scheduling. |
| `BillingPeriodStartDay` | `DateTimeOffset?` | Optional billing-period start instant copied to the invoice. |
| `BillingPeriodEndDay` | `DateTimeOffset?` | Optional custom-range end instant copied to the invoice. |
| `DueBy` | `DateTimeOffset?` | Requested due instant; null preserves the default; a supplied date must not precede issue. |
| `Terms` | `string?` | Optional invoice terms trimmed on update. |
| `PaymentInstructions` | `string?` | Optional payment instructions trimmed on update; null inherits the biller default; empty clears it. |
| `InvoiceItems` | `List<InvoiceItem>` required | Supplied replacement line collection; the flow does not rewrite each item parent key. |
| `Settled` | `Amount` | Reported settlement amount, default Amount.Zero; nonzero amounts must match invoice currency; zero is currency-neutral. |
| `NotifyBillee` | `bool` | Whether IssueFlow should enqueue notification after persistence; the HTTP endpoint always resets this to false. |

### IssueInvoiceCommand

Source: [IssueInvoiceCommand.cs](../src/Niobium.Invoicing.Contracts/IssueInvoiceCommand.cs). Inherits all IssueInvoiceRequest fields; its Billee is an embedded snapshot, not persisted as a billee by UpsertFlow.

| Field | C# type / modifier | Meaning and behavior |
| --- | --- | --- |
| `ID` | `string` | Domain-event identifier, default a new GUID string; separate from InvoiceID and not used as an invoice replay guard. |
| `Occurried` | `DateTimeOffset` | Domain-event occurrence time, excluded from JSON; retains default unless assigned. |
| `Source` | `DomainEventAudience` | Internal source audience set by the constructor and excluded from JSON. |
| `Target` | `DomainEventAudience` | Internal target audience set by the constructor and excluded from JSON. |
| `Billee` | `Billee` required | Trusted queue snapshot. Sanitize fills only a missing BilleeID. Core rejects conflicting identifiers. |
