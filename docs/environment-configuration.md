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

Both deployments use [registration for the authenticated user](identity-business-binding.md).
The feature workflow and production workflow use the same input names.
No subject, biller, reference invoice or single management group selects
who can log in. The Azure module retains unspecified settings. The workflow
[verifies authorization settings](delivery-and-operations.md#removing-obsolete-authorization-settings)
and removes obsolete group entries and pilot bindings before publishing.

- Copy each tier's existing reference invoice identifiers into `TEST_INVOICE_BILLER`
  and `TEST_INVOICE_ID`. Restore the existing production token privately
  as `TEST_INVOICE_TOKEN`. Keep old values until both replacements pass.
- After the new workflow passes in both environments, retire the old
  `REFERENCE_INVOICE_*` names, `REFERENCE_MANAGEMENT_GROUP_ID`,
  `IDENTITY_MAPPED_SUBJECT_ID`, `MCP_BILLER_ID`, `MCP_MANAGEMENT_GROUP_ID` and
  `TEST_MCP_OAUTH_PILOT_COMMIT`. There are no runtime aliases.
- A historical pilot biller and a user's Identity ID may differ. Never give a
  user ownership of that biller's invoices by adding an environment mapping
  or changing stored keys. Use the user's own profile and fixtures for
  interactive tests. Preserve the trusted queue path for a website.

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

In [Settings → Environments](https://github.com/niobium-nz/Niobium.Invoicing/settings/environments),
configure each value under its own environment. The following are **runner
inputs only**. Missing inputs stop verification. They never grant access.

| Setting | Kind | Purpose |
| --- | --- | --- |
| `TEST_INVOICE_BILLER` | Variable | Existing invoice owner in this tier, TEST and PROD |
| `TEST_INVOICE_ID` | Variable | Matching invoice ID in this tier, TEST and PROD |
| `TEST_INVOICE_TOKEN` | Secret | Existing PROD invoice's read-only test token |
| `TEST_NOTIFICATION_RECIPIENT` | Secret | Approved TEST notification mailbox |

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

Invoicing registers logical applications, each with its own Identity audience
and matching management group. Use the same identifiers for Profile calls
and invoice ownership. The service never authorizes a group from its
hostname alone. [Application contract](identity-business-binding.md)

## Invoicing-owned MCP OAuth in TEST

Use `https://test.api.invoicing.niobium.co.nz` and the exact resource
`https://test.api.invoicing.niobium.co.nz/mcp`. Use the shared inputs below
with TEST values. Configure both exchange fields for the deployed tests.
The service verifies assertions in TEST even if OAuth is off.

1. Check the Invoicing TEST managed identity against Identity TEST's client
   list and confirm read, write and any required role. Verify the selected
   Invoicing group against the existing TEST sign-ins and Profile partition.
2. Configure the confidential client, callback and independent keys.
   Set `MCP_OAUTH_ACCESS` last. Use `read-draft` to verify all four tools.
   Keep `disabled` if the client or delivery protections are not ready.
3. Deploy a current eligible `feature/` revision under the
   [deployment rules](delivery-and-operations.md#deployment-authority).
   The setting persists across eligible pushes. There is no commit variable.
   Check the candidate's public discovery result, then the trusted runner's
   interactive result, then [connect ChatGPT](authentication-rollout.md#chatgpt-verification-before-cutover).
4. For settings-only changes, rerun **all jobs** on the current eligible TEST
   revision. Do not replay an older workflow. Review the public `/health`
   commit and each test outcome. Disabled discovery is a separate test.

## Production MCP OAuth

Use the same names in TEST and PROD with separate values. In PROD keep
customer OAuth disabled until sign-in, user enrollment, Profile permissions
and the client's callback have been verified. Supply both exchange inputs
to enable application exchange independently. Leave both empty for an
OAuth-only deployment. No integration sign-in credentials are needed in PROD.

| Setting | Kind | Value |
| --- | --- | --- |
| `CUSTOM_DOMAIN_NAME` | Secret | Approved hostname only. Production uses `api.invoicing.niobium.co.nz` |
| `IDENTITY_APPLICATION_ID` | Variable | Primary registered app GUID for this tier. Required for registration, exchange or OAuth |
| `IDENTITY_ADDITIONAL_APPLICATION_IDS` | Variable | Comma-separated additional registered management group GUIDs. Optional in both tiers. Omit for one app. No duplicate or empty entries |
| `IDENTITY_ASSERTION_ISSUER` | Variable | Exact issuer from this tier's Identity service |
| `IDENTITY_ASSERTION_PUBLIC_KEY` | Variable | Matching multiline RSA public key in PEM format, including the BEGIN PUBLIC KEY and END PUBLIC KEY lines |
| `IDENTITY_EXCHANGE_CLIENT_ID` | Variable | Registered application exchange client, separate from ChatGPT |
| `IDENTITY_EXCHANGE_RESOURCE` | Variable | Exact HTTPS application resource, separate from the MCP URL |
| `MCP_OAUTH_ACCESS` | Variable | Blank or `disabled` for no MCP OAuth, `read` for three read tools, `read-draft` to permit draft creation too |
| `MCP_OAUTH_CLIENT_ID` | Variable | Dedicated confidential client identifier for this ChatGPT plugin |
| `MCP_OAUTH_CALLBACK` | Variable | Exact HTTPS ChatGPT callback copied from this plugin |
| `MCP_OAUTH_CLIENT_SECRET` | Secret | Same random secret used by ChatGPT, 32–512 printable ASCII characters without spaces |
| `MCP_OAUTH_SIGNING_KEY` | Secret | Separate random Base64 key decoding to at least 32 bytes |

The app receives a SHA-256 digest of the client secret and a versioned
Key Vault reference for the signing key. Rotating the client secret
requires redeployment and updating the plugin's protected client credentials.
Changing the signing key invalidates existing access tokens after deployment.
Select `disabled` and redeploy to turn off interactive access. Keep transaction
cleanup running. [Production deployment](delivery-and-operations.md#production-mcp-oauth)
· [ChatGPT setup](authentication-rollout.md#production-chatgpt-connection)

## Invoice terminology and dependency mapping

Use **biller** for the invoice issuer in Invoicing-owned configuration, documentation and tests, including tests of its integration with Notification. Keep the GitHub settings and the runner mappings above separate.

Notification is an independent shared service. Invoicing maps its biller to Notification's established `Tenant` field and supplies its channel/template parameters at the caller boundary. Notification renders and sends the generic request; it must not know invoice business rules or require Invoicing's test configuration. Invoicing's management-group tenant is a separate identity.

Invoice-specific end-to-end checks belong in this repository and use the configured biller, recipient and real Notification service through its established contract. Notification owns its generic sender/template/recipient tests in its own existing test resources. Its tests must not read a consumer's `Invoice` template to discover a sender or require invoice/biller identifiers.

GitHub environment settings are **repository scoped**, but scope alone is not a reason to duplicate a consumer's fixtures into a shared service. Keep the invoice settings above in Invoicing. An approved mailbox may separately be used as a generic Notification test recipient, with explicit service-owned configuration and no dependency on invoice data. The same environment name or a reusable workflow does not automatically share settings. Do not infer a new sender, recipient or cross-service fixture obligation from missing configuration.

## Why the production token is still needed

The production workflow maps `TEST_INVOICE_BILLER`,
`TEST_INVOICE_ID` and the `TEST_INVOICE_TOKEN` secret to
`READONLY_INVOICE_BILLER_ID`, `READONLY_INVOICE_ID` and
`READONLY_INVOICE_TOKEN` respectively.

It then runs `python scripts/read-only-deployment.py --require-fixture --report artifacts/production-read-only.json`. The [client](../scripts/read-only-deployment.py) requires all three values. It performs five GET-only checks: deployed merge SHA, a missing invoice, a missing link token, successful HTML for the designated existing invoice, and rejection of a wrong token for that invoice. The two negative missing-invoice checks use a synthetic absent ID; they do not seed a record.

`TEST_INVOICE_TOKEN` authenticates the successful existing-invoice read. It is not a Functions key, bearer token, storage credential or `BillingOptions:InvoiceTokenSecretSalt`. It must match the token already saved on the designated production invoice. Removing it makes required production verification fail; it cannot be replaced with an arbitrary value. The test reports no token or invoice body.

Keep this secret configured. If the fixture needs maintenance, establish the correct existing production biller/invoice/token pair through the authorized administrative process; do not generate or rotate a production token, seed an invoice, send email or invoke a debug endpoint to make a test pass. Production verification has no write or cleanup path. In test, the read-only client receives a temporary case's saved token from the deployed suite; it does not need production's secret.

### Recovering a deleted production token

GitHub cannot show or restore a deleted secret. In the Invoicing `prod`
environment, confirm the designated `TEST_INVOICE_BILLER` and
`TEST_INVOICE_ID` first. An authorized operator can recover the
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
`TEST_INVOICE_TOKEN`. Never share it in chat, a screenshot, a shell
command or a log. Leave the invoice and signing material unchanged. The
required verification checks both successful HTML and rejection of an
invalid token. If a release failed its configuration check, re-run the
production deployment for that merge only if it is still current.

## Runner inputs versus service configuration

All invoice fixtures and notification recipients stay in verification
steps. Only a verified Identity subject can choose its own billing profile
through registration. OAuth signing, storage SAS signing and recipient-link
signing use separate credentials. The deployment helper supplies a versioned
vault reference for OAuth. The generic vault hook continues to handle other
runtime credentials.

For service configuration, preserve the [infrastructure composition](delivery-and-operations.md#provisioning-and-settings-flow): the workflow explicitly projects GitHub inputs, `infra/scripts` builds the generic `appSettings` parameter, `infra/main.bicep` owns application-specific resources, and `infra/function-app.bicep` owns host-bound resources and unions internal settings with the caller's settings. Ordinary `APPSETTING_` values follow the generic parameter path; `APPSETTING_KV_` values are written directly from the runner into the existing vault with only names/placeholders entering Bicep. Environment suffixes and input values select resources. Do not add test-only secret resources or application-specific parameters to the reusable host module.

See the [runtime configuration catalog](configuration-and-development.md#runtime-configuration-catalog) for service settings. The fixture inventory above is not a complete inventory of Azure identity, deployment or application secrets.

## Onboarding and troubleshooting

1. Identify the repository, GitHub environment, workflow job and exact commit being run. Check its explicit `vars`/`secrets` projection before asking for another setting.
2. Use the stored names and kinds in the inventory. Keep the approved recipient in a secret, not a plain variable, documentation or a fallback template. A secret's value cannot be read back through GitHub's settings API.
3. Identify which service owns the test. Invoice-specific checks run here using the existing Invoicing settings. Notification's independent service checks use its own generic sender/template/recipient fixtures, without reading invoice templates or importing biller configuration. A missing setting in one repository does not show that another repository's configured value is missing or invalid.
4. Keep environment fixtures separate. In production, check that the biller, invoice ID and saved token refer to the same existing invoice; do not copy test fixture values into production.
5. Verify the latest run's actual deployment, candidate/trusted suites and read-only report. A local pass, an old green run, a skipped suite or configuration confirmation is not current deployment evidence. Use names and sanitized error codes in diagnostics, never credential or mailbox values.

Update this inventory and [agent memory](../AGENTS.md) when a setting's owner, consumer or scope changes. Record verification in the normal PR and delivery checkpoint; retain the [delivery process](delivery-and-operations.md) for documentation changes too.

The application provisioning adds `InvoiceDraft`, `BillerInvoiceItem` and `BillerHome` when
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
