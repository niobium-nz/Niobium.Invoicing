# Niobium integration

<a id="rule-dependencies"></a>

<!-- rule:dependencies -->
Keep Niobium dependencies as published packages. Verify each consuming project's declared and resolved versions, then inspect the corresponding source commit before changing inherited behavior. Preserve key, serialization and cancellation semantics. Treat the framework as read-only unless separately authorized. Recheck the integration contracts and regenerate the interface inventory on upgrades.
<!-- /rule -->

## Current dependencies

See [direct references and the resolved Server graph](interfaces/release-contracts.md#niobium-packages).
The installed NuGet metadata identifies [5.0.160](https://github.com/niobium-nz/Niobium/tree/319b090d11a345e296048686d3c9f8630986add6),
[5.0.164](https://github.com/niobium-nz/Niobium/tree/8f4a8d7c1a6fdd1eb5e066e6c91f166209e45087),
[5.0.169](https://github.com/niobium-nz/Niobium/tree/665f6939d733d34b7f75e57cd858a73d11df641f),
[5.0.178](https://github.com/niobium-nz/Niobium/tree/152ec113e6c434f7e16af75e2411b016dd0d979f),
[5.0.182](https://github.com/niobium-nz/Niobium/tree/398a6c511eaf6dfcf256d30ff4d2c5cb75c51fb5),
[5.0.186](https://github.com/niobium-nz/Niobium/tree/37df11aa1eead000d4785fcd75a90dbe0960275d),
[5.0.188](https://github.com/niobium-nz/Niobium/tree/d78aac0ad3229d58afe621d2ca1a51a340cd3ed6),
[5.0.199](https://github.com/niobium-nz/Niobium/tree/51614dc9a50112929514847008074d13414b3716)
and [Notification.Contracts 2.0.26](https://github.com/niobium-nz/Niobium.Notification/tree/f7376907c25a614e05fddcb8f79beccb58af964a).
Use [application exchange](identity-business-binding.md#application-exchange),
[receipt handling](invoice-lifecycle.md#provider-delivery-receipts) and
[item grants](invoice-item-isolation.md#compatible-key-and-access) for current behavior.

## Storage package compatibility baseline (#158)

The signed [shared StorageTable release 5.0.182](https://github.com/niobium-nz/Niobium/pull/62)
([shared acceptance](https://github.com/niobium-nz/Niobium/issues/61#issuecomment-8153261696))
updates the point-read semantics for callers that explicitly opt in. This consumer
baseline selects Database.StorageTable 5.0.182 in Core and Platform.StorageTable
5.0.182 in Server, including its required Platform.Identity 5.0.178 floor.
Platform.StorageTable and Platform.Identity authored code is unchanged from the
previous selected source; their corresponding source-module differences are
README only. The Database.StorageTable change is confined to the explicit
`ReportSemanticFailures` point-read branch and its failure classification.
The default option, existing retry path and legacy mutation behavior remain.

The exact current and candidate project references were restored separately with
NuGet.org repository-signature trust required. Contracts resolves 40 packages
unchanged; Core 52 and Operations 53 each change only Database.StorageTable;
Server 87 changes exactly these three package versions, with its existing
runtime-pack selection preserved. The identical new [legacy compatibility
fixture](integration-tests.md#legacy-storage-package-compatibility) passed
11/11 local cases with both the previous and selected signed packages. It tests
ordinary nullable 404 including the previous missing-infrastructure result,
actual value/ETag, non-missing read errors and conditional update outcomes.
The fixture deliberately preserves the prior legacy behavior, including its
limitations; it does not treat a lost/uncertain write as confirmed, or qualify
new semantic callers. Its private registration/options check does not establish
which options are effective on a deployed host.

This package-and-fixture source baseline changes no semantic-mode setting,
application domain exception mapping, application/role/credential binding,
shared adapter registration or writer. No actual provider is exercised. Its
compatibility claim is limited to the existing legacy/default-off behavior;
confirm the intended existing setting is still false before qualification and
do not deploy this as a legacy-only baseline if the effective mode is true or
uncertain. The real whole-host #158 acceptance still needs coordinated typed
consumer migration, reviewed effective mode and package/configuration/readback/
rollback compatibility plus ordinary exact TEST and release qualification. Do
not enable semantic mode or infer actual host acceptance from this local proof. See the current [provider failure boundary](architecture.md)
and [deployed suites](integration-tests.md#deployed-test-environment-suite).

## Shared Identity client package preparation

The [published shared 5.0.199 release](https://github.com/niobium-nz/Niobium/pull/69#issuecomment-8216159182)
prepares the consumer dependency for [Identity #45](https://github.com/niobium-nz/Niobium.Identity/issues/45).
Invoicing Server uses Channel.Identity 5.0.199, whose signed manifest
requires Channel 5.0.178 and Identity 5.0.188. Align Core's direct Identity
reference to the same actually resolved Server version. The .188 Identity
source adds the typed app login request types; the shared Channel .178
source change is documentation-only, and the legacy assertion transport
refactors its single bearer-candidate parsing without changing its grammar.
The existing Platform.Identity .178 and Profile/StorageTable dependencies
remain selected. Package graph compatibility is verified separately, not
assumed from the version numbers.

This dependency preparation does not itself select the held typed app login
route. The existing [MCP login adapter](../src/Niobium.Invoicing.Server/InvoiceMcpIdentityLogin.cs),
Operations sign-in, application exchange, legacy email challenge and
business registration still use their current contracts. The coordinated
server/consumer switch and fresh TEST acceptance are separate.

On 31 December 2026 the unchanged baseline and this candidate both restored
and built the whole local Release solution with the official .NET SDK
10.0.405, producing the same two existing test-analyzer warnings and no
errors. The restored Server graph changes only Channel, Channel.Identity
and Identity package resolutions. All three exact newly resolved artifacts
passed `dotnet nuget verify --all`; the isolated simulated package-provenance
and wire-descriptor tests passed 12/12 and 9/9. The table in the compiled
interface inventory is derived from the actual restored assets. The local full
compiled contract export requires Microsoft's test runner IPC. It stopped
at a NamedPipeServerStream socket creation permission error before executing
the export. The normal hosted tests must execute and compare the complete
compiled interface/authorization grant inventory, not infer unchanged
contracts from package pins or this package table alone. The reviewed
deployed TEST candidate and independent pinned-main suites remain required.

## Choosing a Profile client

| Use case | Shared capability |
| --- | --- |
| Registration, exchange eligibility and group checks | `IAuthoritativeProfileService<Biller>.ReadAuthoritativeAsync` reads the exact application and subject without a cache. Only `Missing` permits registration. |
| Explicit first registration | `CreateIfAbsentAsync` with `ProfileRegistrationFieldNames.DeclaredMemberNames` preserves existing stored field names. Identity stores the spelling it receives, so a case-insensitive read cannot establish write compatibility. |
| Invoice preview and issuance | Keep `IProfileService<Biller>.RetrieveAsync` and the existing snapshot rules. A nullable read cannot establish absence for registration. Never use `MergeAsync` to register. |

The [shared adapter](https://github.com/niobium-nz/Niobium/blob/37df11aa1eead000d4785fcd75a90dbe0960275d/Niobium.Profile/GenericProfileService.cs)
owns received HTTP status classification, successful-read validation, exact key checks and conditional requests.
Its dedicated authoritative transport disables redirects. In hosts with registered
applications, [Invoicing](../src/Niobium.Invoicing.Server/BillingProfiles.cs)
binds the existing `AzureWebJobsStorage:clientId` and `ProfileOptions:ProfileAppID`
to the [container's workload credential](https://github.com/niobium-nz/Niobium/blob/37df11aa1eead000d4785fcd75a90dbe0960275d/Niobium.Platform.Profile/ProfileWorkloadTokenSource.cs).
The authoritative deadline is 20 seconds. Keep the [environment checks](identity-profile-environments.md)
and the [biller and group rules](identity-business-binding.md#register-a-biller) in Invoicing.

For [#160](https://github.com/niobium-nz/Niobium.Invoicing/issues/160), pair the
[signed shared release](https://github.com/niobium-nz/Niobium/issues/50#issuecomment-8094311405)
with the [Identity TEST authority](https://github.com/niobium-nz/Niobium.Identity/issues/28#issuecomment-8125218659).
Verify the authority release before and after both [deployed suites](integration-tests.md#deployed-test-environment-suite).
The original [framework tests](https://github.com/niobium-nz/Niobium/blob/a96a89f84624cc473f32061f5333e32652cef3f5/tests/Niobium.Platform.Tests/AuthoritativeProfileTests.cs)
cover transport and credential isolation. The consumer tests cover registration policy and invoice reads.

### Profile response contract migration

The owner-approved [Identity #42](https://github.com/niobium-nz/Niobium.Identity/issues/42)
[decision](https://github.com/niobium-nz/Niobium.Identity/issues/42#issuecomment-8143522130)
uses actual received GET status, not a custom missing-row header. The signed
[Framework #64 release](https://github.com/niobium-nz/Niobium/pull/64) at
`37df11aa1eead000d4785fcd75a90dbe0960275d` published
[Niobium.Profile 5.0.186](https://www.nuget.org/packages/Niobium.Profile/5.0.186)
and [Niobium.Platform.Profile 5.0.186](https://www.nuget.org/packages/Niobium.Platform.Profile/5.0.186)
([publish run](https://github.com/niobium-nz/Niobium/actions/runs/52330519885));
repository signatures and exact package source metadata were independently
[verified](https://github.com/niobium-nz/Niobium.Identity/issues/42#issuecomment-8156804400).
The signed source includes the [updated response regression matrix](https://github.com/niobium-nz/Niobium/blob/37df11aa1eead000d4785fcd75a90dbe0960275d/tests/Niobium.Platform.Tests/AuthoritativeProfileTests.cs). The
required Abstractions, Helper and Identity minimums align to signed 5.0.178;
those dependency floors have unchanged authored source compared with the
previously consumed respective versions. The Platform transitive floor is
also 5.0.178 with no authored difference from 5.0.169.

For ordinary nullable `RetrieveAsync`, a received GET 404 returns null, and
non-404 HTTP errors or a lost response remain failures. For authoritative
reads, the same received 404 maps to `Missing` independent of old marker,
error body or cache metadata, and HTTP 409 remains `Conflict`. A caller does
not probe another endpoint or retry to establish absence; route health is a
deployment/monitoring concern. A 404 on a write is not success, and a later
missing read is not proof that an earlier write never committed. Successful
responses still undergo identity/content validation for authoritative reads
and the existing bounded successful JSON behavior; no new token, identity,
grant, endpoint, registration precondition or conditional write is introduced
by the consumer change. The existing application still owns which business
path follows each outcome. A nullable invoice read is never registration
authority. The [ordinary invoice flow tests](../src/Niobium.Invoicing.Core.Tests/Flows/ProfileConsumerCompatibilityTests.cs)
exercise the actual published package with invented HTTP responses and
private storage mocks, preserving no writes on failed/missing biller and
successful invoice snapshot/totals. The [authoritative consumer fixture](../src/Niobium.Invoicing.Integration.Tests/AuthoritativeProfileConsumerTests.cs)
uses the actual published public Profile module, its dedicated HTTPS client,
`BillingProfiles` and the existing read-only registration check on invented
apps. A dedicated Linux test child trusts only a temporary test CA for the
IPv4 loopback fixture (see [the supported OpenSSL trust configuration](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography));
no OS or parent trust store, real token, grant, data or service is changed.
The child consumes a fresh private-directory handoff and the matching
parent-supplied one-time input before opening the HTTP client; an ambient
origin is not accepted. The parent checks the handoff was consumed and
checks the exact selected and other-app GETs without automatic writes or probes,
including plain, legacy-marked and unmatched-route 404s, conflict, denial and
unavailable responses. The normal Ubuntu verifier must
run this case; non-Linux local developers receive an explicit inconclusive
result instead of modifying platform certificate trust.

This consumer source is qualified first against Identity's existing marked
response. Only after accepted consumer release does the owning Identity service
remove its legacy response markers under its own review and qualification;
this PR does not perform that server change. Local package fixtures alone are
not deployed consumer acceptance and do not establish a new access capability.

### Accepted dependency evidence (28 December 2026)

The independently delivered [Invoicing #189](https://github.com/niobium-nz/Niobium.Invoicing/pull/189)
merged into the then-current main `eb3e025f`. Its exact
[feature TEST deployment with candidate and trusted-main integration jobs](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52172311308)
succeeded and [#160](https://github.com/niobium-nz/Niobium.Invoicing/issues/160)
is closed as completed. This is recorded delivery evidence for the shared
Profile adoption, not a new implementation or permission decision.

The following is historical v1 delivery evidence; the current local typed
source retires the stage-specific display selector and uses the owner-approved
trigger-only deployed acceptance. Do not reuse its old code reader or infer
current provider receipt from this historical evidence.

The Identity owning service subsequently accepted its separate
[configured email-verification delivery release #32](https://github.com/niobium-nz/Niobium.Identity/pull/32)
on main `f0289fcd`. Actual isolated TEST registration and returning sign-in
qualified the configured operator-assisted delivery path; the reviewed
[main TEST and PROD deployment](https://github.com/niobium-nz/Niobium.Identity/actions/runs/52214432486)
succeeded without provisioning. Identity [#27](https://github.com/niobium-nz/Niobium.Identity/issues/27#issuecomment-8137584160)
is closed. The owning service's [public presentation contract](https://github.com/niobium-nz/Niobium.Identity/blob/f0289fcd1deb933a7b21a75a75c41e06eca0cefd/docs/email-registration.md#configured-delivery-and-consumer-presentation)
provides display-only `operator-assisted` and `check-mailbox` hints, not an
authentication capability. Invoicing independently delivered the display-only
portion of [#170](https://github.com/niobium-nz/Niobium.Invoicing/issues/170#issuecomment-8140408538)
in [PR #190](https://github.com/niobium-nz/Niobium.Invoicing/pull/190), merged main
`9ddad322`. The [feature TEST run](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52220185014)
passed both 143-case deployed suites; the exact anonymous Operations readback
confirmed the configured TEST guidance and unchanged public configuration.
[Normal merged PROD verification](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52231696869)
passed all five read-only checks. This does not establish full PROD browser
sign-in acceptance, broader authority consolidation, or the separate signed
client capability. Neither shared dependency nor presentation delivery proves
private ChatGPT owned reads after reconnect, published same-listing updates,
or the proposed stable MCP account-identification tool.
Keep those [consumer acceptance checks](invoice-mcp.md#discovery-and-verification)
separate.

> **Historical evidence below.** The following sections record earlier dependency graphs and behavior.
> Do not carry a middleware, adapter or notification assumption across releases without checking the current package.

## Shared application-token exchange migration (#109)

The [published framework 5.0.120 release](https://github.com/niobium-nz/Niobium/commit/0faf0b83fa3bdb4c96c41d90143189fc93875cd3), [PR #22](https://github.com/niobium-nz/Niobium/pull/22), and [publish run 51443227425](https://github.com/niobium-nz/Niobium/actions/runs/51443227425) replace service-local token issuance with the shared Platform.Identity pipeline. The relevant seven package downloads were verified against the public NuGet feed: the package version and repository commit match the merged source, and repository signatures passed `dotnet nuget verify --all`. The private development package is not used.

| Direct package references changed | Version |
| --- | --- |
| Core: Identity, Database.StorageTable, Profile; Contracts: Profile | 5.0.120 |
| Server: Platform.Identity, Platform.StorageTable, Platform.ServiceBus, Platform.Profile | 5.0.120 |

Unchanged direct framework references (Abstractions, Helper, Finance, Messaging, Platform.Functions) remain 5.0.0; Notification.Contracts remains 2.0.26. The restored Server and deployment-test assets also resolve Messaging.ServiceBus 5.0.120 and Niobium.Platform 5.0.0. All six project graphs restored from the public feed, the application Release build completed with zero warnings/errors, and the deployed-test project compiled with its three pre-existing nullable warnings. All 77 focused authentication and MCP test method/data-row invocations passed in a local harness; the standard hosted suites verify the complete application independently. No framework ProjectReference or local/private prerelease feed is needed.

The service registers its existing application list, selection header and public exchange resource in the generic handler's options; the internal Invoicing audience stays distinct. The framework issues from the existing Role repository, registered `IEntitlementDescriptor` implementations and standard token builder. The narrow eligibility adapter supplies only the result of existing `IBillerRegistration.CheckAsync`. The central Identity issuer and MCP authorization server stay separate. See [application exchange](identity-business-binding.md#application-exchange) and [the reviewed TEST migration order](integration-tests.md#application-exchange-compatibility-preparation-109).

## Registration release

The [Contracts](../src/Niobium.Invoicing.Contracts/Niobium.Invoicing.Contracts.csproj),
[Core](../src/Niobium.Invoicing.Core/Niobium.Invoicing.Core.csproj) and
[Server](../src/Niobium.Invoicing.Server/Niobium.Invoicing.Server.csproj)
projects referenced [Niobium 5.0.0](https://github.com/niobium-nz/Niobium/tree/15f1f77b19f4880993d32459e706adbaa0ca22cc).
Core also references Notification.Contracts 2.0.26. Server uses
ModelContextProtocol.AspNetCore 2.4.0. Use the [current exchange](identity-business-binding.md#application-exchange)
and [Profile contract](identity-profile-environments.md) for authentication.
The versions and inherited middleware descriptions below document earlier releases.
In particular, the old access-token response header is obsolete for Invoicing exchange.

## Dependency baseline for provider delivery receipts

Invoicing consumes `NotificationDeliveryEvent` and
`NotificationSubmissionFailureEvent` from Notification Contracts `2.0.26`.
Its package metadata identifies source commit
`f7376907c25a614e05fddcb8f79beccb58af964a` and references `Niobium.Abstractions`
and `Niobium.Messaging` at `4.2.66`. [Published package](https://www.nuget.org/packages/Niobium.Notification.Contracts/2.0.26) · [Pinned Contracts source](https://github.com/niobium-nz/Niobium.Notification/tree/f7376907c25a614e05fddcb8f79beccb58af964a/src/Niobium.Notification.Contracts)

| References at the receipt release | Published version | Source baseline |
| --- | --- | --- |
| Abstractions, Helper, Profile, Finance, Identity, Database.StorageTable and Messaging | 4.2.66 | [Framework release source](https://github.com/niobium-nz/Niobium/tree/5c527723a607c1d03c002d4aa70531c9a55a767e) |
| Platform.Functions and Platform.Profile | 4.2.70 | [Framework release source](https://github.com/niobium-nz/Niobium/tree/f5b1b46a4a8c83e8771d7a3e9ae9dcc7044b62f0) |
| Platform.Identity, Platform.StorageTable and Platform.ServiceBus | 4.2.80 | [Multiple role correction](https://github.com/niobium-nz/Niobium/pull/6) |
| Notification.Contracts | 2.0.26 | [Notification submission failure release](https://github.com/niobium-nz/Niobium.Notification/pull/17) |

The existing framework publication metadata can declare minimum dependencies at
`4.2.0`. Check the actual resolved versions and restore warnings when verifying
the feature run. [Package alignment convention](https://github.com/niobium-nz/Niobium/blob/main/docs/package-upgrades.md)

Invoicing receives both event types on explicit Notification queues and projects
them onto the original invoice notification. The earlier discovery baseline is
recorded below. [Invoice notification lifecycle](invoice-lifecycle.md#provider-delivery-receipts)

## Provenance and package map

**Verified provenance:** installed NuGet `.nuspec` repository commits and portable-PDB SourceLink mappings agree for the relevant packages. Source snapshots were inspected outside this repository. This establishes a source/version correspondence, not the identity of a deployed application.

- Niobium **4.0.60**: [`1fa044968f504ef575021720c728a17dc72bb067`](https://github.com/niobium-nz/Niobium/tree/1fa044968f504ef575021720c728a17dc72bb067).
- Niobium **4.0.61**: [`c2462746614ee6c768d725c99e3c54df2e3848c8`](https://github.com/niobium-nz/Niobium/tree/c2462746614ee6c768d725c99e3c54df2e3848c8).
- Notification.Contracts **2.0.7**: **different repository**, [`9481cc3974f50440d6a32b02b8b1341590457218`](https://github.com/niobium-nz/Niobium.Notification/tree/9481cc3974f50440d6a32b02b8b1341590457218).

Declared versions come from the [project files](../Niobium.Invoicing.slnx); resolved versions come from existing `obj/project.assets.json`. There is no checked-in dependency lockfile or central package/build file. Sixteen relevant package/version pairs cover fifteen distinct Niobium package names. `Niobium.Identity` resolves to 4.0.60 in Contracts' own graph and 4.0.61 in Core/Server/tests. Do not infer the entire dependency graph from one project's assets.

| Package | Declared reference | Resolved | Owning source project | Consumed behavior |
| --- | --- | --- | --- | --- |
| `Niobium.Abstractions` | Contracts 4.0.61 | 4.0.61 | [Niobium.Abstractions/Niobium.Abstractions.csproj](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Abstractions/Niobium.Abstractions.csproj) | IRepository, IDomainRepository, GenericDomain, IFlow, RegisterDomainComponents, EntityKey, date/GUID key helpers, errors/events; storage/DI/identifiers/concurrency |
| `Niobium.Database.StorageTable` | Core 4.0.60 | 4.0.60 | [Niobium.Database.StorageTable/Niobium.Database.StorageTable.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Database.StorageTable/Niobium.Database.StorageTable.csproj) | CloudTableRepository, DBEntityHelper, AzureTableClientFactory; tables/entity mapping/ETags/batches/credentials |
| `Niobium.Finance` | Contracts 4.0.60 | 4.0.60 | [Niobium.Finance/Niobium.Finance.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Finance/Niobium.Finance.csproj) | Amount, Currency, TaxKind; cents/JSON/formatting/tax labels |
| `Niobium.Helper` | Contracts 4.0.61 | 4.0.61 | [Niobium.Helper/Niobium.Helper.csproj](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Helper/Niobium.Helper.csproj) | TryValidate/Sanitize, JsonMarshaller, claim/config helpers; validation/serialization/environment/authentication. New invoice-link HMAC generation uses .NET cryptography directly. |
| `Niobium.Identity` | Transitive | 4.0.60 | [Niobium.Identity/Niobium.Identity.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Identity/Niobium.Identity.csproj) | endpoint constants and transitive identity abstractions; placeholder routes and authorization dependencies |
| `Niobium.Identity` | Core 4.0.61 | 4.0.61 | [Niobium.Identity/Niobium.Identity.csproj](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Identity/Niobium.Identity.csproj) | endpoint constants and transitive identity abstractions; placeholder routes and authorization dependencies |
| `Niobium.Messaging.ServiceBus` | Transitive | 4.0.60 | [Niobium.Messaging.ServiceBus/Niobium.Messaging.ServiceBus.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Messaging.ServiceBus/Niobium.Messaging.ServiceBus.csproj) | ServiceBusOptions, AddMessagingBroker, ServiceBusQueueBroker; notification transport/retries/default queue |
| `Niobium.Messaging` | Core 4.0.60 | 4.0.60 | [Niobium.Messaging/Niobium.Messaging.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Messaging/Niobium.Messaging.csproj) | MessagingEntry, IMessagingBroker, DevelopmentMessagingBroker; notification envelope/log-only development path |
| `Niobium.Notification.Contracts` | Core 2.0.7 | 2.0.7 | [src/Niobium.Notification.Contracts/Niobium.Notification.Contracts.csproj](https://github.com/niobium-nz/Niobium.Notification/blob/9481cc3974f50440d6a32b02b8b1341590457218/src/Niobium.Notification.Contracts/Niobium.Notification.Contracts.csproj) | NotifyCommand; outgoing notification contract, distinct external service |
| `Niobium.Platform.Functions` | Server 4.0.60 | 4.0.60 | [Niobium.Platform.Functions/Niobium.Platform.Functions.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.Functions/Niobium.Platform.Functions.csproj) | Functions middleware adapter, context accessor, AddPlatform; HTTP pipeline/bootstrap |
| `Niobium.Platform.Identity` | Server 4.0.61 | 4.0.61 | [Niobium.Platform.Identity/Niobium.Platform.Identity.csproj](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform.Identity/Niobium.Platform.Identity.csproj) | UsePlatformIdentity, PrincipalParser, token/resource middleware, SignatureService; bearer claims and access/resource tokens |
| `Niobium.Platform.Profile` | Server 4.0.60 | 4.0.60 | [Niobium.Platform.Profile/Niobium.Platform.Profile.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.Profile/Niobium.Platform.Profile.csproj) | ServicePrincipalProfileService; Entra-authenticated upstream Biller lookup |
| `Niobium.Platform.ServiceBus` | Server 4.0.60 | 4.0.60 | [Niobium.Platform.ServiceBus/Niobium.Platform.ServiceBus.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.ServiceBus/Niobium.Platform.ServiceBus.csproj) | message TryParse and AddMessaging; inbound content type/deserialization and transport DI |
| `Niobium.Platform.StorageTable` | Server 4.0.60 | 4.0.60 | [Niobium.Platform.StorageTable/Niobium.Platform.StorageTable.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.StorageTable/Niobium.Platform.StorageTable.csproj) | OwnershipControl<InvoiceItem, Invoice>, entitlement grants, AzureTableSignatureIssuer; direct table permissions |
| `Niobium.Platform` | Transitive | 4.0.61 | [Niobium.Platform/Niobium.Platform.csproj](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform/Niobium.Platform.csproj) | middleware host, error response, resource controls, telemetry, lazy injection |
| `Niobium.Profile` | Contracts 4.0.60, Core 4.0.60 | 4.0.60 | [Niobium.Profile/Niobium.Profile.csproj](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Profile/Niobium.Profile.csproj) | IProfile, IProfileService, GetUser/GetTenant; Biller profile identity and retrieval |

## Registration, identity and errors

Application composition is in [Server.DependencyModule.AddInvoicing](../src/Niobium.Invoicing.Server/DependencyModule.cs) and [Core.DependencyModule.AddCore](../src/Niobium.Invoicing.Core/DependencyModule.cs). Framework `RegisterDomainComponents` discovers `IFlow`, domain and domain-repository implementations in the supplied assembly. Registration is generally transient; HTTP context access is singleton in the outer framework composition. The current Invoicing Core and Server module-registration markers are scoped to each `IServiceCollection` (#159); calling a module twice on the same collection is idempotent, while a separately configured host collection in the same process registers independently. Earlier application versions used process-static guards. This does not establish that every shared framework provider cache is container-scoped; verify those independently. No application-specific event handlers are declared in the historical framework registration inventory below.

At 4.0.61, [Identity.DependencyModule](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform.Identity/DependencyModule.cs) composes bearer, access-token and resource-token middleware after platform context/error handling. [AccessTokenMiddleware](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform.Identity/AccessTokenMiddleware.cs) verifies an ID principal, obtains Sid/GroupSid, reads roles and describes entitlements, then issues an access token in the response Authorization header. Bearer parsing by itself is not a universal requirement to authenticate every route.

[ResourceTokenMiddleware](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform.Identity/ResourceTokenMiddleware.cs) parses `type/resource/partition/id`, asks controls for a grant and returns `StorageSignature`. [SignatureService](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform.Identity/SignatureService.cs) uses a one-day expiry; access JWT validity defaults to eight hours. The application does not override these defaults. Controls and actual permissions are catalogued in [API/messaging](api-and-messaging.md).

At 4.0.60, [OwnershipControl](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.StorageTable/OwnershipControl.cs) for `InvoiceItem, Invoice` checks whether an Invoice exists at the authenticated Sid partition and requested invoice row, then grants item-partition query access. Personalized descriptors use the user partition. SignatureService accepts the first non-null control grant; the registered default table control is another provider, so the custom ownership check is not a mandatory gate for every possible resource request. [AzureTableSignatureIssuer](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.StorageTable/AzureTableSignatureIssuer.cs) requires an account key to sign SAS even when server-side table I/O uses managed identity.

The Q15 application change removes the InvoiceItem general entitlement descriptor and retains OwnershipControl, which does not require that descriptor. No framework composition or package version changes were made. Existing access-token claims and externally managed entitlements still need separate review; changing registration does not revoke credentials. InvoiceItem keys remain unchanged under Q16.

[ValidationHelper](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Helper/ValidationHelper.cs) invokes `IUserInput.Sanitize` and DataAnnotations validation. C# `required` is a construction/deserialization constraint, not an amount, currency, ownership or nested-item validator. Requests/items have no comprehensive business validation attributes. [ErrorHandlingMiddleware](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform/ErrorHandlingMiddleware.cs) catches Niobium `ApplicationException`, maps its numeric error to HTTP when in range, and writes JSON. It does not catch all Azure, JSON, culture, timezone or host exceptions.

## Domains and repositories

[GenericDomain](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Abstractions/GenericDomain.cs) owns the entity/repository and optional event handlers. Building a domain from an entity does not mean loading the previously persisted entity. `InvoiceDomain` now uses ordinary conditional saves for preparation/freeze checkpoints. Force saves would follow create-with-replacement and are not used by this issuance path. Without force, GenericDomain chooses create for entities without ETag and update for those with ETag, then invokes entity-change handlers after persistence. Handler failure can therefore follow a completed write; no application handlers were found here.

[CloudTableRepository](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Database.StorageTable/CloudTableRepository.cs) uses `typeof(T).Name` unless overridden. `DBEntityHelper` maps key attributes and converts date keys to reverse timestamps. For create-with-replacement, a single entity uses Azure `UpsertEntityAsync` with its default Merge mode; batches use `UpsertReplace`. Calling it a complete unconditional replacement in every case would be inaccurate. Regular update/delete paths use ETags when precondition checking is enabled; `false` selects `ETag.All`. Local Azurite tests reproduce retained read ETags, missing write-result ETags and stale update rejection. The application reloads and verifies content when a write result lacks its ETag; see [recovery](invoice-recovery.md). Live Azure behavior remains unverified.

Batch operations group by partition and split at 100 actions. There is no transaction across partitions, tables or the invoice/item/queue stages. Despite `ExecuteBatchWithRetryAsync`'s name, do not infer a business replay protocol: transport retry settings belong to Azure SDK clients. Expiry on table creation is explicitly unsupported. No table creation, schema migration, retention worker or audit history is registered by this application.

The application passes cancellation to most repository/profile/broker operations. Some inherited methods omit it at subsequent boundaries (for example signature-control issuance and some async enumeration). There is no blanket cancellation/rollback guarantee. Inspect the complete call chain when changing this behavior.

## Finance, formatting and serialization

[Finance.Amount](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Finance/Amount.cs) stores `long` cents and a currency. Its converter emits an object with cents and currency; currency has its own string converter. `Amount.Zero` uses the default USD currency, though invoice update copies only its cents. Currency parsing supports more values than display formatting, which supports NZD, AUD, USD and CNY in the matched source.

[JsonMarshaller](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Helper/JsonMarshaller.cs) defaults to camelCase, case-insensitive input, with no global omission of null/default values. Queue bodies use it through `MessagingEntry`. ASP.NET/Functions request binding is host-provided and is not proof that every serializer option matches queue serialization. See [wire examples](api-and-messaging.md) and [data mapping](domain-and-data.md).

## Profile and messaging

[ServicePrincipalProfileService](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.Profile/ServicePrincipalProfileService.cs) uses `DefaultAzureCredential` for the configured profile audience and retrieves the biller from the external profile service. The app calls `IProfileService<Biller>.RetrieveAsync(tenant, biller)`; a local Biller table repository is not implemented here. Upstream profile storage and membership administration remain outside scope.

[ServiceBusQueueBroker](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Messaging.ServiceBus/ServiceBusQueueBroker.cs) selects a lower-case contract-name queue (`notifycommand`), sends JSON with `MessageId = MessagingEntry.ID`, and can attach an available bearer token as an application property. Invoicing's consumer does not validate that property. Azure SDK transport retries are separate from Functions redelivery and business idempotency. The development broker logs message content and completes without sending to a recipient; it does not make other dependencies local.

## Notification boundary

The original discovery inspected [Notification commit 9481cc3](https://github.com/niobium-nz/Niobium.Notification/tree/9481cc3974f50440d6a32b02b8b1341590457218), matched to **Contracts 2.0.7**. The current deployed producer and package are recorded above. Discovery covered:

- [NotifyCommand](https://github.com/niobium-nz/Niobium.Notification/blob/9481cc3974f50440d6a32b02b8b1341590457218/src/Niobium.Notification.Contracts/NotifyCommand.cs): sender tenant, channel, destination/display name, parameters and optional token.
- [Consumer](https://github.com/niobium-nz/Niobium.Notification/blob/9481cc3974f50440d6a32b02b8b1341590457218/src/Niobium.Notification.Server/NotifyCommandConsumer.cs): parse/validate, template-parameter conversion, dispatch; invalid input paths log and return.
- [NotificationFlow](https://github.com/niobium-nz/Niobium.Notification/blob/9481cc3974f50440d6a32b02b8b1341590457218/src/Niobium.Notification.Core/NotificationFlow.cs) and [TemplateDomain](https://github.com/niobium-nz/Niobium.Notification/blob/9481cc3974f50440d6a32b02b8b1341590457218/src/Niobium.Notification.Core/TemplateDomain.cs): template by sender tenant/channel, HTML parameter encoding, provider send; a missing template can return without sending. No invoicing delivery-confirmation callback or message-ID inbox is present in this path.
- [Queue declaration](https://github.com/niobium-nz/Niobium.Notification/blob/9481cc3974f50440d6a32b02b8b1341590457218/infra/service-bus.bicep): duplicate detection disabled.

The owner confirmed the cost rationale and planned downstream message-ID storage, with broker detection an option as usage grows (Q11). These changes belong to Notification/transport, not this documentation task. Neither a stable ID nor an isolated unique insert proves exactly-once recipient delivery across failures.

## Preserve these conventions

Use matched sources before changing registration order, resource controls, force-save semantics, key encoding, event metadata, serializers or retry behavior. Keep package references as packages. A dependency upgrade requires rechecking the resolved graph, these source pins and affected tests; there is no claim that latest main retains the same behavior.
