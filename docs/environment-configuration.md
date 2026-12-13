# GitHub environment configuration

This is the fixture-setting reference for agents, DevOps and developer onboarding. The owner reconfirmed the existing test biller and approved recipient on 2026-11-06 (Pacific/Auckland). Reuse these configured identities in Invoicing-owned tests. Notification is an independent shared service; its own tests must not require these invoice fixtures. Values, recipient addresses and tokens must remain outside source, logs and review comments.

## Naming GitHub environment settings

Use the same purpose-based name in each GitHub environment. GitHub selects
the values through the job's `environment`. Reserve `TEST_` or `PROD_` for
a purpose exclusive to that environment. A shared setting being piloted in
TEST still gets its final name. Use a separate value for each environment
and keep environment-specific names out of application and infrastructure
code. Never put these values at repository or organization scope where an
unset environment value could inherit them.

For example, each environment supplies its own `REFERENCE_INVOICE_ID` because
both verify an invoice. Only TEST sends email and selects a pilot build, so
`TEST_NOTIFICATION_RECIPIENT` and `TEST_MCP_OAUTH_PILOT_COMMIT` keep their
prefixes. `REFERENCE_INVOICE_TOKEN` belongs to the same fixture and is stored
only in production. The TEST suite obtains its own token during the run.

This convention applies to **stored GitHub names**. Workflow-local `TEST_*`
and `READONLY_*` inputs describe a test runner contract. A workflow maps
settings to those inputs explicitly. Never create copies for runner inputs,
Azure-derived values or Key Vault references.

## Migration checklist

**Staged for review.** The [proposed workflow](../.github/reviewed-pipelines/azure-deploy.yml)
has no triggers here. Keep existing names until the reviewed workflow is installed.
The inventory below this checklist describes the active predecessor.

