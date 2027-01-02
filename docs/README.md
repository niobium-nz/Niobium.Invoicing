# Find the rule for a change

Start with [working instructions](../AGENTS.md). For a task description or file paths, run
`python3 scripts/doc_context.py --task "reverse a payment"` from the repository root.
The lookup returns the rule itself and all related checks. See [automatic context, decision ownership and enforcement](development/agent-guidance.md).

## Choose a task

<!-- tasks -->
| Task | Rule | Related decisions | First regression check |
| --- | --- | --- | --- |
| [Issue or retry a reviewed invoice](mcp-invoice-issuance.md#rule-issue) | `issue` | [Q28-12](decisions-and-risks.md#q28-12), [Q29](decisions-and-risks.md#q29) | [InvoiceMcpIssueStorageTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceMcpIssueStorageTests.cs) |
| [Grant or add MCP tools](mcp-workflow-authorization.md#rule-mcp) | `mcp` | [Q29](decisions-and-risks.md#q29) | [InvoiceMcpHttpTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceMcpHttpTests.cs) |
| [Preview or save an invoice draft](invoice-mcp.md#rule-drafts) | `drafts` | [Q29](decisions-and-risks.md#q29) | [InvoiceDraftStorageTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceDraftStorageTests.cs) |
| [Render a temporary MCP preview](mcp-invoice-issuance.md#rule-preview) | `preview` | [Q29](decisions-and-risks.md#q29) | [InvoiceVisualLinkStorageTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceVisualLinkStorageTests.cs) |
| [Query or change owned records](interfaces/owned-application-queries.md#rule-owned) | `owned` |  | [OwnedInvoicingQueryTests.cs](../src/Niobium.Invoicing.Integration.Tests/OwnedInvoicingQueryTests.cs) |
| [Register billers and bind groups](identity-business-binding.md#rule-identity) | `identity` | [Q02](decisions-and-risks.md#q02), [Q12](decisions-and-risks.md#q12), [R01](product.md#r01) | [BillerRegistrationTests.cs](../src/Niobium.Invoicing.Integration.Tests/BillerRegistrationTests.cs) |
| [Change OAuth login or refresh](authentication-and-mcp-oauth.md#rule-oauth) | `oauth` |  | [OAuthRefreshStorageTests.cs](../src/Niobium.Invoicing.Integration.Tests/OAuthRefreshStorageTests.cs) |
| [Display verification instructions](authentication-and-mcp-oauth.md#rule-verification-presentation) | `verification-presentation` |  | [InvoiceVerificationPresentationTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceVerificationPresentationTests.cs) |
| [Test the signed ChatGPT client](signed-chatgpt-client-test.md#rule-signed-client) | `signed-client` |  | [CimdWireStorageTests.cs](../src/Niobium.Invoicing.Integration.Tests/CimdWireStorageTests.cs) |
| [Apply invoice defaults and validation](billing-validation.md#rule-defaults) | `defaults` | [Q19](decisions-and-risks.md#q19), [Q20](decisions-and-risks.md#q20), [R04](product.md#r04) | [InvoiceReplayTests.cs](../src/Niobium.Invoicing.Core.Tests/Flows/InvoiceReplayTests.cs) |
| [Calculate money and tax](invoice-calculation-policy.md#rule-calculations) | `calculations` | [Q03](decisions-and-risks.md#q03), [Q09](decisions-and-risks.md#q09), [Q28-10](decisions-and-risks.md#q28-10), [R03](product.md#r03) | [ContractCalculationTests.cs](../src/Niobium.Invoicing.Core.Tests/ContractCalculationTests.cs) |
| [Select item storage and keys](invoice-item-isolation.md#rule-placement) | `placement` | [Q02](decisions-and-risks.md#q02), [Q16](decisions-and-risks.md#q16), [Q28-8](decisions-and-risks.md#q28-8) | [InvoiceItemPlacementPolicyTests.cs](../src/Niobium.Invoicing.Core.Tests/InvoiceItemPlacementPolicyTests.cs) |
| [Grant direct item reads](api-and-messaging.md#rule-grants) | `grants` | [Q05](decisions-and-risks.md#q05), [Q15](decisions-and-risks.md#q15) | [ResourceOwnershipTests.cs](../src/Niobium.Invoicing.Integration.Tests/ResourceOwnershipTests.cs) |
| [Prepare or replay a frozen invoice](invoice-recovery.md#rule-replay) | `replay` | [Q11](decisions-and-risks.md#q11), [Q21](decisions-and-risks.md#q21), [R08](product.md#r08) | [InvoiceReplayTests.cs](../src/Niobium.Invoicing.Core.Tests/Flows/InvoiceReplayTests.cs) |
| [Record or reverse a payment](invoice-payments.md#rule-payment) | `payment` | [Q28-3](decisions-and-risks.md#q28-3), [Q29](decisions-and-risks.md#q29), [R05](product.md#r05) | [InvoicePaymentDomainTests.cs](../src/Niobium.Invoicing.Core.Tests/Payments/InvoicePaymentDomainTests.cs) |
| [Cancel or reconcile an invoice](invoice-lifecycle.md#rule-cancellation) | `cancellation` | [Q28-3](decisions-and-risks.md#q28-3), [Q29](decisions-and-risks.md#q29), [R07](product.md#r07) | [InvoicePaymentDomainTests.cs](../src/Niobium.Invoicing.Core.Tests/Payments/InvoicePaymentDomainTests.cs) |
| [Commit history and soft deletes](invoice-history.md#rule-history) | `history` | [Q28-6](decisions-and-risks.md#q28-6), [R13](product.md#r13) | [InvoiceHistoryReaderStorageTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceHistoryReaderStorageTests.cs) |
| [Validate or replace recipient links](invoice-recipient-links.md#rule-links) | `links` | [Q17](decisions-and-risks.md#q17), [Q27](decisions-and-risks.md#q27), [Q28-11](decisions-and-risks.md#q28-11), [R14](product.md#r14) | [ManagedRecipientNotificationTests.cs](../src/Niobium.Invoicing.Core.Tests/Flows/ManagedRecipientNotificationTests.cs) |
| [Render HTML or debug an invoice](security.md#rule-rendering) | `rendering` | [Q18](decisions-and-risks.md#q18) | [HTMLFlowTests.cs](../src/Niobium.Invoicing.Core.Tests/Flows/HTMLFlowTests.cs) |
| [Handle notification receipts](invoice-lifecycle.md#rule-delivery) | `delivery` | [Q28-2](decisions-and-risks.md#q28-2), [Q28-4](decisions-and-risks.md#q28-4), [R10](product.md#r10) | [InvoiceNotificationDeliveryTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceNotificationDeliveryTests.cs) |
| [Integrate with Notification](architecture.md#rule-notification) | `notification` | [Q28-1](decisions-and-risks.md#q28-1), [Q28-5](decisions-and-risks.md#q28-5), [R09](product.md#r09) | [EmailFlowTests.cs](../src/Niobium.Invoicing.Core.Tests/Flows/EmailFlowTests.cs) |
| [Design a model or durable key](model-contracts.md#rule-models) | `models` |  | [InvoiceMixedVersionTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceMixedVersionTests.cs) |
| [Change a domain, flow or repository](domain-data-access.md#rule-domains) | `domains` |  | [StorageFlowTests.cs](../src/Niobium.Invoicing.Integration.Tests/StorageFlowTests.cs) |
| [Register modules or change logging](architecture.md#rule-composition) | `composition` |  | [ContainerCompositionTests.cs](../src/Niobium.Invoicing.Integration.Tests/ContainerCompositionTests.cs) |
| [Upgrade dependencies or the SDK](niobium-integration.md#rule-dependencies) | `dependencies` |  | [test_verify_published_contracts.py](../scripts/test_verify_published_contracts.py) |
| [Verify legacy writers](development/agent-guidance.md#rule-fixtures) | `fixtures` |  | [InvoiceMixedVersionTests.cs](../src/Niobium.Invoicing.Integration.Tests/InvoiceMixedVersionTests.cs) |
| [Choose tests and isolation](integration-tests.md#rule-testing) | `testing` | [Q14](decisions-and-risks.md#q14), [Q28-13](decisions-and-risks.md#q28-13) | [test_local_functions_smoke.py](../scripts/test_local_functions_smoke.py) |
| [Compose Azure resources and secrets](delivery-and-operations.md#rule-infrastructure) | `infrastructure` | [Q06](decisions-and-risks.md#q06) | [test_app_settings.py](../scripts/test_app_settings.py) |
| [Select environment inputs](environment-configuration.md#rule-settings) | `settings` |  | [test_environment_settings.py](../scripts/test_environment_settings.py) |
| [Verify production safely](environment-configuration.md#rule-production) | `production` | [Q23](decisions-and-risks.md#q23), [Q26](decisions-and-risks.md#q26) | [test_read_only_fixture.py](../scripts/test_read_only_fixture.py) |
| [Diagnose incidents and queue alerts](incident-diagnostics.md#rule-incidents) | `incidents` | [Q28-13](decisions-and-risks.md#q28-13) | [test_incident_alerts.py](../scripts/test_incident_alerts.py) |
| [Rehearse recovery in TEST](recovery-rehearsal-operations.md#rule-rehearsal) | `rehearsal` | [Q28-7](decisions-and-risks.md#q28-7) | [test_recovery_admission_resources.py](../scripts/test_recovery_admission_resources.py) |
| [Check release and wire compatibility](release-rollback.md#rule-release) | `release` |  | [ApplicationReleaseContractTests.cs](../src/Niobium.Invoicing.Integration.Tests/ApplicationReleaseContractTests.cs) |
| [Stage or activate a reviewed publisher](reviewed-release-activation.md#rule-activation) | `activation` |  | [reviewed-pipeline-activation.test.cjs](../scripts/reviewed-pipeline-activation.test.cjs) |
| [Verify trigger-only Identity acceptance](identity-trigger-only-v2.md#rule-identity-trigger-v2) | `identity-trigger-v2` |  | [test_identity_trigger_v2.py](../scripts/test_identity_trigger_v2.py) |
| [Verify active TEST deployment](reviewed-test-promotion.md#rule-promotion) | `promotion` |  | [test-promotion.test.cjs](../scripts/test-promotion.test.cjs) |
| [Hand off an independent PR review](pr-approval-handoff.md#rule-review) | `review` | [Q24](decisions-and-risks.md#q24), [Q25](decisions-and-risks.md#q25), [R12](product.md#r12) | [delivery-policy.test.cjs](../scripts/delivery-policy.test.cjs) |
| [Maintain guidance and navigation](development/agent-guidance.md#rule-documentation) | `documentation` |  | [test_documentation.py](../scripts/test_documentation.py) |
<!-- /tasks -->

## Browse by responsibility

| Area | Current guides |
| --- | --- |
| Product | [Requirements and scope](product.md) · [Biller and billee terminology](biller-billee-terminology.md) · [Decisions, supersessions and open questions](decisions-and-risks.md) |
| Architecture | [Flows and composition](architecture.md) · [Models and keys](model-contracts.md) · [Domains and repositories](domain-data-access.md) · [Package provenance](niobium-integration.md) · [Security](security.md) |
| Invoicing | [Fields and units](domain-and-data.md) · [Validation and defaults](billing-validation.md) · [Calculation policy and proposals](invoice-calculation-policy.md) · [Preparation and replay](invoice-recovery.md) · [Storage layouts](invoice-item-isolation.md) |
| Lifecycle | [Cancellation and delivery](invoice-lifecycle.md) · [Payments and reversals](invoice-payments.md) · [Committed history](invoice-history.md) · [Recipient links](invoice-recipient-links.md) |
| HTTP and messaging | [Contracts and side effects](api-and-messaging.md) · [Compiled inventory](interfaces/release-contracts.md) · [Application queries](interfaces/owned-application-queries.md) · [Billee commands](interfaces/owned-billee-commands.md) · [Queue metrics](queue-observability.md) |
| Identity | [Application and biller binding](identity-business-binding.md) · [Profile environments](identity-profile-environments.md) · [MCP OAuth](authentication-and-mcp-oauth.md) · [Client setup](authentication-rollout.md) |
| MCP | [Client guide](invoice-mcp.md) · [Permissions](mcp-workflow-authorization.md) · [Reviewed issuance and visual links](mcp-invoice-issuance.md) |
| Development | [Local setup](configuration-and-development.md) · [Test recipes](testing-and-conventions.md) · [Integration tests](integration-tests.md) · [Portal acceptance](operations/portal-live-acceptance.md) · [Contracts consumer guide](../src/Niobium.Invoicing.Contracts/README.md) |
| Release | [Delivery and infrastructure](delivery-and-operations.md) · [Environment inputs](environment-configuration.md) · [PR review](pr-approval-handoff.md) · [TEST promotion](reviewed-test-promotion.md) · [Reviewed activation](reviewed-release-activation.md) · [Rollback](release-rollback.md) |
| Incidents | [Aggregate diagnostics](incident-diagnostics.md) · [Single-invoice investigation](operations/invoice-incident-page.md) · [Recovery rehearsal](recovery-rehearsal-operations.md) |

## Plans and experiments

These have narrower scope than active production rules. Check the implementation and exact environment before proceeding.

- [Direct storage retirement plan](direct-storage-retirement.md)
- [Signed ChatGPT client prototype for TEST](signed-chatgpt-client-test.md)
- [Proposed retention review](decisions-and-risks.md#proposed-retention-review)

## Evidence and historical records

[Implementation status](implementation-progress.md) separates source capabilities from dated evidence.
Use the [historical ledger](evidence/implementation-progress.md), [hosted receipts](operations/verified-hosted-receipts-2026-12-26.md),
[Identity checkpoint](shared-identity-adoption-wip.md), [original research plan](invoicing-plan.md),
[discovery coverage](discovery/coverage.md) and [original validation](discovery/validation.md) for provenance only.
The earlier B05 key-migration proposal is superseded by the [28 December original-layout owner decision](invoice-item-isolation.md#rule-placement).

Pinned compatibility controls have their own guides for the [legacy writer](../src/Niobium.Invoicing.Integration.Tests/Legacy/README.md),
[lifecycle V1](../src/Niobium.Invoicing.Integration.Tests/LegacyLifecycleV1/README.md)
and [lifecycle V2](../src/Niobium.Invoicing.Integration.Tests/LegacyLifecycleV2/README.md).
Old application paths redirect to the current guides for [queries](operations/owned-application-queries.md)
and [commands](operations/owned-billee-commands-wip.md).

## Baseline and evidence language

Original discovery used `f403f50aa6358e9c56dd5561d9f6073d7a73a1eb` on 29 October 2026.
Inspect your current revision independently. **Owner-confirmed** records intent.
**Observed** describes inspected source. **Verified** requires a specific check, environment and revision.
**Proposed** describes future work. **Inferred** and **unknown** claims need more evidence.

- [Identity trigger-only acceptance v2 (local source)](identity-trigger-only-v2.md)
