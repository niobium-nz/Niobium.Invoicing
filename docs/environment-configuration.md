# GitHub environment configuration

<a id="rule-settings"></a>

<!-- rule:settings -->
Check the existing GitHub environment inventory and trace each input through workflow projection, provisioning hooks and its actual consumer before adding or requesting settings. Use common runtime names with independent values per tier. Prefix verification fixtures with `TEST_` even in PROD. Keep fixtures out of runtime authorization. Update the inventory and workflow contract tests together.
<!-- /rule -->

<a id="rule-production"></a>

<!-- rule:production -->
Keep `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` in masked PROD environment secrets. The protected verifier resolves the designated existing invoice credential first. Retain the optional existing `TEST_INVOICE_TOKEN` fallback pending verified lookup and approved retirement. Require all five GET-only checks on health and invoice viewing. Never seed, mutate, clean up, send, access queues or call debug routes in PROD verification.
<!-- /rule -->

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

Both environments use [free registration for the authenticated user](identity-business-binding.md).
Use the following list to interpret older runbooks and screenshots. The
[deployment workflow](../.github/workflows/azure-deploy.yml) reads the current
names directly. There is no compatibility fallback to a retired name.

| Earlier setting or instruction | Current action |
| --- | --- |
| `REFERENCE_INVOICE_BILLER`, `REFERENCE_INVOICE_ID` | Use `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` in each environment for that tier's existing reference invoice. |
| `REFERENCE_INVOICE_TOKEN` | Use the designated production fixture's existing stored credential, resolved by the protected verifier. `TEST_INVOICE_TOKEN` is an optional existing masked fallback during transition. |
| `REFERENCE_MANAGEMENT_GROUP_ID` or `TEST_REFERENCE_MANAGEMENT_GROUP_ID` | Retire with **no replacement**. The [fixture](../src/Niobium.Invoicing.Deployment.Tests/BillerInvoiceItemDeploymentTests.cs) reads `Invoice.Tenant` from the reference invoice. Choose the logical application independently. |
| `IDENTITY_MAPPED_SUBJECT_ID`, `MCP_BILLER_ID`, `MCP_MANAGEMENT_GROUP_ID` and their old prefixed variants | Remove in both tiers. Derive the interactive biller from the signed user ID and the group from the verified app. Never assign an older pilot biller's invoices to a new user. |
| `TEST_MCP_OAUTH_PILOT_COMMIT` | Retire without a replacement SHA. Use `MCP_OAUTH_ACCESS` and [publisher and build verification](delivery-and-operations.md#deployment-authority). |
| `TEST_IDENTITY_APPLICATION_ID`, `TEST_IDENTITY_ASSERTION_ISSUER`, `TEST_IDENTITY_ASSERTION_PUBLIC_KEY`, `TEST_IDENTITY_EXCHANGE_CLIENT_ID`, `TEST_IDENTITY_EXCHANGE_RESOURCE` | Remove the environment prefix from the GitHub name in each tier, including any `PROD_` copies. Keep each tier's own values. The workflow still supplies private runner inputs with a `TEST_` prefix. |
| `TEST_MCP_OAUTH_CLIENT_ID`, `TEST_MCP_OAUTH_CALLBACK`, `TEST_MCP_OAUTH_CLIENT_SECRET`, `TEST_MCP_OAUTH_SIGNING_KEY` | Use the [shared names](#production-mcp-oauth) without the prefix. Apply the same rule to any `PROD_` copies. Keep credentials in secrets. |
| `APPSETTING_INVOICEMCPENTRACONFIGURATION` and the old TEST sign-in bundle | Neither supplies credentials to the current workflow. See [retired clients](delivery-and-operations.md#retiring-customer-entra-access). |

Removing an input from GitHub alone does not clear the deployed Function
settings. The workflow [removes known stale bindings and checks the result](delivery-and-operations.md#removing-obsolete-authorization-settings).
Changing an application GUID selects a different login and Profile partition.
It does not move historical data or update existing grants.

### Verification presentation

The checked-in [nonsecret presentation descriptor](../infra/verification-presentation.json)
is the explicit current owning-service display configuration for each named
deployment: `operator-assisted` for TEST, `check-mailbox` for PROD. The existing
application template passes it as `InvoiceVerificationPresentation__Hint` through
generic app settings. This is not a GitHub secret, fixture, authorization option
or delivery-mode setting. Existing normalized reserved-setting filtering prevents
caller aliases from changing the selected value. The reusable Function App
module, protected publisher/workflow and staging manifest are unchanged.
Reconcile this descriptor with the independently reviewed Identity deployment
before changing a value. Local or earlier deployments with no value show neutral
instructions, never infer authority or mode from a hostname. See the
[display rule](authentication-and-mcp-oauth.md#rule-verification-presentation).
Actual candidate/trusted deployment and provisioning scope must be verified
before promotion; source projection alone is not deployed evidence.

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
ordinary TEST address. If it is absent, try the address with the domain
lowercased. Enter `TestEmailCode` privately in the original form. Successful
verification clears the code. [Identity inspection rules](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/email-registration.md#test-inspection)

Use `IDENTITY_APPLICATION_ID` for the current group. Leave
`IDENTITY_ADDITIONAL_APPLICATION_IDS` unset until adding a group.
Every registered application supports sign-up. Production delivery uses
Niobium.Notification with the app's email verification template and sender.
Check that setup before enabling production OAuth.

## Required environment settings

In [Settings → Environments](https://github.com/niobium-nz/Niobium.Invoicing/settings/environments),
configure each value under its own environment. The following are **runner
inputs only**. Missing required inputs stop verification. Fixtures never grant access.

| Setting | Kind | Purpose |
| --- | --- | --- |
| `TEST_INVOICE_BILLER` | TEST variable, PROD secret | Existing reference invoice owner in the selected tier |
| `TEST_INVOICE_ID` | TEST variable, PROD secret | Matching reference invoice ID in the selected tier |
| `TEST_INVOICE_TOKEN` | Optional PROD secret, retained during transition | Existing read-only credential fallback only for [permitted lookup outcomes](#production-read-only-verification) |
| `TEST_NOTIFICATION_RECIPIENT` | Secret | Approved TEST notification mailbox |

## Which settings belong where

Review the **source and scope** before removing a duplicate. GitHub allows
a same-named environment variable to override a repository variable.
Check for an intentional override first. Keep the working values in the
scopes below. Never delete a working copy before verifying its replacement.

| Scope | Variables | Secrets |
| --- | --- | --- |
| Both repositories, Actions level | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `MAJOR_VERSION`, `MINOR_VERSION` | Invoicing's [package workflow](../.github/workflows/package-publish.yml) also uses `NUGET_USER` at repository level |
| Both Invoicing environments | `AZURE_LOCATION`, `AZURE_RESOURCE_GROUP` and the [registration inputs](#production-mcp-oauth) | `CUSTOM_DOMAIN_NAME` and the [client credentials](#production-mcp-oauth) when OAuth is enabled. The hostname is required even with OAuth disabled |
| Invoicing TEST only | `TEST_INVOICE_BILLER`, `TEST_INVOICE_ID` | `TEST_NOTIFICATION_RECIPIENT` |
| Invoicing PROD only | No invoice coordinates in variables | `TEST_INVOICE_BILLER`, `TEST_INVOICE_ID`, optional existing `TEST_INVOICE_TOKEN`, `APPSETTING_BILLINGOPTIONS__INVOICETOKENSECRETSALT`, `APPSETTING_IDENTITYSERVICEOPTIONS__ACCESSTOKENSECRET`, `APPSETTING_RESENDSERVICEOPTIONS__GLOBALAPIKEY`, `APPSETTING_STORAGETABLEOPTIONS__KEY` |

Set both [exchange variables](#invoicing-owned-mcp-oauth-in-test) for TEST. In
PROD they are optional as a pair.

The deployment, [TEST recovery rehearsal](../.github/workflows/invoice-recovery-rehearsal.yml)
and [production readiness check](../.github/workflows/registration-readiness.yml)
all look for the three Azure ID variables first. Each can fall back to a
same-named secret. With the three shared repository variables set, a second
copy as a secret is redundant for these workflows. Check any other consumers
and older runs before retiring it. Keep the OIDC trust configuration in Azure.

The current workflows no longer reference `CUSTOM_DOMAIN_CERTIFICATE_NAME`,
`DOCKERHUB_USERNAME` or `DOCKERHUB_TOKEN`. Check external automation before
retiring these older secrets. Keep `CUSTOM_DOMAIN_NAME` in each tier.
Names beginning with `APPSETTING_KV_` in the workflow are inputs to the
deployment hook. Store the production GitHub secrets under the names in
the table. Never remove the corresponding live Key Vault secrets.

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

### Choosing the assertion settings

Configure the following together for **each** tier. These values identify
the trusted authority and application for every eligible user of that app.

1. Set `IDENTITY_APPLICATION_ID` to the management group GUID used by
   the intended accounts. For an existing group check the second component
   of the Login partition and the corresponding Profile partition. For a
   new group choose the GUID before enrollment. A single group needs no
   `IDENTITY_ADDITIONAL_APPLICATION_IDS`. Do not restore an older pilot ID
   to satisfy an obsolete sign-in fixture. Restore or add an existing real
   group only after checking the intended Login, User, Profile and invoice
   Tenant together; see [existing accounts under another app](identity-business-binding.md#existing-account-under-another-logical-application).
2. Set `IDENTITY_ASSERTION_ISSUER` to the exact issuer used by that
   environment's Niobium.Identity signer. In [framework 5.0.0](https://github.com/niobium-nz/Niobium/blob/15f1f77b19f4880993d32459e706adbaa0ca22cc/Niobium.Platform.Identity/BearerTokenBuilder.cs#L76)
   the builder reads `AccessTokenIssuer` even for an RSA assertion.
   The [default](https://github.com/niobium-nz/Niobium/blob/15f1f77b19f4880993d32459e706adbaa0ca22cc/Niobium.Identity/Constants.cs)
   is `niobium.platform`. Confirm any override with the Identity operator.
   The Invoicing URL identifies the MCP issuer and serves a different purpose.
3. Obtain the matching **public** RSA key from that Identity deployment.
   Paste the multiline PEM into `IDENTITY_ASSERTION_PUBLIC_KEY` as a variable
   with real line breaks. Keep all private material in Identity. Validate
   the format locally with `openssl rsa -pubin -in identity-public.pem -noout`.
   This checks syntax only. Verify the key against the signer and exercise
   a signed assertion in TEST.

The [deployment helper](../scripts/deployment_identity.py) requires the issuer
and key whenever the primary application is configured, **even with MCP OAuth
disabled**. A legacy key elsewhere in the workflow cannot fill either input.
TEST also requires both exchange fields. In PROD set both for application
exchange or leave both blank if unused. Leaving exchange off does not disable
registration for a configured app.

## Invoicing-owned MCP OAuth in TEST

Use `https://test.api.invoicing.niobium.co.nz` and the exact resource
`https://test.api.invoicing.niobium.co.nz/mcp`. Use the shared inputs below
with TEST values. Configure both exchange fields for the deployed tests.
The service verifies assertions in TEST even if OAuth is off.

1. Check the Invoicing TEST managed identity against Identity TEST's client
   list and confirm read, write and any required role. Verify the selected
   Invoicing group against the existing TEST sign-ins and Profile partition.
2. Configure the confidential client, callback and independent keys.
   Set `MCP_OAUTH_ACCESS` last. Use `read-draft` to verify the four base tools.
   Keep `disabled` if the client or delivery protections are not ready.
3. Deploy a current eligible `feature/` revision under the
   [deployment rules](delivery-and-operations.md#deployment-authority).
   The setting persists across eligible pushes. There is no commit variable.
   Check the candidate's public discovery result, then the trusted runner's
   interactive result, then [connect ChatGPT](authentication-rollout.md#chatgpt-verification-before-cutover).
4. For settings-only changes to the current reviewed release, open **Azure
   Deployment → Run workflow** on `main`, choose `test` and leave the reserved
   incompatible-session option unchecked. The workflow selects the eligible
   current release itself. Do not replay an older workflow. Review the public
   `/health` commit and each test outcome. Disabled discovery is a separate test.

The additional default-off read-only signed ChatGPT TEST registration uses the
nonsecret `MCP_OAUTH_TEST_SIGNED_CHATGPT` setting. The [isolated signed-client
pilot guide](signed-chatgpt-client-test.md#supported-isolated-test-setup-and-operator-boundary)
owns its exact reviewed settings-only, discovery and separate private-client
procedure. Do not change the existing static client, signing reference, broader
permissions or PROD to qualify that pilot.

### Opt in to biller workflow permissions

During initial staging the publisher kept `MCP_OAUTH_WORKFLOW_PERMISSIONS`
unset in both tiers. A blank value still preserves the client's original
`read` or `read-draft` grant. Verify that main contains the compatible server
and the reviewed publisher pair using the
[reviewed release procedure](reviewed-release-activation.md).
Do not change required checks, approvals or trusted-runner provenance to
install these settings.

Once both parts are present, set the TEST environment variable to a
comma-separated subset of `directory,billees,issue` on the existing private
TEST plugin's registration via normal deployment. Each entry is independent.
For example, `directory` authorizes the client to request read-only discovery,
and `directory,issue` also authorizes a separate issuance grant. The publisher
validates this value before resolving the OAuth signing key or publishing,
canonicalizes it and passes the reviewed value to both TEST verification jobs. Confirm metadata, complete
a fresh sign-in with explicit scopes, and compare tool discovery and operations
in TEST using only synthetic records. For the complete test journey set all
three permissions in TEST. The trusted suite uses a newly registered biller
with no recipient email, verifies billee discovery and maintenance, previews
and issues without notification, retries without creating a second invoice,
and checks saved details and unchanged history after billee disablement.
Management-only receipts expose no directory details; a TEST-only legacy
profile replacement of the synthetic row must not remove the disablement.
It removes only version-checked synthetic rows after a settled outcome and
reports identifiers for any fixtures left after an uncertain operation.
Existing tokens do not gain access.

Define the variable in the appropriate environment only, not at repository or
organization level. The owner approved the separate PROD opt-in following
deployed TEST acceptance: directory/billee access can be installed first;
issue requires the compatible reviewed writer and Portal reader. The former
MCP-only scoped placement from [#120](https://github.com/niobium-nz/Niobium.Invoicing/issues/120)
is historical; the restored contract uses original new invoice keys and
keeps historical scoped readers.
Automated PROD tests remain read-only. To withdraw authorization or
roll back to a server that does not support these scopes, first clear the
variable (or remove the affected scope) and redeploy TEST using the approved
publisher; existing access tokens expire on their original schedule and
refresh cannot retain removed scopes. Do not manually edit Function App
settings: normal deployment reconciles the client settings with GitHub
environment configuration.

## Production MCP OAuth

Use the same names in TEST and PROD with separate values. In PROD keep
interactive biller OAuth disabled until sign-in, user enrollment, Profile permissions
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
| `MCP_OAUTH_WORKFLOW_PERMISSIONS` | Variable | Optional, blank by default. Comma-separated subset of `directory,billees,issue` for the configured client. Requires an enabled base access mode and a deployed server that supports these permissions. |
| `MCP_OAUTH_CLIENT_ID` | Variable | Dedicated confidential client identifier for this ChatGPT plugin |
| `MCP_OAUTH_CALLBACK` | Variable | Exact HTTPS ChatGPT callback copied from this plugin |
| `MCP_OAUTH_CLIENT_SECRET` | Secret | Same random secret used by ChatGPT, 32–512 printable ASCII characters without spaces |
| `MCP_OAUTH_SIGNING_KEY` | Secret | Separate random Base64 key decoding to at least 32 bytes |

Use a client ID of 1–128 ASCII letters, digits or `._~-`. Copy the exact
HTTPS callback on `chatgpt.com` without a wildcard or fragment. Keep the
[signing credentials](#runner-inputs-versus-service-configuration) independent.
The app receives a SHA-256 digest of the client secret and a versioned
Key Vault reference for the signing key. Rotating the client secret
requires redeployment and updating the plugin's protected client credentials.
Changing the signing key invalidates existing access tokens after deployment.
Select `disabled` and redeploy to turn off interactive access. Keep transaction
cleanup running. [Production deployment](delivery-and-operations.md#production-mcp-oauth)
· [ChatGPT setup](authentication-rollout.md#production-chatgpt-connection)

### Environment readiness

Open [Environment readiness](../.github/workflows/registration-readiness.yml)
in **Actions**, choose **Run workflow** on current main and select TEST
(default) or PROD. No developer computer, local script, sign-in fixture
or secret entry is needed. A successful authenticated Azure Deployment
also triggers the matching tier's check: TEST requires the two successful
deployed suites and exact protected status; PROD requires the successful
read-only production job **and its exact completed verification step**, plus the exact merged revision. A supported manual
current-main redeploy also requires its reviewed-source validation and exact
tier-specific acceptance job and current attempt. No diagnostic executes the
triggering feature code. The workflow runs only
its reviewed current-main diagnostic code, not code or artifacts from
the triggering feature branch.

The check prints a stage, observed source commit/wire version and a
sanitized summary of independent phases. It verifies the selected Azure
subscription and tenant, canonical Function hostname bindings and actual
same-tier Table endpoints before evaluating route settings.

The App Service list-settings API returns the complete settings response
to Azure CLI; the CLI projects setting names and an allowlist of
nonsecret values before Python receives them. This is **not** a truly
metadata-only API or a read-only credential. The job uses the existing
protected deployment identity for read operations, does not export the
full configuration or retain secret values in reports, and never runs
an app-settings mutation or a Key Vault secret retrieval. A genuinely
metadata-only external configuration attestation would need a separate
provider-owned allowlisted receipt.

1. CI registration and reference-invoice **presence flags only**. Public
   Actions step logs may expose environment values, so no raw fixture
   coordinates, management-group values, issuer, public key or exchange
   variables are passed to this diagnostic. The fixture flag accepts a complete
   same-tier masked secret pair (staged private release verification) or the
   existing complete variable pair during transition; it never prints either
   value or combines incomplete pairs. It validates the actual selected
   tier's deployed registration structure privately, including contiguous,
   unique application GUIDs, exchange client/resource consistency, RSA public
   key format, same-tier route and absence of retired authorization setting
   names. This is not exact equality with current GitHub variable values.
   The authenticated publisher verifies the projected groups/exchange setting
   readback at deployment; its independent invoice integration verifies the
   existing fixture and token. A subsequent CI variable edit must be deployed
   and verified through that workflow, not treated as proven by readiness.
2. The same-tier Profile origin, Table account and SDK override, resource
   application and actual Invoicing assigned managed identity against
   Identity's deployed Profile caller policy. The reviewed infrastructure
   attaches both system-assigned and user-assigned identities. TEST pins
   its workload client explicitly, while PROD preserves its existing
   selection; attachment/registry metadata does not prove which token
   caller PROD uses if that selector is absent. An additional Entra role
   requirement is reported for the Identity operator to verify. It never
   reads a Profile row, signs in, or broadens access to satisfy the check.
3. The provider's configured assertion issuer and matching direct public
   PEM in both TEST and PROD. Identity and Invoicing use the same
   `IdentityServiceOptions__IdTokenPublicKey` setting name within each
   tier and independently generated signing material between tiers.
   A missing, malformed, referenced or mismatched public verifier fails
   readiness. Compare only the normalized ordinary public PEM values,
   never a private key or passcode; this does not prove actual signing.
   The trusted deployed assertion tests remain independent runtime evidence.
4. [Key Vault reference resolution](https://learn.microsoft.com/en-us/rest/api/appservice/web-apps/get-app-settings-key-vault-references?view=rest-appservice-2024-11-01)
   through App Service's ARM status API. In both tiers Identity requires
   resolved `IdentityServiceOptions__IdTokenPrivateKey` and
   `IdentityServiceOptions__IdTokenPrivateKeyPasscode` references in the
   correct tier; the public PEM is an ordinary setting, not a reference.
   Secret values, versions, reference details and signing material are
   never collected in the report.
5. **PROD only**: verify Identity's actual `AzureWebJobsStorage:clientId`
   selects the exact attached UAI, its direct or inherited unconditional
   Service Bus Data Sender or Data Owner role on the selected Notification
   `notifycommand` queue, then verify the Notification ARM storage resource ID
   in the selected subscription and its canonical Table and Blob endpoints
   before reading each deployed registered application's existing
   [EmailVerification template](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/email-registration.md#production-delivery).
   The app GUID selects the exact `Template` row and referenced body only.
   It checks the sender, name, safe subject and both
   `{{VERIFICATIONCODE}}` and `{{VALIDITYMINUTES}}` placeholders without
   sending mail or publishing a message. TEST Identity intentionally uses
   synthetic Login inspection and never calls Notification or Resend; sender
   and template checks are not applicable, not missing permissions.

A permission-denied template **row** check is distinct from a **body**
failure or missing resource. The same applies to Identity/Notification
metadata and Key Vault reference access. Denied inspection cannot establish
a missing dependency. If a role is really missing, grant only the
specified same-tier read permission to the existing deployment identity;
do not add broader roles just to make the diagnostic pass. The workflow
does not edit settings or roles. If the running source revision changed
during inspection, the report explicitly says it is unverified: rerun the
same workflow for the current release. Read-only metadata and template
checks do not replace the full tested deployment, verify actual mail
delivery, or certify every external entitlement.

## Invoice terminology and dependency mapping

Use **biller** for the invoice issuer in Invoicing-owned configuration, documentation and tests, including tests of its integration with Notification. Keep the GitHub settings and the runner mappings above separate.

Notification is an independent shared service. Invoicing maps its biller to Notification's established `Tenant` field and supplies its channel/template parameters at the caller boundary. Notification renders and sends the generic request; it must not know invoice business rules or require Invoicing's test configuration. Invoicing's management-group tenant is a separate identity.

Invoice-specific end-to-end checks belong in this repository and use the configured biller, recipient and real Notification service through its established contract. Notification owns its generic sender/template/recipient tests in its own existing test resources. Its tests must not read a consumer's `Invoice` template to discover a sender or require invoice/biller identifiers.

GitHub environment settings are **repository scoped**, but scope alone is not a reason to duplicate a consumer's fixtures into a shared service. Keep the invoice settings above in Invoicing. An approved mailbox may separately be used as a generic Notification test recipient, with explicit service-owned configuration and no dependency on invoice data. The same environment name or a reusable workflow does not automatically share settings. Do not infer a new sender, recipient or cross-service fixture obligation from missing configuration.

## Production read-only verification

The normal reviewed production release and current-release redeploy both use
the protected read-only fixture verifier. Configure the existing designated
invoice's `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` as the matching masked
**prod environment secrets**, not public workflow inputs. Keep the existing
`TEST_INVOICE_TOKEN` fallback secret while the automated path is being
qualified.

The verifier first attempts to resolve the existing fixture credential from
only the configured invoice using the existing authorized same-tier read
identity. No operator copying is required for successful lookup. It falls back
only to the existing configured credential for a lookup failure allowed by
[`resolve`](../scripts/read-only-fixture.py), including no saved fixture token.
A wrong environment or inconsistent configuration fails closed. The
report records the credential-source category, not the token or invoice
content. A successful five-check readback using the fallback is not proof
that automatic retrieval succeeded. The [first actual activated PROD release](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51897975489)
reported existing configured credential fallback with lookup permission denied,
and all five read-only checks passed. Keep the existing fallback until the separate
approved minimal reader scope and actual stored-credential repeat are verified.

The five required GET-only checks remain: exact running release, a missing
invoice, a missing link token, successful HTML for the designated existing
invoice and rejection of a wrong token. Do not fabricate a credential,
generate a new production invoice/link, alter an existing token, send email
or invoke debug operations to pass verification.

### Recovering a deleted production token

Do not recover an existing credential manually merely because the masked
fallback was lost. Run the reviewed current-release verification and inspect
its sanitized fixture-source and failure category. If the designated invoice
has no saved credential or the existing scoped lookup is not available,
establish the exact approved fixture and narrowly required read permission
through the normal operational process. Do not enlarge access or switch
fixtures silently. The fallback stays in the protected environment until
successful automated retrieval and any separately approved retirement;
unnecessary duplicate public variable copies are not needed by the active
production verifier. Neither fixture values nor their raw link credentials
belong in chat, shell history, dispatch inputs, logs or artifacts.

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

When a setting's owner, consumer or scope changes, update this inventory,
the [workflow tests](../scripts/test_environment_settings.py) and relevant
[agent guidance](../AGENTS.md). Record verification in the normal PR and
delivery checkpoint. Follow the [delivery process](delivery-and-operations.md)
for documentation changes too.

## Application tables and item placement

[Application provisioning](../infra/main.bicep) always adds `InvoiceDraft`,
`BilleeDisablement`, `InvoiceIssueOperation`, `BillerInvoiceItem`, `BillerHome`
and `InvoiceVisualLink`, even with a `STORAGE_TABLE_NAMES` override.
It also includes `OAuthTransaction` when transaction cleanup is enabled.
Preserve the other required [configured tables](../infra/main.bicepparam)
when supplying an override.

The currently deployed historical writer uses `BillingOptions__UseBillerScopedItemsForNewInvoices`
for the TEST ordinary pilot and selects scoped new MCP issuance until a separately accepted restoration.
The 28 December restoration supersedes that design: no new tier-specific
layout option is needed, and the planned restored application must create new invoices
in the original layout regardless of the old flag. Existing scoped records
and their table remain for compatibility. The active predecessor publisher still checks this historical setting.
The prepared replacement preserves the fixed-tier compiler and pre-mutation
readback checks; it never requests an owner-supplied layout variable. Leave
current environments unchanged until a separately reviewed release transition. No new declaration is requested.
[MCP configuration](invoice-mcp.md) · [Original layout and release gates](invoice-item-isolation.md#staged-rollout-and-rollback)

## Notification receipt consumer

The test and production deployments use the existing
`NotificationQueueOptions__fullyQualifiedNamespace` in each environment.
`infra/main.bicep` supplies the connection's managed-identity settings and
provisions the `InvoiceNotificationDelivery` table. Include that table in
any explicit `STORAGE_TABLE_NAMES` override.

Notification provisions `notificationdeliveryevent-invoicing` and
`notificationsubmissionfailureevent-invoicing` before the corresponding
listeners start. The [application template](../infra/main.bicep) scopes
the managed identity's Service Bus Data Receiver grants to those queues.
Its deployment identity needs authority to deploy the grants in the
same-tier Notification resource group. See [delivery and failure receipts](invoice-lifecycle.md#provider-delivery-receipts).
For local Functions startup without that connection, set
both `AzureWebJobs.InvoiceNotificationDeliveryConsumer.Disabled` and
`AzureWebJobs.InvoiceNotificationFailureConsumer.Disabled` to `true` in the
local settings file.