1. Use [Settings → Environments](https://github.com/niobium-nz/Niobium.Invoicing/settings/environments).
   Work between deployments. Add the complete set of nine variables in
   `test` or the three reference settings in `prod`. Give each new name its existing
   value from that environment. Keep the old names until active runs finish.
   These renames must preserve the account, grant, invoice and signing material.
2. The workflow requires a complete group of new names once any is present.
   Overlapping old values must match. Until then, keep the entire legacy
   group in that environment. For the production
   token, use the approved secret source. GitHub cannot show its saved value.
   If unavailable, retain the entire old production group and defer its rename. Do not mint a replacement or modify
   the invoice for this rename.
3. Verify both TEST suites and the production read-only checks against the new
   names (look for `Validated environment settings using current names.` in
   the validation step) before retiring old entries in each environment. Retire the aliases
   in a reviewed follow-up after all environments have migrated. An old run
   retains its original workflow and needs its original settings.
4. The ChatGPT pilot uses only the new four names. If previously prepared
   under `TEST_MCP_OAUTH_*`, configure the four replacements before setting
   the selector. Leave the selector unset unless actively running the pilot.

| Previous stored name | New name | Kind | Environment now consuming it |
| --- | --- | --- | --- |
| `TEST_INVOICE_BILLER` | `REFERENCE_INVOICE_BILLER` | Variable | test and prod |
| `TEST_INVOICE_ID` | `REFERENCE_INVOICE_ID` | Variable | test and prod |
| `TEST_INVOICE_TOKEN` | `REFERENCE_INVOICE_TOKEN` | Secret | prod read-only check |
| `TEST_IDENTITY_APPLICATION_ID` | `IDENTITY_APPLICATION_ID` | Variable | test |
| `TEST_IDENTITY_ASSERTION_ISSUER` | `IDENTITY_ASSERTION_ISSUER` | Variable | test |
| `TEST_IDENTITY_ASSERTION_PUBLIC_KEY` | `IDENTITY_ASSERTION_PUBLIC_KEY` | Variable | test |
| `TEST_IDENTITY_EXCHANGE_CLIENT_ID` | `IDENTITY_EXCHANGE_CLIENT_ID` | Variable | test |
| `TEST_IDENTITY_EXCHANGE_RESOURCE` | `IDENTITY_EXCHANGE_RESOURCE` | Variable | test |
| `TEST_IDENTITY_MAPPED_SUBJECT_ID` | `IDENTITY_MAPPED_SUBJECT_ID` | Variable | test |
| `TEST_REFERENCE_MANAGEMENT_GROUP_ID` | `REFERENCE_MANAGEMENT_GROUP_ID` | Variable | test |
| `TEST_MCP_OAUTH_CLIENT_ID` | `MCP_OAUTH_CLIENT_ID` | Variable | test pilot |
| `TEST_MCP_OAUTH_CALLBACK` | `MCP_OAUTH_CALLBACK` | Variable | test pilot |
| `TEST_MCP_OAUTH_CLIENT_SECRET` | `MCP_OAUTH_CLIENT_SECRET` | Secret | test pilot |
| `TEST_MCP_OAUTH_SIGNING_KEY` | `MCP_OAUTH_SIGNING_KEY` | Secret | test pilot |

Identity and OAuth inputs configure the service's trust, client and business
binding. These roles have the same meaning in any environment. Production
continues to use its existing issuer configuration and does not enable
exchange, a pilot binding or customer OAuth through this change.

Keep the existing neutral deployment names. Variables include `AZURE_LOCATION`
and `AZURE_RESOURCE_GROUP`. Secrets include `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`,
`AZURE_SUBSCRIPTION_ID`, `CUSTOM_DOMAIN_NAME` and the existing `APPSETTING_*`
inputs. The optional `APPSETTING_INVOICEMCPENTRACONFIGURATION` belongs only to
legacy customer Entra access. Release inputs `MAJOR_VERSION`, `MINOR_VERSION`
and `NUGET_USER` retain their current scopes and names.

The Profile grant belongs in [Niobium.Identity](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/identity-profile-environments.md).
Set `INVOICING_PROFILE_WORKLOAD_CLIENT_ID` and `INVOICING_PROFILE_PARTITION_ID`
there in each environment after its workflow update. Preserve each caller's
own read-only grant. No copies are needed in Invoicing.

## Existing Invoicing settings

These names belong to GitHub environments in **`niobium-nz/Niobium.Invoicing`**. The same names in another repository or environment are separate settings. The inventory records the configuration contract and owner confirmation, not a disclosure or independent retrieval of secret values.

| Environment | Stored GitHub name | Kind | Purpose and consumer |
| --- | --- | --- | --- |
| `test` | `TEST_INVOICE_BILLER` | Variable | Existing valid test biller GUID, authorized to issue invoices and trigger test notifications. Candidate and trusted deployed suites use it to select the reference invoice's biller. |
| `test` | `TEST_INVOICE_ID` | Variable | Existing retained reference invoice ID belonging to that biller. The deployed suite reads the pair before creating its own temporary case records. |
| `test` | `TEST_NOTIFICATION_RECIPIENT` | Secret | Existing owner-approved mailbox for real test notifications. Both deployed suites receive it directly as a runner input; never substitute a template's fallback recipient. |
| `test` | `APPSETTING_INVOICEMCPENTRACONFIGURATION` | Optional secret | The approved Entra tenant, resource, ChatGPT OAuth client and account-to-biller mapping. The TEST deployment loads this JSON through the existing Key Vault hooks. [ChatGPT settings](invoice-mcp.md#chatgpt-with-entra-oauth) |
| `prod` | `TEST_INVOICE_BILLER` | Variable | Biller of the designated existing production test invoice. This is production's own fixture, not the test environment's biller. |
| `prod` | `TEST_INVOICE_ID` | Variable | ID of that existing production test invoice. Production tests never create it. |
| `prod` | `TEST_INVOICE_TOKEN` | Secret | Saved public invoice-link token for that exact production biller/invoice pair. Required for the positive invoice HTML read in production verification. |

The [deployment workflow](../.github/workflows/azure-deploy.yml) explicitly projects these settings into its test or production steps. A stored GitHub setting does not automatically become a runner environment variable or a Function App setting.

The existing [deployed test fixture](../src/Niobium.Invoicing.Deployment.Tests/DeployedInvoiceTests.cs), `EnsureReferenceInvoice`, consumes `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` together. Partial configuration fails. Its previously authorized fallback can retain a reference invoice when both are absent, but that is not a reason to replace the owner's already configured fixture. Temporary case records remain subject to ownership-checked cleanup.

## Invoicing-owned MCP OAuth TEST pilot

The TEST workflow projects these inputs for the selected reviewed commit.
Use the existing Invoicing TEST environment and its approved Identity
application, mapped test biller, management group and reference invoice.

| Stored TEST name | Kind | Purpose |
| --- | --- | --- |
| `TEST_MCP_OAUTH_PILOT_COMMIT` | Variable | Exact reviewed commit to deploy with the OAuth authority enabled. Leave unset until the other pilot values are ready. |
| `TEST_MCP_OAUTH_CLIENT_ID` | Variable | Confidential client ID configured in the ChatGPT test app. |
| `TEST_MCP_OAUTH_CALLBACK` | Variable | Exact callback supplied by that ChatGPT app. |
| `TEST_MCP_OAUTH_CLIENT_SECRET` | Secret | Credential entered in the ChatGPT connection setup. The service receives its SHA-256 digest and the enabled test runner uses it for the token request. |
| `TEST_MCP_OAUTH_SIGNING_KEY` | Secret | Dedicated Base64 value decoding to at least 32 bytes. Provisioned as `INVOICEMCPOAUTHOPTIONS--SIGNINGKEY` in `niobiuminvoicing-kv-test` and read by the existing Function App identity. |

The deployment uses `https://staging.api.invoicing.niobium.co.nz` as issuer and
`https://staging.api.invoicing.niobium.co.nz/mcp` as resource. The existing
mapped Identity fixture receives MCP read and draft grants for the pilot.
The verifier reads that fixture from the existing TEST vault entry and
passes its credentials only to the candidate test process for the selected
commit. The reviewed-main suite receives its existing exchange assertions
and may check public OAuth discovery. The browser verifier checks the exact
deployment and reference invoice before submitting credentials.
Keep this signing key separate from recipient-link
signing. Clear the pilot commit and redeploy to disable the authority.
[Pilot acceptance](authentication-rollout.md) · [Workflow activation](delivery-and-operations.md#invoicing-owned-mcp-oauth-test-workflow)

## Invoice terminology and dependency mapping

Use **biller** for the invoice issuer in Invoicing-owned configuration, documentation and tests, including tests of its integration with Notification. For new Invoicing harness inputs, the name is `TEST_BILLER_ID`, explicitly mapped from the existing stored GitHub variable `TEST_INVOICE_BILLER`. Invoicing's current deployed suite still consumes `TEST_INVOICE_BILLER`; no second stored variable or runtime/wire rename is needed.

Notification is an independent shared service. Invoicing maps its biller to Notification's established `Tenant` field and supplies its channel/template parameters at the caller boundary. Notification renders and sends the generic request; it must not know invoice business rules or require Invoicing's test configuration. Invoicing's management-group tenant is a separate identity.

Invoice-specific end-to-end checks belong in this repository and use the configured biller, recipient and real Notification service through its established contract. Notification owns its generic sender/template/recipient tests in its own existing test resources. Its tests must not read a consumer's `Invoice` template to discover a sender or require invoice/biller identifiers. This corrects the earlier instruction to copy `TEST_INVOICE_BILLER` into Notification; that request is withdrawn.

GitHub environment settings are **repository scoped**, but scope alone is not a reason to duplicate a consumer's fixtures into a shared service. Keep the invoice settings above in Invoicing. An approved mailbox may separately be used as a generic Notification test recipient, with explicit service-owned configuration and no dependency on invoice data. The same environment name or a reusable workflow does not automatically share settings. Do not infer a new sender, recipient or cross-service fixture obligation from missing configuration.

## Why the production token is still needed

The production workflow maps the stored fixture into the read-only runner:

```yaml
READONLY_INVOICE_BILLER_ID: ${{ vars.TEST_INVOICE_BILLER }}
READONLY_INVOICE_ID: ${{ vars.TEST_INVOICE_ID }}
READONLY_INVOICE_TOKEN: ${{ secrets.TEST_INVOICE_TOKEN }}
```

It then runs `python scripts/read-only-deployment.py --require-fixture --report artifacts/production-read-only.json`. The [client](../scripts/read-only-deployment.py) requires all three values. It performs five GET-only checks: deployed merge SHA, a missing invoice, a missing link token, successful HTML for the designated existing invoice, and rejection of a wrong token for that invoice. The two negative missing-invoice checks use a synthetic absent ID; they do not seed a record.

`TEST_INVOICE_TOKEN` authenticates the successful existing-invoice read. It is not a Functions key, bearer token, storage credential or `BillingOptions:InvoiceTokenSecretSalt`. It must match the token already saved on the designated production invoice. Removing it makes required production verification fail; it cannot be replaced with an arbitrary value. The test reports no token or invoice body.

Keep this secret configured. If the fixture needs maintenance, establish the correct existing production biller/invoice/token pair through the authorized administrative process; do not generate or rotate a production token, seed an invoice, send email or invoke a debug endpoint to make a test pass. Production verification has no write or cleanup path. In test, the read-only client receives a temporary case's saved token from the deployed suite; it does not need production's secret.

## Runner inputs versus service configuration

The fixture settings above are test-runner inputs. They are not `APPSETTING_` values and are not passed to Bicep, Key Vault or the Function App by the current workflow. Keep them separate from runtime credentials such as invoice-token derivation, storage SAS signing and provider API settings.

For service configuration, preserve the [infrastructure composition](delivery-and-operations.md#provisioning-and-settings-flow): the workflow explicitly projects GitHub inputs, `infra/scripts` builds the generic `appSettings` parameter, `infra/main.bicep` owns application-specific resources, and `infra/function-app.bicep` owns host-bound resources and unions internal settings with the caller's settings. Ordinary `APPSETTING_` values follow the generic parameter path; `APPSETTING_KV_` values are written directly from the runner into the existing vault with only names/placeholders entering Bicep. Environment suffixes and input values select resources. Do not add test-only secret resources or application-specific parameters to the reusable host module.

See the [runtime configuration catalog](configuration-and-development.md#runtime-configuration-catalog) for service settings. The fixture inventory above is not a complete inventory of Azure identity, deployment or application secrets.

## Onboarding and troubleshooting

1. Identify the repository, GitHub environment, workflow job and exact commit being run. Check its explicit `vars`/`secrets` projection before asking for another setting.
2. Use the stored names and kinds in the inventory. Keep the approved recipient in a secret, not a plain variable, documentation or a fallback template. A secret's value cannot be read back through GitHub's settings API.
3. Identify which service owns the test. Invoice-specific checks run here using the existing Invoicing settings. Notification's independent service checks use its own generic sender/template/recipient fixtures, without reading invoice templates or importing biller configuration. A missing setting in one repository does not show that another repository's configured value is missing or invalid.
4. Keep environment fixtures separate. In production, check that the biller, invoice ID and saved token refer to the same existing invoice; do not copy test fixture values into production.
5. Verify the latest run's actual deployment, candidate/trusted suites and read-only report. A local pass, an old green run, a skipped suite or configuration confirmation is not current deployment evidence. Use names and sanitized error codes in diagnostics, never credential or mailbox values.

Update this inventory and [agent memory](../AGENTS.md) when a setting's owner, consumer or scope changes. Record verification in the normal PR and delivery checkpoint; retain the [delivery process](delivery-and-operations.md) for documentation changes too.

The application provisioning adds `InvoiceDraft` and `BillerInvoiceItem` when
composing the storage table list, including deployments with a
`STORAGE_TABLE_NAMES` override. It sets
`BillingOptions__UseBillerScopedItemsForNewInvoices` from the deployment
environment. TEST pilots scoped issuance and production uses the legacy
layout for new invoices. The deployed pilot uses the configured TEST biller
and its existing management-group profile with a temporary customer.
[MCP configuration](invoice-mcp.md) · [Item storage pilot](invoice-item-isolation.md#staged-rollout-and-rollback)

## Notification receipt consumer

The test and production deployments use the existing
`NotificationQueueOptions__fullyQualifiedNamespace` in each environment.
`infra/main.bicep` supplies the connection's managed-identity settings and
provisions the `InvoiceNotificationDelivery` table. Include that table in
any explicit `STORAGE_TABLE_NAMES` override.

The Notification deployment provisions `notificationdeliveryevent-invoicing`
before Invoicing enables the listener. Invoicing derives the namespace from its
existing Notification connection and scopes the managed identity's Service Bus
Data Receiver assignment to that queue. Its deployment identity needs authority
to deploy this grant in the Notification resource group.
See the [delivery contract](invoice-lifecycle.md#provider-delivery-receipts).
Development deployments without the Notification destination disable the consumer.
For local Functions startup without that connection, set
`AzureWebJobs.InvoiceNotificationDeliveryConsumer.Disabled` to `true` in the
local settings file.
