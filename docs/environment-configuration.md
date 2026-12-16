# GitHub environment configuration

This is the fixture-setting reference for agents, DevOps and developer onboarding. The owner reconfirmed the existing test biller and approved recipient on 2026-11-06 (Pacific/Auckland). Reuse these configured identities in Invoicing-owned tests. Notification is an independent shared service; its own tests must not require these invoice fixtures. Values, recipient addresses and tokens must remain outside source, logs and review comments.

## Naming GitHub environment settings

Use the **same runtime names** in each environment, with independent values.
For example, configure `MCP_OAUTH_CLIENT_ID` and `MCP_OAUTH_CALLBACK` in
each environment where the client is enabled. Keep runtime values scoped to their environment.
The Azure deployment identity is shared at repository level.
Review [the permissions it carries](delivery-and-operations.md#deployment-authority). Use **`TEST_` for testing purposes**,
including integration and smoke tests running against production. Fixtures
belong only in runners and must never authorize sign-in, MCP or API access.

### Transition from the pilot

| Existing input at `5c51c47` | Destination after the workflow switch |
| --- | --- |
| `REFERENCE_INVOICE_BILLER` and `REFERENCE_INVOICE_ID` | `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` in both environments |
| `REFERENCE_INVOICE_TOKEN` | `TEST_INVOICE_TOKEN` secret for the production read-only runner |
| `TEST_NOTIFICATION_RECIPIENT` | Unchanged, only for approved TEST email checks |
| Fixed subject, biller and management group settings | Retire in **both** environments. Use authenticated registration and the active app. |
| Pilot commit selector | Retire in [#96](https://github.com/niobium-nz/Niobium.Invoicing/issues/96). Keep automatic verification of the deployed commit. |

**TEST currently has a second use for its reference biller.** The
[installed workflow](../.github/workflows/azure-deploy.yml) uses
`REFERENCE_INVOICE_BILLER` and `REFERENCE_MANAGEMENT_GROUP_ID` with
`IDENTITY_MAPPED_SUBJECT_ID` to build the live TEST authorization binding.
Keep that pilot input intact until the service and the staged workflow
retire the entire binding together. Never substitute `TEST_INVOICE_BILLER`
or another fixture in the binding. The management group input has no
runner use. Retire `REFERENCE_MANAGEMENT_GROUP_ID` without a replacement.
The new logical group comes from the verified registered application.
Production must retire its fixed subject, `MCP_BILLER_ID` and
`MCP_MANAGEMENT_GROUP_ID` in the same change.

Keep the existing values until the new workflow reads their replacements
and both environments pass. Stage the verified token from the designated
existing production invoice securely. Never generate a replacement link,
reuse a TEST token or post a value in a ticket. The tables below inventory
the **current pilot workflow**, including dependencies to remove in
[#94](https://github.com/niobium-nz/Niobium.Invoicing/issues/94). Do not use
that pilot to set up new customer accounts.

### Synthetic Login reader

The [reviewed workflow](delivery-and-operations.md#deployment-authority)
uses `test` for deployment, candidate verification and trusted verification.
Keep the existing `TEST_NOTIFICATION_RECIPIENT` secret there. It serves
invoice notification tests. No registration email is sent from TEST.
The same Actions OIDC identity can run both suites. No additional GitHub
environment, federated client, mailbox or Table secret is required.

The preparation job uses [Bicep](../infra/test-login-reader.bicep) from
reviewed main to grant the OIDC principal Storage Table Data Reader on
`rg-niobium-identity-test / niobiumidentitystdtest / Login`. It needs
permission to deploy that template and create that assignment. The role
covers all rows in that TEST table. Keep synthetic data in TEST. It does
not grant writes, access to User or Profile, or any production access.
Review existing privileges separately. Remove obsolete role assignments
if replacing the principal. Neither Function App needs a runner credential.

The [reader](../test-support/SyntheticLoginReader.cs) uses the active Azure
CLI session and HTTPS. It only reads fresh generated rows in partition
`60|<app-guid>` with row key `synthetic|<generated email>`. Candidate and
trusted addresses begin with `ivc-` and `ivt-` respectively. The
[fixture](../src/Niobium.Invoicing.Deployment.Tests/RegistrationFixture.cs)
checks absence before creation, checks the challenge and confirms code
consumption. Never log an address, assertion or code. For manual TEST sign-in
inspect only your own Login row, using your exact email as the row key for an
ordinary TEST address. Enter `TestEmailCode` in the original form.

Use `IDENTITY_APPLICATION_ID` for the current group. Leave
`IDENTITY_ADDITIONAL_APPLICATION_IDS` unset until adding a group.
Every registered application supports sign-up. Production delivery uses
Niobium.Notification with the app's email verification template and sender.
Check that setup before enabling production OAuth.

## Required environment settings

Use these names under [Settings → Environments](https://github.com/niobium-nz/Niobium.Invoicing/settings/environments).
The two TEST jobs require the nine variables below and the approved mailbox
secret. Production requires the reference pair and its own saved token.
Set each group before publishing. Correct missing inputs in the selected
environment using the original approved values. Leave the pilot selector
unset until the ChatGPT client is ready.

| Setting | Kind | Environment |
| --- | --- | --- |
| `REFERENCE_INVOICE_BILLER` | Variable | test and prod |
| `REFERENCE_INVOICE_ID` | Variable | test and prod |
| `REFERENCE_INVOICE_TOKEN` | Secret | prod read-only check |
| `IDENTITY_APPLICATION_ID` | Variable | test and enabled prod OAuth |
| `IDENTITY_ASSERTION_ISSUER` | Variable | test and enabled prod OAuth |
| `IDENTITY_ASSERTION_PUBLIC_KEY` | Variable | test and enabled prod OAuth |
| `IDENTITY_EXCHANGE_CLIENT_ID` | Variable | test |
| `IDENTITY_EXCHANGE_RESOURCE` | Variable | test |
| `IDENTITY_MAPPED_SUBJECT_ID` | Variable | test and enabled prod OAuth |
| `REFERENCE_MANAGEMENT_GROUP_ID` | Variable | test |
| `TEST_NOTIFICATION_RECIPIENT` | Secret | test |

Configure the [five pilot inputs](#invoicing-owned-mcp-oauth-test-pilot)
separately when enabling customer OAuth in TEST.

Production keeps its existing Identity settings with customer OAuth off.
For [production MCP OAuth](#production-mcp-oauth), supply production values
for the four shared Identity variables and the settings below. The application
exchange at `/token` remains separate. Its TEST settings are unnecessary for
ChatGPT.

Keep the existing neutral deployment names. Variables include `AZURE_LOCATION`
and `AZURE_RESOURCE_GROUP`. The replacement workflow reads `AZURE_CLIENT_ID`,
`AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` from repository Actions
variables. A same-named secret works if no variable is present. Use one source
per name. Keep `CUSTOM_DOMAIN_NAME` and the existing `APPSETTING_*` secret
inputs. See [customer Entra retirement](delivery-and-operations.md#retiring-customer-entra-access)
for the obsolete customer setting. Release inputs `MAJOR_VERSION`, `MINOR_VERSION`
and `NUGET_USER` retain their current scopes and names. Production uses
`APPSETTING_BILLINGOPTIONS__INVOICETOKENSECRETSALT`,
`APPSETTING_IDENTITYSERVICEOPTIONS__ACCESSTOKENSECRET`,
`APPSETTING_RESENDSERVICEOPTIONS__GLOBALAPIKEY` and
`APPSETTING_STORAGETABLEOPTIONS__KEY` as secrets. Keep those names unchanged.

Configure the [trusted Profile clients in Niobium.Identity](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/identity-profile-environments.md#profile-grants)
once per environment. Include the client ID of that environment's Invoicing
Function App managed identity in `PROFILE_APP_CLIENT_IDS`. One GUID works.
Separate additional trusted **backend client IDs** with commas. Each client
can read and write Profiles across **all** logical apps by default. Check
the required role if configured. Keep TEST and PROD clients separate.

Only Invoicing needs its management group settings. Adding another group
on this host does not require another workload entry in Identity. Invoicing
validates the group, user and operation before calling Profile.
See [what each identifier controls](identity-profile-environments.md).

## Existing Invoicing settings

In `test`, keep the existing approved notification mailbox in the secret
`TEST_NOTIFICATION_RECIPIENT`. Use the approved reference invoice and biller
together. Configure Identity's audience, issuer, verification key, exchange
client and resource for that environment. The existing workflow still creates a single binding from the mapped
subject, reference biller and group. This is being retired.
The [business binding guide](identity-business-binding.md) explains the IDs.

Both test runners receive `REFERENCE_INVOICE_BILLER` and `REFERENCE_INVOICE_ID`
as `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID`. The [deployed fixture](../src/Niobium.Invoicing.Deployment.Tests/DeployedInvoiceTests.cs)
rejects partial pairs. Workflow deployment requires the biller for the
Identity binding. Preserve the existing reference. Test cases clean up their
own temporary records.

## Invoicing-owned MCP OAuth TEST pilot

The TEST workflow projects these inputs for the selected reviewed commit.
Use the existing Invoicing TEST environment and its approved Identity
application, mapped test biller, management group and reference invoice.

| Stored TEST name | Kind | Purpose |
| --- | --- | --- |
| `TEST_MCP_OAUTH_PILOT_COMMIT` | Variable | Exact reviewed commit to deploy with the OAuth authority enabled. Leave unset until the other pilot values are ready. |
| `MCP_OAUTH_CLIENT_ID` | Variable | Confidential client ID configured in the ChatGPT test app. |
| `MCP_OAUTH_CALLBACK` | Variable | Exact callback supplied by that ChatGPT app. |
| `MCP_OAUTH_CLIENT_SECRET` | Secret | Credential entered in the ChatGPT connection setup. The service receives its SHA-256 digest and the enabled test runner uses it for the token request. |
| `MCP_OAUTH_SIGNING_KEY` | Secret | Dedicated Base64 value decoding to at least 32 bytes. Provisioned as `INVOICEMCPOAUTHOPTIONS--SIGNINGKEY` in `niobiuminvoicing-kv-test` and read by the existing Function App identity. |

After rotating `MCP_OAUTH_CLIENT_SECRET`, enter the same new value in the
plugin's client settings. Rerun all jobs on the Azure Deployment **push**
selected by `TEST_MCP_OAUTH_PILOT_COMMIT`. The deployment computes and
publishes the digest. Editing a GitHub secret alone leaves the existing
deployment unchanged. Verify the registered-client sign-in and code redemption
in the new attempt. The signing key and [mapped TEST account](authentication-rollout.md#sign-in-with-the-mapped-test-account)
are independent of this rotation.

The TEST environment secret `CUSTOM_DOMAIN_NAME` contains only
`test.api.invoicing.niobium.co.nz` without a scheme, path or trailing slash.
The reviewed workflow builds the public invoice origin and OAuth settings
from this hostname. The issuer is `https://test.api.invoicing.niobium.co.nz`
and the resource is
`https://test.api.invoicing.niobium.co.nz/mcp`. The existing
mapped Identity fixture receives MCP read and draft grants for the pilot.
The verifier reads that fixture from the existing TEST vault entry and
passes its credentials only to the candidate test process for the selected
commit. The reviewed-main suite receives its existing exchange assertions
and may check public OAuth discovery. The browser verifier checks the exact
deployment and reference invoice before submitting credentials.
Keep this signing key separate from recipient-link
signing. Clear the pilot commit and redeploy to disable the authority.
[ChatGPT form and acceptance steps](authentication-rollout.md#chatgpt-verification-before-cutover) · [Workflow activation](delivery-and-operations.md#invoicing-owned-mcp-oauth-test-workflow)

## Production MCP OAuth

**Existing pilot inventory only.** The deployed workflow still recognizes
these fields for the previous sign-in model. Keep `MCP_OAUTH_ACCESS` unset
or `disabled`. Do not create a per-user mapping or enable the pilot.
Public enrollment requires a reviewed service and workflow release. The
[staged inputs](delivery-and-operations.md#staged-public-registration-workflow)
describe that proposal. They do not authorize production activation.
The proposed [runner isolation and TEST prerequisites](delivery-and-operations.md#deployment-authority)
are separate from runtime authorization. Do not change the installed pilot
until the replacement is reviewed.

Use [Invoicing → Settings → Environments → prod](https://github.com/niobium-nz/Niobium.Invoicing/settings/environments).
Keep sign-in disabled until [public enrollment](identity-business-binding.md) is available. Keep the production
`REFERENCE_INVOICE_BILLER`, `REFERENCE_INVOICE_ID` and `REFERENCE_INVOICE_TOKEN`
for read-only checks. The workflow never uses those inputs to authorize
a customer. The existing `CUSTOM_DOMAIN_NAME` secret must contain exactly
`api.invoicing.niobium.co.nz`.

| Name | Kind | Value for this environment |
| --- | --- | --- |
| `IDENTITY_APPLICATION_ID` | Variable | Registered production Invoicing application GUID in Niobium.Identity |
| `IDENTITY_ASSERTION_ISSUER` | Variable | Exact issuer of the signed production Identity assertion |
| `IDENTITY_ASSERTION_PUBLIC_KEY` | Variable | Matching multiline RSA public key in PEM format with BEGIN PUBLIC KEY and END PUBLIC KEY lines |
| `IDENTITY_MAPPED_SUBJECT_ID` | Variable | Authenticated Identity user's GUID for that application |
| `MCP_BILLER_ID` | Variable | GUID of the production biller explicitly authorized for this account |
| `MCP_MANAGEMENT_GROUP_ID` | Variable | GUID of that biller's management group in Invoicing and Profile partition in Identity |
| `MCP_OAUTH_CLIENT_ID` | Variable | Dedicated production client ID, 1 to 128 letters, digits or `._~-` |
| `MCP_OAUTH_CALLBACK` | Variable | Exact HTTPS redirect URI issued for this ChatGPT plugin under `https://chatgpt.com/`. Preserve the path and trailing slash. |
| `MCP_OAUTH_CLIENT_SECRET` | Secret | Fresh confidential client secret shared only with the production plugin. Use 32 random bytes encoded as hex. |
| `MCP_OAUTH_SIGNING_KEY` | Secret | Independent server key with at least 32 random bytes encoded as standard Base64 |
| `MCP_OAUTH_ACCESS` | Variable | Keep unset or `disabled`. The installed pilot also recognizes `read` and `read-draft`. |

The fixed user, biller and group fields above document the existing pilot.
Do not create additional bindings. Verify the registered management group
and its [Profile grant](identity-profile-environments.md) per environment.
Never copy TEST credentials or a user's password into production settings.

Keep the client and signing secrets separate from each other and from
invoice and recipient-link keys. Retain the production read-only fixture.
See [plugin preparation](authentication-rollout.md#production-chatgpt-connection)
and [rollback](delivery-and-operations.md#production-mcp-oauth).

## Invoice terminology and dependency mapping

Use **biller** for the invoice issuer in Invoicing-owned configuration, documentation and tests, including tests of its integration with Notification. Keep the GitHub settings and the runner mappings above separate.

Notification is an independent shared service. Invoicing maps its biller to Notification's established `Tenant` field and supplies its channel/template parameters at the caller boundary. Notification renders and sends the generic request; it must not know invoice business rules or require Invoicing's test configuration. Invoicing's management-group tenant is a separate identity.

Invoice-specific end-to-end checks belong in this repository and use the configured biller, recipient and real Notification service through its established contract. Notification owns its generic sender/template/recipient tests in its own existing test resources. Its tests must not read a consumer's `Invoice` template to discover a sender or require invoice/biller identifiers.

GitHub environment settings are **repository scoped**, but scope alone is not a reason to duplicate a consumer's fixtures into a shared service. Keep the invoice settings above in Invoicing. An approved mailbox may separately be used as a generic Notification test recipient, with explicit service-owned configuration and no dependency on invoice data. The same environment name or a reusable workflow does not automatically share settings. Do not infer a new sender, recipient or cross-service fixture obligation from missing configuration.

## Why the production token is still needed

The production workflow maps `REFERENCE_INVOICE_BILLER`,
`REFERENCE_INVOICE_ID` and the `REFERENCE_INVOICE_TOKEN` secret to
`READONLY_INVOICE_BILLER_ID`, `READONLY_INVOICE_ID` and
`READONLY_INVOICE_TOKEN` respectively.

It then runs `python scripts/read-only-deployment.py --require-fixture --report artifacts/production-read-only.json`. The [client](../scripts/read-only-deployment.py) requires all three values. It performs five GET-only checks: deployed merge SHA, a missing invoice, a missing link token, successful HTML for the designated existing invoice, and rejection of a wrong token for that invoice. The two negative missing-invoice checks use a synthetic absent ID; they do not seed a record.

`REFERENCE_INVOICE_TOKEN` authenticates the successful existing-invoice read. It is not a Functions key, bearer token, storage credential or `BillingOptions:InvoiceTokenSecretSalt`. It must match the token already saved on the designated production invoice. Removing it makes required production verification fail; it cannot be replaced with an arbitrary value. The test reports no token or invoice body.

Keep this secret configured. If the fixture needs maintenance, establish the correct existing production biller/invoice/token pair through the authorized administrative process; do not generate or rotate a production token, seed an invoice, send email or invoke a debug endpoint to make a test pass. Production verification has no write or cleanup path. In test, the read-only client receives a temporary case's saved token from the deployed suite; it does not need production's secret.

### Recovering a deleted production token

GitHub cannot show or restore a deleted secret. In the Invoicing `prod`
environment, confirm the designated `REFERENCE_INVOICE_BILLER` and
`REFERENCE_INVOICE_ID` first. An authorized operator can recover the
**same** token from either of these sources.

- Use the approved original production invoice link for that exact biller
  and invoice. Extract the `token` query parameter locally and URL-decode
  it once. Keep only the value.
- For the existing stored-token invoice, use read-only Azure Table access
  in `niobiuminvoicingstdprod`, table `Invoice`. Select only the matching
  row by PartitionKey (biller GUID in standard form) and RowKey (decimal
  invoice ID left-padded to at least 12 digits). Read the `Token` property.
  The [key mapping](domain-and-data.md) and [invoice model](../src/Niobium.Invoicing.Contracts/Invoice.cs)
  define these fields. Managed links may have no stored token. If the
  row or token is missing, stop and consult the approved fixture owner.

Save the raw value directly in the `prod` environment secret
`REFERENCE_INVOICE_TOKEN`. Never share it in chat, a screenshot, a shell
command or a log. Leave the invoice and signing material unchanged. The
required verification checks both successful HTML and rejection of an
invalid token. If a release failed its configuration check, re-run the
production deployment for that merge only if it is still current.

## Runner inputs versus service configuration

The test mailbox, reference invoice ID and production read token are
runner inputs. The biller also configures the TEST Identity binding.
The selected OAuth pilot publishes the client configuration and sends the
dedicated signing key through the Key Vault hook. Keep storage SAS signing,
recipient-link signing and OAuth signing separate.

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
