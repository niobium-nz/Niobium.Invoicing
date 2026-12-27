# Configuration and local development

For local checks, use the commands below and the [loopback integration guide](integration-tests.md#run-locally).
Before changing deployment inputs, check the [environment inventory](environment-configuration.md),
[provisioning flow](delivery-and-operations.md#provisioning-and-settings-flow) and
[Profile routing](identity-profile-environments.md). The named builds below
record historical results. Verify the current revision independently.

## Toolchain and safe commands

The solution and separate deployed-test project target net10.0. Server is
Functions v4 isolated with ASP.NET integration. The repository requests SDK
10.0.100 with `latestFeature` roll-forward and selects Microsoft.Testing.Platform.
The clean-cache check used Debian 13 x64, .NET SDK 10.0.403 with runtime
10.0.14, and Azurite Table 3.37.0. Culture and timezone formatting require
appropriate system globalization data. [SDK configuration](../global.json)

The local HTTP smoke test uses Azure Functions Core Tools v4, Azurite, Python
and OpenSSL alongside the .NET SDK. Azure provisioning requires Azure
Developer CLI, Azure CLI, PowerShell for the tracked hooks, and authorized
Azure access. [Functions local-development prerequisites](https://learn.microsoft.com/azure/azure-functions/functions-run-local) ·
[azd installation](https://learn.microsoft.com/azure/developer/azure-developer-cli/install-azd)

No repository `NuGet.Config`, central package/build files or lockfile is tracked. Package versions are in csproj files; resolved graph/provenance is in [integration](niobium-integration.md). External feed configuration can affect restore. No new feeds/dependencies were installed for documentation.

| Command from repository root | Status and prerequisites |
| --- | --- |
| `dotnet --info` | Verified SDK/runtime above. Ensure matching SDK is on PATH. |
| `dotnet restore Niobium.Invoicing.slnx` | Verified from empty caches with access to NuGet.org. Use the isolated restore below to confirm the effective source and cache. |
| `dotnet build Niobium.Invoicing.slnx --configuration Release --no-restore --nologo` | Verified after the clean restore. Builds the Contracts package locally. The Functions SDK also restores generated WorkerExtensions. |
| `dotnet test --project src/Niobium.Invoicing.Core.Tests/Niobium.Invoicing.Core.Tests.csproj --configuration Release --no-build --no-restore` | Verified with Microsoft.Testing.Platform. All 316 Core cases passed in the clean-cache check. |
| `git diff --check` | Verified documentation hygiene check. |
| Local Functions HTTP smoke test | Verified startup and authorization with synthetic credentials and Azurite host storage. [Local host commands](integration-tests.md#local-functions-http-smoke-test) |
| `azd package`, `azd provision`, `azd deploy` / provisioning scripts | Feature pushes now run these in the authorized test workflow. Provision/deploy have cloud/file/secret side effects; other environments still require authorization. See [delivery](delivery-and-operations.md). |

In the discovery workspace, a reviewed `/workspace/.niobium-tools/env.sh` supplied PATH/cache/telemetry settings. It is environment-specific and is not a repository prerequisite. See [validation](discovery/validation.md) for exact recorded commands.

## Clean-cache verification

For the normal operator path, use the hosted [Functions-host local smoke](https://github.com/niobium-nz/Niobium.Invoicing/actions/workflows/functions-local-smoke.yml) workflow with its default `clean_cache` input. It selects the source revision, isolates NuGet caches, builds both Release projects and executes the actual loopback Functions diagnostic. No local tooling or deployment environment is required. The commands below document the optional developer reproduction of the earlier clean-cache verification. See [hosted/local smoke details](integration-tests.md#local-functions-http-smoke-test).

Commit `fe14b58dcc0851557e9c9ba7c4072ac41dfb28b6` restored and built the
solution and deployed-test project in a fresh checkout. All seven resolved
package graphs, including WorkerExtensions, used the empty-at-start package
directory and NuGet.org. Their package IDs, versions and SHA-512 hashes
matched the previous cached build. NuGet reported NU1603 and selected
`Niobium.Messaging.ServiceBus` 4.2.66 because the dependency's minimum
version 4.2.0 was unavailable. Both Release builds passed.

To reproduce the restore and build, use a fresh checkout of the revision
being verified, with empty build output and intermediate directories. Run
in a disposable shell with a compatible .NET SDK on PATH.

```sh
set -e
niobium_restore_root=$(mktemp -d)
export NUGET_PACKAGES="$niobium_restore_root/packages"
export NUGET_HTTP_CACHE_PATH="$niobium_restore_root/http-cache"
export NUGET_PLUGINS_CACHE_PATH="$niobium_restore_root/plugin-cache"
export NUGET_SCRATCH="$niobium_restore_root/nuget-scratch"
export DOTNET_CLI_HOME="$niobium_restore_root/dotnet-cli"
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_CLI_TELEMETRY_OPTOUT=1
mkdir -p "$NUGET_PACKAGES" "$NUGET_HTTP_CACHE_PATH" "$NUGET_PLUGINS_CACHE_PATH" \
  "$NUGET_SCRATCH" "$DOTNET_CLI_HOME"
cat > "$niobium_restore_root/NuGet.Config" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <fallbackPackageFolders>
    <clear />
  </fallbackPackageFolders>
</configuration>
XML
niobium_deployed_tests=src/Niobium.Invoicing.Deployment.Tests/Niobium.Invoicing.Deployment.Tests.csproj
dotnet restore Niobium.Invoicing.slnx --configfile "$niobium_restore_root/NuGet.Config" --no-http-cache --nologo
dotnet restore "$niobium_deployed_tests" --configfile "$niobium_restore_root/NuGet.Config" --no-http-cache --nologo
dotnet build Niobium.Invoicing.slnx --configuration Release --no-restore --nologo \
  -p:RestoreConfigFile="$niobium_restore_root/NuGet.Config"
dotnet build "$niobium_deployed_tests" --configuration Release --no-restore --nologo \
  -p:RestoreConfigFile="$niobium_restore_root/NuGet.Config"
```

Those historical binaries passed 316 Core cases, 215 component and loopback
Table cases, and four focused recovery-handoff cases, all with zero skips.
The component tests used a disposable local Azurite Table process.
[Local integration tests](integration-tests.md#run-locally)

## Configuration sources and precedence

Application startup uses `FunctionsApplication.CreateBuilder`; there is no custom JSON loader or provider-order override. Options bind from `IConfiguration` sections in `AddInvoicing`, `AddCore` and matched framework modules. Standard .NET environment keys use `__` for `:`. A complete effective provider list and deployed overrides were not captured, so do not infer a live value from a checked-in example.

Known precedence within inspected code:

- Niobium environment classification reads `AZURE_FUNCTIONS_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`; development/dev/local enable its development behavior, test/staging are preproduction rather than development. Profile HTTP resilience setup separately uses `builder.Environment.IsDevelopment()`.
- Storage client endpoint uses `StorageTableOptions:FullyQualifiedDomainName` or `AzureWebJobsStorage:tableServiceUri`. Direct server operations use identity credentials; the table SAS issuer additionally needs the storage key. Resource-entitlement hostname resolution is a distinct framework path with unverified edge behavior; do not assume client fallback proves `/rsas` works.
- Notification broker binds its own `NotificationQueueOptions`; the generic messaging path binds `ServiceBusOptions`. Their namespace fallback is `AzureWebJobsServiceBus:fullyQualifiedNamespace`. Managed-identity selection in the matched broker reads `AzureWebJobsStorage:clientId`.
- `SetAppSettings.ps1` collects runner `APPSETTING_` variables and strips that prefix when generating the Bicep parameter. For `KV_` settings it passes only the name and an empty placeholder. The Function App module builds Key Vault references from those names; the postprovision hook reads the actual secret values directly from the runner. See the owner-confirmed [infrastructure composition and settings flow](delivery-and-operations.md#provisioning-and-settings-flow) before changing or invoking these scripts.

For `test`, the workflow's existing `scripts/test-resources.py configure` step reads the current data-account key and exports masked `APPSETTING_KV_STORAGETABLEOPTIONS__KEY`. The generic hooks populate the existing vault's `STORAGETABLEOPTIONS--KEY` secret and configure its reference on the host; the key never becomes a Bicep parameter value. The reusable Function App module has no test-specific signing configuration. This runtime setting is needed for the pinned framework's SAS issuer; managed identity still handles ordinary Table I/O. Production retains its existing `APPSETTING_STORAGETABLEOPTIONS__KEY` GitHub environment secret and workflow projection. Do not print either signing key or issued SAS credentials.

This corrects PR #11's special-case infrastructure wiring while preserving its SAS boundary tests. Runtime signing, runner fixture credentials and issued SAS credentials are explained separately in the [delivery guide](delivery-and-operations.md#table-sas-configuration). The secret hook refreshes Function App Key Vault references after all writes succeed, before code deployment, so cached credentials do not survive a changed secret. It needs the `functionAppName` Bicep output, `AZURE_RESOURCE_GROUP` and the deployment identity's existing app-management permissions. The Python tooling suite invokes PowerShell to verify generic parameter generation, cleanup, secret-write/refresh ordering and fail-closed behavior using synthetic values and a process-local fake CLI, with no cloud calls.

No `local.settings.json` is tracked. The project copies one to output when supplied and excludes it from publish. A UserSecretsId is declared, but no application-specific secret-loading code or local secret contents were inspected. The tracked `.azure/dev/.env` contains owner-confirmed examples and mixed assignment styles; it is not a validated runnable setup recipe.

## Runtime configuration catalog

Verify framework defaults against the resolved version for the current build. Names below use `:`. Environment equivalents use `__`. “Required” means needed by the indicated path, not necessarily validated at startup. Defaults are source defaults, not confirmed deployed values. Secret values are never shown.

| Key / section members | Consumer and purpose | Required / default | Secret? |
| --- | --- | --- | --- |
| `BillingOptions:InvoiceTokenSecretSalt` | Legacy v2 link-token derivation on freeze | Use a high-entropy secret when issuing new legacy tokens. No default or startup validation. Saved-token validation/reuse does not depend on this value. | Yes |
| `BillingOptions:UseBillerScopedItemsForNewInvoices` | [Historical deployed ABI1 placement](environment-configuration.md#application-tables-and-item-placement) | Existing TEST true / PROD false; legacy MCP writer independently selected scoped lines. Withdrawn as new-write policy; preserve current setting through verifier preparation, no new configuration declaration. Planned restored writer uses original keys. | No |
| `BillingOptions:RecipientLinkKeyVersion` | Select the managed signing key when creating a credential | Defaults to 1. Keep keys required for existing links | No |
| `BillingOptions:ManagedRecipientLinksEnabled`, `ManagedRecipientLinkBillerAllowlist` | Select [managed issuance](invoice-recipient-links.md#policy-for-new-links) on freeze. The optional biller list affects only link issuance. | TEST enabled, production activation separate | No |
| `BillingOptions:RecipientLinkSigningSecrets:<version>` | Derive managed credentials and reproduce eligible retries | Independent [Key Vault secret](delivery-and-operations.md#managed-recipient-link-signing-in-test) per version and tier | Yes |
| `BillingOptions:GetInvoiceEndpoint` | InvoiceDomain notification URL base | Required for useful links; no default | No |
| `IdentityServiceOptions:IDTokenPublicKey` | RSA verification of Identity assertions | Required in this verifier configuration | Public key; redact examples |
| `IdentityServiceOptions:AccessTokenSecret` | Access token signing/verification | Required for this server path; no default | Yes |
| `IdentityServiceOptions:IDTokenIssuer` | Exact Identity issuer for this environment | Required for user flows | No |
| `InvoiceIdentityOptions:Applications` | Registry of logical app GUIDs used for assertion audience, group and Profile partition | Empty disables enrollment and exchange. OAuth requires at least one entry | No |
| `InvoiceIdentityOptions:ExchangeResource` | Application API resource for `POST /token` | Requires a registered exchange client. Separate from the MCP resource | No |
| `InvoiceMcpOAuthOptions:Enabled` | Browser sign-in and discovery | Disabled by default. See [OAuth settings](environment-configuration.md#production-mcp-oauth) | No |
| `InvoiceMcpOAuthOptions:SigningKey` | MCP token signing | Versioned Key Vault reference while enabled | Yes |
| `IdentityServiceOptions:AccessTokenAudience`, `AccessTokenIssuer` | Access-token scope/issuer | Same framework defaults; environment-specific workflow overrides | No |
| `IdentityServiceOptions:TokenValidity` | Access-token lifetime | 8 hours | No |
| `IdentityServiceOptions:DefaultRole` | Base entitlement role | `User` | No |
| `IdentityServiceOptions:AccessTokenEndpoint`, `ResourceTokenEndpoint` | Middleware path matching | `token` for [POST exchange](identity-business-binding.md#application-exchange), `rsas` for resource grants. Keep the configured routes aligned with Functions bindings | No |
| `IdentityServiceOptions:IDTokenEndpoint` | Shared identity option | `auth`; no ID-token issuing route registered here | No |
| `IdentityServiceOptions:IDTokenPrivateKey`, `IDTokenPrivateKeyPasscode` | Shared issuer-side options | Optional; no requirement to provision a private signing key for this app's ID-token verification | Yes |
| `StorageTableOptions:FullyQualifiedDomainName` | Table endpoint / entitlement configuration | Client fallback to AzureWebJobsStorage table URI; verify resource path separately | No |
| `StorageTableOptions:Key` | Table SAS signing | Required for resource SAS, not used by direct identity-based table I/O | Yes |
| `StorageTableOptions:MaxRetries`, `MaxDelay` | Azure table retry options | 5; 5 seconds maximum delay | No |
| `StorageTableOptions:ConnectionIdleTimeout` | Assigned to table client Retry.NetworkTimeout | Null leaves SDK default; name is not the applied SDK property | No |
| `StorageTableOptions:EnableInteractiveIdentity` | DefaultAzureCredential interactive option | False; platform post-configures true in development | No |
| `ProfileOptions:ProfileServiceHost` | External profile HTTP base URL | Required, normalized by Validate | No |
| `ProfileOptions:ProfileServiceEndpoint` | Profile route prefix | `profile`, normalized with leading slash | No |
| `ProfileOptions:ProfileAppID` | Entra scope `api://<Profile API resource GUID>/.default`. See [identifier roles](identity-profile-environments.md#which-ids-belong-where) | Required for selected service-principal implementation | Identifier, not secret |
| `ProfileOptions:TestMode` | Profile credential interactive allowance | False; distinct from host development flag | No |
| `NotificationQueueOptions:FullyQualifiedNamespace` | Destination Notification namespace | Needed for external notification routing; source fallback exists | No |
| `ServiceBusOptions:FullyQualifiedNamespace` | Generic framework queue namespace | Fallback to AzureWebJobsServiceBus namespace | No |
| Both queue sections: `EnableInteractiveIdentity`, `UseWebSocket` | Credential allowance and transport choice | False; generic section post-configures interactive mode in development | No |
| Both queue sections: `MaxRetries`, `MaxDelay`, `ConnectionIdleTimeout` | SDK send/receive retry options | 5; 5 seconds; nullable timeout | No |
| Both queue sections: `Keys` | Shared option for Service Bus resource-signature keys | Not consumed by the selected outgoing broker; Service Bus resource-token support is not registered here | Yes |
| `AzureWebJobsServiceBus:fullyQualifiedNamespace`, `credential`, `clientId` | Functions incoming queue connection | Injected by Bicep; managed identity | Namespace/identity IDs not secrets |
| `AzureWebJobsStorage:blobServiceUri`, `tableServiceUri`, `credential`, `clientId` | Host storage and framework table/identity fallbacks | Injected by Bicep | Endpoints/identity IDs not secrets |
| `AZURE_FUNCTIONS_ENVIRONMENT`, `ASPNETCORE_ENVIRONMENT` | Environment selection | First takes precedence in Niobium helper; Bicep injects environment name | No |
| `SERVICE_NAME`, `SERVICE_VERSION` | OpenTelemetry resource identity | `unknown-service`, `1.0.0-prerelease` | No |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Optional OTLP exporter | Unset disables that exporter path | Endpoint may be sensitive operational metadata |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Optional Azure Monitor exporter | Unset skips corresponding framework branch | Treat as protected configuration |
| `APPLICATIONINSIGHTS_AUTHENTICATION_STRING` | App Insights AAD identity | Bicep builds from managed identity | Identifier/configuration; no key shown |
| `AzureFunctionsJobHost:logging:logLevel:default` | Host logging | Bicep sets Information | No |

Evidence: [BillingOptions](../src/Niobium.Invoicing.Core/Options/BillingOptions.cs), [NotificationQueueOptions](../src/Niobium.Invoicing.Server/NotificationQueueOptions.cs), and pinned option/client/registration sources in [integration](niobium-integration.md).

## Deployment inputs and environment differences

For the existing test biller, approved recipient and production read-only invoice fixture, use the [GitHub environment configuration inventory](environment-configuration.md). It records stored names, variable/secret kinds, runner mappings and repository scope. These fixture inputs are separate from the runtime settings above; reuse them instead of requesting replacement identities.

| Input | Purpose / default |
| --- | --- |
| `AZURE_ENV_NAME` | Required by [main.bicepparam](../infra/main.bicepparam). Use a registered environment with an exact [Profile origin](../src/Niobium.Invoicing.Server/profile-environments.json). No cloud fallback |
| `APP_SHORT_NAME` | Resource prefix, default `niobiuminvoicing` |
| `CUSTOM_DOMAIN_NAME` | Template default empty. The reviewed publisher requires the exact tier hostname even with OAuth disabled |
| `SERVICE_BUS_QUEUE_NAMES` | Comma-separated queues; default `issueinvoicecommand` |
| `IS_INTERACTIVE_DEPLOYER` | RBAC principal type; default true, workflow false |
| `AZURE_LOCATION`, `AZURE_RESOURCE_GROUP`, `AZURE_SUBSCRIPTION_ID`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` | azd/Azure login and target selection; protected identifiers, no values reproduced |
| `APPSETTING_*`, `APPSETTING_KV_*`, output `keyVaultName` | App-setting and secret provisioning pipeline; values may be secret |
| GitHub vars `MAJOR_VERSION`, `MINOR_VERSION` | Combined with workflow run number for build/package versions |
| GitHub secret `NUGET_USER` | NuGet OIDC publishing identity; returned API key is secret |

Test/prod vary service identity/version, token audience/issuer, invoice URL, Notification namespace and secret sources. Owner confirms separate resource groups/prefixes; actual deployed values were not queried. A `ResendServiceOptions:GlobalAPIKey` secret is projected by the production workflow, but no Resend consumer is registered in this application's source; do not treat it as a required Invoicing runtime setting.

## Isolated development and troubleshooting

Use the [local Functions HTTP smoke test](integration-tests.md#local-functions-http-smoke-test)
for the worker, HTTP bindings and authorization. The smoke test starts only
the selected HTTP Functions with synthetic settings and deletes its temporary
data when it exits normally. End-to-end local issuance and delivery still
need isolated Identity, Profile, application Table and Service Bus settings
with owned biller and billee records.

Debug pure flows through the unit tests first. Missing profile audience/host can fail retrieval; invalid culture/IANA timezone or unsupported display currency can fail rendering; missing template resource fails domain rendering; absent restore assets fail `--no-restore` builds. Microsoft.Testing.Platform uses `--project`/`--solution`, not arbitrary legacy VSTest switches. An empty recipient intentionally skips notification. A successful development broker call does not prove a message was sent. Record concrete failures before proposing setup or runtime changes.
