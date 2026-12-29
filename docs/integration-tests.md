# Integration tests (B07)

<a id="rule-testing"></a>

<!-- rule:testing -->
Use disposable loopback storage for local integration, disable emulator external telemetry, and preserve in-process test metrics without external exporters. Report skips. Preserve 90% combined and 80% per-module authored line coverage for Contracts, Core and Server. Add deployed cases for HTTP, queue and persistence changes. Require both candidate and independent pinned-main suites against the exact deployed TEST revision, using existing services and only the approved notification mailbox.
<!-- /rule -->

Choose [local component and Table checks](#run-locally), the
[local Functions smoke test](#local-functions-http-smoke-test),
[deployed TEST checks](#deployed-test-environment-suite) or
[read-only PROD verification](#read-only-production-suite).
For shared authentication changes, also check
[Portal acceptance](operations/portal-live-acceptance.md).
Historical case counts and preparation steps describe the releases named below.

The separate `Niobium.Invoicing.Integration.Tests` project references Server and
uses the existing MSTest SDK and Moq versions. It does not upgrade Niobium packages.
All data, identities, signing keys and destinations are synthetic.

`HttpBoundaryTests` parses signed tokens with the installed Niobium PrincipalParser,
executes NewInvoice results through ASP.NET, tests claim mismatches and invalid
invoice dates, confirms issuance notifications are disabled, and inspects the compiled
manual email route for Function-level key authorization. `EmailInvoiceTests`
checks flow completion, empty 201 responses, propagated failures and cancellation. These are component integration tests;
they do not run the Functions HTTP host or its middleware pipeline.

`StorageFlowTests` opts in through `NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT`. Only an
HTTP loopback emulator endpoint is allowed. It uses the published Azurite account
key and creates three tables with a random `InvTest` prefix. Cleanup deletes only
those tables. Real Server/Core registration and Niobium Table adapters are used;
profile lookup and outgoing notification transport are controlled test boundaries.
No shared Azure account, live biller or billee data, queue or email provider is accessed.

The storage cases cover create/edit/read ETags, stale rejection, competing
preparation claims, repair of a known partial item set, frozen exact replay,
stable notification identity/content and saved-token public HTML rendering.
Unknown-outcome storage failures and definite rejection injection are covered by
the unit suite. The partial integration test explicitly creates an acknowledged
partial checkpoint; it does not simulate a network timeout or prove safe takeover.

## Legacy storage package compatibility

`LegacyStoragePackageCompatibilityTests` exercises the actual signed storage
package with a private in-memory SDK HTTP handler, not an emulator or Azure
account. It verifies the default options and actual `AddDatabase` factory
registration without invoking an authenticator or creating a real client. It
also checks the exact fictional found value/ETag, the prior nullable 404
behavior, the status and native inner failure of forbidden/unavailable reads,
and positive/failed conditional updates with the original `If-Match`.
One submitted private response does not prove whether a real uncertain write
committed or authorize a retry. Retries are disabled **only in this fictional
handler** for deterministic assertions; real configured policy is untouched.
The same source passed 11/11 against each signed Database.StorageTable version
in the isolated harness with current Core-selected shared dependency versions.
The separately restored full runtime graph is not an actual application build.
This is a partial #158 compatibility baseline, not semantic-mode activation,
actual runtime or whole-host failure-classification acceptance. Preserve the
ordinary native integration and independently pinned-main TEST suites.

## Application exchange compatibility preparation (#109)

**Historical prerequisite.** Use [shared application exchange](#shared-application-exchange-109)
for the subsequent implementation.

The existing immutable-main deployed verifier checks the old service-local token
marker and its two duplicate identity aliases. Before the shared handler replaces
it, teach the verifier to recognize the two explicit formats. Both must contain
the standard signed subject and group, configured internal TEST audience and
exact external exchange resource. The old format must also carry both correct
legacy aliases, whereas the shared format must carry the new shared marker and
no aliases. Missing, conflicting or ambiguous format markers fail verification.
Existing HTTP tests still prove registration-required behavior, correct biller
and application isolation, and refusal of this token at MCP.

This is a test-only preparation: it does not alter service behavior, configuration,
request parsing, token issuance, production smoke checks or the trusted pipeline.
The subsequent consuming change will separately assert the shared format in its
candidate tests and verify deployed parity with this reviewed main verifier.

## Shared application exchange (#109)

The candidate boundary tests resolve the actual internal Platform.Identity handler
from its NuGet assembly with the production Invoicing options/eligibility adapter.
They use signed assertions, an isolated role-read spy, and existing domain fixture.
The two-group Table integration uses the real framework repository and real old
Role row layout in its disposable prefixed emulator tables. It verifies assigned
and default roles, refusal without registration, and the existing two-group
preview, issuance and Profile behavior. There is no service-owned role projection.
The deployed candidate requires the new shared marker (not legacy aliases),
standard subject/group and internal audience, all configured personalized default
Table grants, MCP refusal, owned read/issue and cross-biller denial. Independently
pinned main verifies the reviewed compatibility contract against the same deployment.

## Lifecycle checkpoint compatibility preparation

**Historical prerequisite.** Use [current lifecycle compatibility](invoice-lifecycle.md#representation-and-compatibility)
for writer fences and later schemas.

The deployed harness independently recognizes the existing preparation checkpoints
and the reviewed additive `lifecycle-v1` representation in `LifecycleData` version
1. It still requires the exact expected preparation stage and an active invoice
without cancellation evidence. Unknown versions,
malformed data and mismatched legacy/new columns fail verification. The synthetic
saved-link fixture preserves lifecycle evidence instead of replacing its checkpoint
with an older representation. Fourteen local harness cases exercise both supported
formats, rejection boundaries and preservation of unrelated fixture fields.

This change prepares the immutable-main verifier for the subsequent cancellation
implementation. It does not introduce application lifecycle behavior or change
pipeline definitions, production routes, credentials or review protections. The
preparation PR must pass the existing candidate and trusted deployed suites and
merge through the normal process before a lifecycle implementation can be certified.

## Cancellation and historical-payment verification

The cancellation release added 46 unit cases and twelve component/storage
cases. At that milestone, the suites contained 169 unit and 77 local
integration cases. The integration tests used loopback Table storage and
the pinned prior writers described in [invoice lifecycle](invoice-lifecycle.md).
Combined application coverage reached 93.40%. Both the solution and deployed
harness built without warnings or errors.

That release extended the 28 deployed cases with nine lifecycle checks.
Four identity modes exercised all three routes. Owned fixtures covered
legacy reconciliation, cancellation, saved links, historical payments and
competing operations. Two further cases checked that reconciliation defers
during active preparation. Cancellation retained newly discovered payment
evidence and both earlier audits. These cases clean up only their own
records and send no notifications. The production suite uses five read-only
checks. See the [registration release](implementation-progress.md#public-registration-verification)
for later suite counts and the scope of the deployed checks.

## Biller-scoped item layout

These are historical compatibility scenarios, not the desired placement
for new invoices. The owner superseded the scoped rollout on 28 December
2026. Seed previously committed scoped synthetic documents explicitly for
historical edit/history/render/grant/recovery proof. The restored writer
must verify fresh HTTP, queue and MCP original key placement and reject
conflicting IDs before the losing header, history or item exists. Include
concurrent different owners, interrupted exact admission, orphan lines,
malformed claims, existing wrong ownership and exact retries. No migration
or live acceptance is implied by source tests. [Decision and gates](invoice-item-isolation.md).


Local Table storage cases exercise equal invoice and line IDs under two billers,
including the full `long` range. They verify persistence, edits, committed
history, notification replay and both HTML readers. A pinned prior writer must
reject the scoped checkpoint before changing the invoice. The registered
resource control must derive a Query-only grant from the owning parent and
reject wrong-biller, wrong-group and legacy-layout requests for a scoped invoice.

The candidate deployed case scopes one freshly created synthetic invoice in
Azure TEST. It verifies an authenticated HTTP edit, unchanged retained legacy
line, committed history, debug HTML, and a real signed Table read. Cleanup
requires fixture ownership and concrete parent and line ETags.

The scoped retained-copy case restores the parent, its selected line, committed
history and payment evidence after removing the owned fixture rows. It verifies
the rendered invoice and the unchanged ETag of the retained legacy line. The
inline run writes `test-invoice-scoped-item-restore.json` alongside the legacy
restore receipts. The separately scheduled aged-copy rehearsal uses the legacy
layout.

The TEST issuance pilot case starts with a fresh invoice ID and a temporary
billee for the configured TEST biller. It issues through the regular HTTP
endpoint and checks the scoped row, committed history and empty legacy
partition. When both reference settings are absent, the same test verifies
the first physical line write from a preselected scoped synthetic draft.
That fallback is allowed only for historical contract 1. Restored contract 2
requires a fresh actual TEST owner and original line + admission evidence.
The trusted verifier independently reads the same exact package health marker.
Its sanctioned synthetic registration case attempts a conflicting cross-owner
ID with the actual valid owner bearer and checks the other owner's unchanged
version, absent losing parent, unchanged history/parts and empty line
partitions. Historical scoped checkpoint tests remain explicit fixture cases.
The test runner deliberately retains exact synthetic admission reservations
after verified business-fixture cleanup; it never deletes or releases them.
The case records which path ran. Local cases verify a shared bare invoice
ID, an unclaimed scoped partition and first-write collisions for both
freshly selected invoices and seeded drafts. Scoped write collisions keep
the preparation fenced for recovery.
[Local cases](../src/Niobium.Invoicing.Integration.Tests/BillerInvoiceItemStorageTests.cs) ·
[Deployed case](../src/Niobium.Invoicing.Deployment.Tests/BillerInvoiceItemDeploymentTests.cs)

## MCP browser sign-in completion (#123)

The local OAuth Table integration exercises HTML completion after password,
returning verified email and first registration, plus invalid code, mismatched
email, denied profile, cancellation, failed registration and expiry. It checks
that only the HTML success path presents the signed-in result; generic HTTP
clients and errors retain 303 where applicable. The callback link is parsed and
its existing query, authorization code, state and issuer are verified before
single-use redemption. An expired completion code is rejected. No credentials
or user ID appear on that page. The deployed OAuth harness includes HTML
completion and code redemption from the verified link for synthetic first
registration and returning sign-in. Feature CI deliberately runs its deployed
candidate in discovery-only mode; interactive client credentials stay in the
separate reviewed-main verifier. During this change's rollout the pinned
previous main independently verifies existing 303 behavior. The new HTML
transaction and redemption are verified locally; an additional direct TEST
check verifies the new browser response on the deployed candidate with fresh
synthetic registration and returning email sign-in, including the exact
registered callback, without sending its code to ChatGPT or requiring the
client secret. See [#123](https://github.com/niobium-nz/Niobium.Invoicing/issues/123)
for the evidence. Future trusted interactive runs on reviewed main include the
HTML redemption checks. Production verification stays read-only.

## Run locally

Use a disposable Table-only Azurite process. The task used installed Azurite with
this command, and stopped it after verification:

```sh
azurite-table --tableHost 127.0.0.1 --tablePort 18482 --inMemoryPersistence --disableTelemetry --skipApiVersionCheck --silent
```

In another shell, from the repository root after restore/build:

```sh
NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT=http://127.0.0.1:18482/devstoreaccount1 dotnet test --project src/Niobium.Invoicing.Integration.Tests/Niobium.Invoicing.Integration.Tests.csproj --configuration Release --no-build --no-restore
```

Omitting the variable runs the HTTP component cases and skips storage cases. A
skipped storage suite is not evidence that storage passed. The workflow sets the
variable and starts a disposable Azurite service for its local verification job.
The existing prepackage solution test invocation does not opt into Table tests.

After abrupt runner termination, cleanup might not execute. Stop the disposable
in-memory emulator to discard its test data. Do not point this suite at existing
resources or reuse application credentials. No local settings file is required.

### Local Functions HTTP smoke test

**Hosted diagnostic (preferred).** Open [Functions-host local smoke](https://github.com/niobium-nz/Niobium.Invoicing/actions/workflows/functions-local-smoke.yml), choose **Run workflow** on the reviewed branch/revision, and leave `clean_cache` enabled to reproduce from isolated empty NuGet caches with NuGet.org only. Clear that input for a standard hosted restore. The workflow runs automatically on same-repository pull requests that change its scripts, SDK/runtime configuration or project dependency files. It checks out the exact selected source commit, pins the .NET SDK 10.0.403, Functions Core Tools 4.17.0 (verified release digest) and Azurite 3.37.0, restores/builds the solution and deployed test project without deploying anything, and runs the same synthetic HTTP client below. Its job summary and short-lived artifact report exact revision, tool versions, cache mode and fixed case labels/statuses. No Azure environment, OIDC identity, repository secret, real account, profile, invoice or notification is used. Normal application delivery and its existing TEST/PROD verification remain unchanged.

If the diagnostic fails, inspect the failed installation, restore/build, cleanup or HTTP case step. The host/emulator receive only synthetic loopback settings; the artifact does not retain host logs, response bodies, generated credentials or fixture data. A local execution remains optional for development:

On Linux, put the .NET 10 SDK, Functions Core Tools v4, Azurite, Python 3 and
OpenSSL on PATH. Run from a clean checkout of the commit to verify.

```sh
invoicing_commit=$(git rev-parse HEAD)
dotnet build Niobium.Invoicing.slnx --configuration Release --nologo -p:SourceRevisionId="$invoicing_commit"
python3 scripts/local-functions-smoke.py "$invoicing_commit"
```

The build property supplies the commit that `GET /health` reports, as in
deployment CI. The runner starts the compiled worker and the selected HTTP
Functions on loopback with host key enforcement enabled. It creates a local
Azurite account for Functions host storage, generates synthetic Identity
settings, and removes the processes and temporary directory on exit. Ctrl+C
and SIGTERM cancellation wait for ongoing process startup or cleanup before
exiting. The runner uses its own settings and excludes local settings files
from the build copy.

The 28 HTTP checks cover the build commit, public link privacy headers, Functions
key enforcement, rejection of GET and JSON at the application exchange,
registration field validation for two signed app audiences, rejection of missing,
unknown and mismatched groups, unauthenticated enrollment and application tokens,
resource grants, invoice issuance authorization, disabled OAuth discovery
and exact MCP tool lists for read/draft, browse, Billee management, issue,
all five roles and denial of a retired management role. Three process-cleanup
unit tests also check startup failure, cancellation after startup and cancellation
before process creation. Both metadata handlers must return HTTP 404
with `Cache-Control: no-store` so a missing route alone cannot pass.
The deployed suites exercise application Table I/O, Service Bus and
Notification receipts in Azure TEST.

[Registered group tests](../src/Niobium.Invoicing.Integration.Tests/RegisteredGroupTests.cs)
exercise two application audiences with different users, billing details and tax
rates on one local host. They verify the first exchange, enrollment, preview,
issuance and saved group. The same profile row key in a second partition must
not give an interactive user a second biller. Revoking one simulated grant
leaves the other group usable. The website case passes a synthetic Service Bus
message through the consumer and checks that no interactive registration was
created. These tests use the loopback Table emulator and substitute the remote
Profile API and Service Bus transport. They cannot certify Azure grants.

## Deployed test-environment suite

The [application exchange tests](../src/Niobium.Invoicing.Deployment.Tests/DeployedIdentityExchangeTests.cs)
authenticate two new users of A1 and, when configured, a new user of A2 through
[verified email in TEST](environment-configuration.md#synthetic-login-reader).
Both test suites must create a fresh profile (201), retry it (200), reject
conflicting details (409) and exercise a returning sign-in. Each account uses
a distinct synthetic business name. A new invoice without a prior snapshot
must contain that account's saved name. The suites check application isolation,
wrong scopes and cross-user invoice access. The reference invoice grants
no privileges. The trusted [OAuth verification](authentication-rollout.md)
starts with an unused synthetic address when interactive access is enabled.
It verifies the code was consumed, submits the first billing profile, confirms
the callback and signs in again without another registration. The MCP token
can preview a draft. A fresh application exchange for that same user must
issue a TEST invoice with the saved business name and notifications turned
off. The MCP token itself has no application API access.

With `read-draft`, two browser users in the primary app exercise ownership.
The first user cannot retrieve the second user's draft. The draft must
remain unchanged. The ordinary deployed draft test also checks this boundary
with a second synthetic principal when interactive access is off. The local
[OAuth browser test](../src/Niobium.Invoicing.Integration.Tests/OAuthTransactionStorageTests.cs)
simulates email and password logins resolving to the same Identity user and
checks that the second method skips enrollment. It does not link live logins.

The trusted runner uses the **main** version of these checks. A feature that
changes them first exercises the updated interactive checks on a subsequent
eligible deployment after merge. A disabled-mode pass confirms that discovery is absent.
[Release evidence](implementation-progress.md#public-registration-verification)
distinguishes the configured groups, deployed API tests and interactive results.
For one configured group, do not add another just to populate a test setting.

`Niobium.Invoicing.Deployment.Tests` is outside the solution and runs explicitly after test deployment. Missing required configuration fails instead of skipping. It uses the existing MSTest SDK and installed Azure/Niobium versions.

Feature CI runs the candidate suite, then a second copy from immutable main on a fresh runner. The trusted runner compiles only main's harness and its project references and uses main's credential helper and read-only client. It never executes candidate source or downloads candidate artifacts, but targets the same deployed feature SHA and real test resources. Both runs share the workflow-wide environment lock. This lets new candidate tests evolve while certification still requires previously reviewed checks. Initial installation has no main harness yet; that trusted step is explicitly skipped and cannot certify the feature. Its administrative activation dependency is recorded in the delivery guide.

The suite uses the **existing environment's real services and configuration**. It does not create an Azure test stack, tables, a notification sink or a substitute consumer. The workflow reads test resource metadata and credentials with its configured OIDC identity. `TEST_ENVIRONMENT=test` and the actual test host/account/namespace are validated before writes. These tests are never run against production.

```sh
dotnet test --project src/Niobium.Invoicing.Deployment.Tests/Niobium.Invoicing.Deployment.Tests.csproj --configuration Release --report-trx --results-directory artifacts/deployed
```

The initial fifteen cases covered four HTTP authentication/ownership rejection cases; successful issuance with persistence, validation, exact replay and saved-token HTML; ingestion and update through the real incoming queue; enqueue through the real Notification service to the approved mailbox; safe fixture-ID collision rejection; reference retention after successful issuance and cleanup after rejected issuance; and manual email behavior: missing/invalid keys and bearer-only calls rejected, valid-key notification enqueue, and a valid-key missing-recipient skip. The health response must first identify the exact feature commit. Notification tests leave the downstream queue to its real consumer; they do not receive/complete unrelated messages or assert provider delivery from an enqueue acknowledgement.

The queue issuance case waits for both the expected total and the `Ready`
checkpoint in the same invoice read before checking the result or sending the
next command. The worker can publish totals during `Preparing` while its item
writes are still in progress.

Q26 restores the historical key-guarded debug endpoint. The separately reviewed preparatory harness permits 404 or 401 so the absent route can transition to host authorization without changing protection settings. The restoration candidate strictly requires 401 for missing/invalid keys and bearer-only requests to an existing ready invoice, an unchanged invoice ETag on rejection, and 201 for valid-key calls. It uses the workflow's existing Azure CLI identity to read the test app's default host function key after matching its ARM hostname to the verified test endpoint. It does not create/rotate keys or use a master key. Credentials and CLI output are captured without logging; requests carry the key only in a header. The authorized-send case uses the approved mailbox and checks freeze, token, enqueue acknowledgement and public HTML; the empty-recipient case checks the historical skip without a write. Production's GET allowlist remains limited to health and invoice viewing; the manual email route is never part of read-only production tests.

Q27 adds six deployed debug-view cases: missing/invalid keys and bearer-only requests return 401; a valid existing test key renders tokenless drafts and frozen invoices without changing invoice/item ETags, token, issuance state or enqueue acknowledgement; missing invoices return 404. Responses must be HTML with `Cache-Control: no-store` and preserve HTML encoding. Tests verify that public token checks remain mandatory even with a function key, saved links still work, drafts stay editable and frozen updates remain rejected. These cases reuse the test-only key reader and existing resources; they do not send additional notifications. Local component tests also execute the handler results and exercise reads through the pinned Table adapter against disposable Azurite.

Cleanup tracks an invoice only after its creation succeeds, checks its run-specific billee identity before deletion, and uses its current ETag. A rejected or uncertain creation never schedules an existing row for deletion. The collision case verifies HTTP 409 from real Table storage, an unchanged invoice ETag and no additional cleanup claim.

A newly seeded reference is tracked as temporary until HTTP issuance returns success. Failed issuance immediately cleans that owned seed even if class initialization fails before framework cleanup. Only a successfully issued reference is removed from temporary tracking. Two deployed cases verify the retained/removed records through real Table storage, then remove their own temporary reference-case data. The outer deployed-test step permits 30 minutes: the health, two queue-processing, notification and read-only waits alone can consume about 15 minutes, so the former 10-minute timeout could terminate the process before cleanup. Abrupt runner termination can still prevent cleanup; this is not an atomic fixture lifecycle.

Store the approved mailbox in the test environment secret `TEST_NOTIFICATION_RECIPIENT`. Supply `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` together. Only test runners receive these values. The Identity exchange tests use each authenticated user’s own synthetic data. A working downstream Invoice template for that biller is still necessary for actual email delivery; this suite does not invent a Notification template. Tests use synthetic recipient/billee data and snapshot fixtures; provider receipt handling is verified separately.

The suite checks the generated invoice key for existing delivery evidence before
claiming the test fixture. It records the two cases that attempt an approved
notification send. When the deployed receipt listener is indexed, cleanup waits
for both submission and delivery evidence for each notification fixture using
the existing bounded wait. A fixture that has yet to receive that evidence stays
in test storage and fails the suite for investigation.

Cleanup checks run-specific ownership and validates the receipt representation
before conditionally deleting the invoice. It removes the observed projection
by ETag after the owned invoice and its other related rows are removed, then
checks for absence. The delivery table may be absent before activation. This
wait covers the expected provider facts for the fixture. Later provider events
remain possible. The retained reference invoice and shared tables stay outside
temporary cleanup. Credentials, tokens, notification payloads and fixture
response bodies must stay out of logs.

Loopback Table integration cases verify stale-key refusal, validation before
parent deletion, cleanup after both expected facts, fixture preservation on
timeout, and refusal to delete a changed receipt using an obsolete ETag.

A missing-template fixture can wait for the version-2 projection at the owned
invoice key with the expected failure time and no submitted or delivered receipt.
Cleanup removes that projection with its observed ETag. Loopback tests exercise
the real failure consumer and preserve the fixture when the recorded failure
kind or time differs.

The deployed missing-template case creates a disposable synthetic TEST biller
and management group for one run, separate from the suite's reference biller.
It submits an owned invoice through the TEST issue queue with the approved
mailbox as recipient. The new biller has no `Invoice` template. The case
requires the authenticated status endpoint to show the frozen invoice,
enqueue acknowledgement and the recorded `TemplateMissing` time, with no
provider submission, delay or delivery confirmation.

The case preserves the invoice and projection for investigation if it cannot
confirm the terminal failure. Once it verifies the failure, the normal
ownership checks protect invoice cleanup and the observed ETag protects
projection cleanup. The terminal submission record stays in Notification's
own inbox. [Notification TEST route](https://github.com/niobium-nz/Niobium.Notification/pull/20)

The deployed queue-metrics check reports a fixed diagnostic category if its
Application Insights read fails. A read that reaches its 60-second CLI
deadline returns a transport failure with empty output. The check can retry
one consecutive service or transport error while time remains in the
six-minute window. It requires all three queue instruments from the current
deployment. Caller cancellation propagates to the test runner.

TEST setup prepares the Application Insights access token in the Azure CLI
cache before the suite creates fixtures. The subsequent read uses the same
runner identity and resource. Setup reports only the command's fixed
diagnostic category on failure.

## Managed recipient-link verification

Candidate deployment tests arrange fresh, owned TEST invoices with active,
expired and revoked schema-5 recipient links before exercising the public HTTP
route. They verify that public reads leave the invoice version intact, and that
authenticated cancellation preserves a usable link and renders Cancelled.
Local cases check the exact expiry boundary, replacement observed by a reused
reader, and compatibility with payment and soft-delete writes. Fixture cleanup
validates schema 5 independently and follows the observed invoice's committed
history and conditional version.
[Managed-link validation](invoice-recipient-links.md#managed-link-validation)

The managed-operation case exercises owner and group authorization, 90-day
replacement, exact retry, superseded-link denial, revocation and committed
history. It opens the returned HTTPS URL on a hostname bound to the verified
TEST Function App and checks the same URL after revocation. The cleanup
verifier checks schema 6 and its history envelopes against the owned parent.

The loopback Table test enables issuance for one synthetic biller. It reads
the saved schema-7 checkpoint and committed history independently, verifies
the 90-day lifetime and public view, and checks that an eligible retry reuses
the frozen notification. The owning biller's replacement uses the Functions
handler and the real Table adapter. The replacement opens the invoice, the
original URL is denied, and another issuance retry adds no notification.

The TEST deployment enables managed issuance after the compatible harness
is released. Both notification cases require a fresh 90-day schema-7 link.
The manual-email case replaces that link as the owning biller, opens the
replacement URL and verifies the original frozen generation in the invoice.
The missing-template case checks the definitive failure projection for a newly
issued managed link and cleans up its owned fixture.
Core cases cover the expiry boundary and a revocation racing an already
accepted enqueue.

Before enabling issuance for the reference biller in TEST, deploy the
schema-7-capable trusted harness with issuance disabled. The hosted delivery
and manual email tests continue to render legacy links using the saved
credential. With managed issuance enabled, they verify the committed original
generation, lifetime and rejection of a mismatched credential. Verify the
original URL from the approved TEST mailbox against the deployed public route
before extending issuance beyond the pilot.

## Invoice-item resource-token verification (B07)

Azure [Table SAS access ranges](https://learn.microsoft.com/en-us/rest/api/storageservices/create-service-sas#specify-table-access-ranges) filter queries to the authorized range. The deployed point-read assertion therefore expects 404 for the second, out-of-range invoice and independently checks with the fixture credential that its item still exists with the same ETag. A query-only credential must reject an insert with 403.

Four local cases use the real Server resource-control registration and the pinned Table adapter to check an owned invoice partition, another biller, an omitted partition and a missing invoice. Every applicable control is checked, so an alternative registered grant cannot silently bypass a rejection. The granted permission must be Query with equal start/end partition keys.

Six deployed cases exercise `GET /rsas` through the real test host: missing/invalid bearer credentials, another biller, an omitted partition and a missing invoice are denied. An owning biller receives a signed read-only credential for its invoice-item partition. The suite uses that credential against real test Table storage to read its own line, reject a read from another existing synthetic invoice partition, and reject an insert. The original line's ETag remains unchanged. The fixture's normal ownership-checked cleanup also covers the marked insert probe if a regression unexpectedly allows it.

The complete resource-token response is a credential. These tests never log it or the SAS, and storage-probe failures report only status codes. They reuse existing signing/storage configuration and synthetic invoices; they create no Azure resources or external entitlements and never call this route in production. Q16's same-ID cross-biller key collision remains deferred: the tests establish the existing ownership boundary for distinct invoice IDs, not a migrated key schema or an audit of historical tokens/external role grants.

At the exporter-verification milestone, the deployed suite had 28 cases and
local integration had 51, including nine queue measurement and four Functions
resource identity cases. Each new feature commit must pass both deployed
suites before PR creation.

### Proposed biller-scoped item keys (B05)

**Historical probe.** See [biller-scoped item layout](#biller-scoped-item-layout)
for the implemented path and [item isolation](invoice-item-isolation.md) for rollout limits.

The Azure TEST probe adds marked rows to two synthetic biller partitions in the
existing item table. Both use the same invoice and line IDs. Each short-lived
read-only SAS is bound to one proposed composite partition. The test asks for
both fixture partitions in the same paged query, verifies all owned keys, checks
that the sibling point reads return 404 while the marked rows exist, and requires
403 for an insert. Cleanup uses the observed ETag of each marked row. The
[assessment](invoice-item-isolation.md#evidence-and-acceptance) describes the
remaining application and client verification for a rollout.

## Queue metric export verification (B07)

The deployed metrics case sends a synthetic invoice with notification disabled,
waits for persistence, then requires all three queue instruments in the existing
test Application Insights destination. It reuses the verified test Function App,
resource group and Azure workflow identity. The current workflow `buildVersion`
must match the host's `SERVICE_VERSION` with its existing prerelease suffix.
Queries filter by that version, test service name and this case's start time.
The test permits six minutes for export/ingestion, fails on missing configuration
or query access, and never logs settings, credentials or raw telemetry. See
[queue measurements](queue-observability.md) for exact assertions and limits.
No workflow inputs, resources, notification sends or production checks are added.

## Test-host failure diagnostics

After owned-fixture cleanup, the deployed test harness writes
`test-host-diagnostics.json` beside its TRX. It verifies the test Function App and
its existing Application Insights destination through the workflow's Azure
identity, reads the actual configured instance memory and HTTP concurrency, and queries aggregate
exception, worker-exit/restart, timeout and HTTP-status counts. The suite window
and preceding two hours are separate, as are the current application version and
other/unspecified versions. Host events need not carry the worker's version.

The query returns only fixed labels and nonnegative counts. A strict parser rejects
unexpected output; raw telemetry, exception messages, URLs, dimensions, settings
and credentials never enter the report. Missing/query-failed diagnostics record a
fixed failure stage and retain any independently verified memory configuration.
Empty, sampled or delayed telemetry is not proof of health or of a failure's cause.
Collection does not change test verdicts, retry requests, extend request timeouts
or replace either deployed suite. This helper runs only in the test harness;
production retains the existing five GET-only checks.

The capacity correction introduced two outstanding 100,000-line requests.
Both must return 400, leave their owned invoice ETags and history unchanged,
and permit a normal invoice write afterward. At that revision the candidate
suite had 44 cases and the suite from main had 39. Azure may route the
requests to different instances. The case sends no notification.

### Test storage recovery evidence

After verifying the deployed commit through `/health`, the deployed harness
writes `test-storage-recovery.json` to the deployed evidence artifact and adds
the same sanitized receipt to the GitHub Actions job summary. The candidate
job log records selected fields from a receipt that matches the tested commit.
A missing or invalid receipt produces a fixed diagnostic. The receipt records the
verified commit, capture time, storage account SKU and kind, and the account's
Blob versioning, soft-delete and point-in-time recovery settings.
It also records matching backup instances visible in Data Protection vaults
in the existing test resource group. The vault scan is bounded and records
partial coverage when a read fails or additional pages remain.

The evidence uses ARM metadata reads through the existing test workflow
identity. The report distinguishes unavailable reads from a completed scan.
Azure Storage redundancy replicates deletes and overwrites. Blob recovery
settings and Blob backup instances apply to blobs. A Table recovery claim
requires a recoverable Table data copy and a successful restore of an owned
invoice fixture. [Azure Storage redundancy](https://learn.microsoft.com/en-us/azure/storage/common/storage-redundancy) [Azure Backup support matrix](https://learn.microsoft.com/en-us/azure/backup/backup-support-matrix)

The test resource-group scan has no visibility into external vaults or
separately operated backups unless they are visible within that scope.
Measure recovered data age and restoration time in the authorized test
environment before reporting Q28's one-hour RPO and four-hour RTO targets
as met. The production read-only suite has its own evidence scope.

On 27 November 2026 the deployed inventory reported `Standard_LRS` on the
`StorageV2` test data account, seven days of Blob soft delete and disabled
Blob versioning. The test resource-group scan completed with zero visible
Data Protection vaults and zero matching backup instances. The receipt covers
that resource group. [Observed test receipt](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/46031132024/job/140615711470)

The deployed restore drill captures a serialized copy of one line from a newly
created synthetic invoice with a blank recipient. It conditionally removes
that owned line by ETag, confirms the row is missing, and reinserts the copy
through the StorageTable repository. The test compares the recovered line and
checks the parent version and committed history chain. The copy stays in the
runner's memory. `test-invoice-line-restore.json` records the exact commit and the
elapsed time for insertion and read-back. Account-level recovery, recovery from
a separately retained backup, and RPO/RTO measurement require a broader drill.

A second drill covers an unpaid synthetic invoice, its line, and every linked
committed revision and history part. It captures a temporary typed file with
the original Table keys and values. The drill uses the captured ETags to
remove the owned rows, confirms their absence, checks the file digest, and
restores with create-only inserts. The parent row is restored after its
dependencies. Read-back compares the typed rows and exercises the history
reader against the restored revision chain. The temporary file is deleted
when the drill closes. The uploaded `test-invoice-aggregate-restore.json`
contains the commit, counts and elapsed time.

The payment variant records and fully reverses a synthetic manual receipt through
the authenticated routes. The typed copy includes the payment records, their
postings, and the operation index. Before removing any rows, the drill validates
their ownership and their links to the committed invoice. After restoration, it
checks the balance and both operations through the API, replays both operations
against the restored index, and verifies that an additional reversal is refused.
It checks that the invoice retains its payment history and cancellation guard
with a zero settled balance. The uploaded `test-invoice-payment-restore.json`
includes the restored operation and index row counts.

### Recovery from a retained TEST Blob copy (B08)

The paid-invoice drill captures committed Table rows to a private, temporary
container in the existing TEST data account. It records a verified cutoff and
digest, reads the Blob back against its ETag, then commits an archive change
to the synthetic invoice. It verifies ownership, the archive marker and the
matching committed history reference on the observed parent version.
Generated fixtures require an empty legacy parent key across billers before
creation. Before preparing recovery lines, capturing the invoice or removing
rows, the drill requires the expected parent and observed ETag. A cleanup
retry checks for an empty parent set once its recorded parent is gone.
Ordinary fixture cleanup also requires Azure to acknowledge parent removal
before deleting dependent rows.
Conditional deletes simulate loss of the owned
invoice, history and payment rows. The drill restores the Blob checkpoint with
create-only writes, keeps the parent row last, and compares all serialized
values and keys. The TEST history, rendering and payment APIs verify the restored
checkpoint and balance.

The receipt records the fixture and storage account, both observed storage
versions, the UTC cutoff and the digest. The restore uses a fresh Blob client
to verify the receipt and private copy. Cleanup deletes the exact Blob version
and removes the container only when it is empty and still belongs to the run.
After an upload with an unconfirmed Blob version, the container stays available
for investigation even if its first listing is empty.

`test-invoice-retained-restore.json` records the verified cutoff, time of the
simulated outage, measured copy age, outage-to-verified duration, bytes and row
counts. It also exercises rejection of a cutoff more than one hour before an
outage. The one-hour recovery point and four-hour restore targets apply to this
owned invoice scenario. A scheduled capture cadence, retained copy protection
and recovery from loss of the whole storage account require further validation.

#### Split capture and restore rehearsal

The [TEST recovery rehearsal workflow](../.github/workflows/invoice-recovery-rehearsal.yml)
uses the existing test resources and keeps the `test-deploy` lock across the
phases. Follow the [rehearsal runbook](recovery-rehearsal-operations.md)
on reviewed `main`. Leave the run ID blank for normal selection.
The inputs below describe internal harness behavior. A
reviewed merge that changes the rehearsal workflow also exercises it using
the merge's verified feature deployment. The TEST jobs pin the reviewed harness
and the same deployed commit. The harness checks that commit at `/health`
and validates the TEST Function App and storage account. The workflow uses
the delivery policy to authenticate the exact build, deployment and trusted
TEST run against its reviewed main revision.

Set `TEST_RECOVERY_DRILL_RUN` to the same unique run ID and attempt, such as
`123456-1`, in both phases. Run the single retained-copy case with
`TEST_RECOVERY_DRILL_PHASE=capture` first. It writes a private handoff containing
the backup receipt and archived-row fingerprint. The workflow keeps the
handoff and checkpoint in private TEST containers. The capture job passes the
verified cutoff time, handoff digest and original attempt to the restore job.
A retried restore reuses the attempt that captured the copy. The restore and
cleanup jobs use `TEST_RECOVERY_DRILL_HANDOFF_DIGEST` from the same capture.
Cleanup also uses the captured synthetic ID in `TEST_RECOVERY_DRILL_INVOICE`.

Run `TEST_RECOVERY_DRILL_PHASE=restore` from a fresh process with that handoff
after at least 45 minutes from the verified cutoff and within one hour. The
runner verifies the exact copy and the archived row contents and ETags before
simulating loss. It restores and verifies the invoice, history and payment
position and saves the original timing report in private TEST storage. The
restore job publishes the sanitized report. An upload retry reads that
report and preserves the original measurements even after the capture window
closes. If saving the private timing report fails, a new capture is required
for measured timings. The original fixture and copy remain available for
inspection or explicit cleanup.

The dependent cleanup job starts after publication. It verifies the complete
archived or restored checkpoint and records the exact observed row versions in
a private plan before deleting rows. A retry uses that plan to finish the
same cleanup. Changed rows or an incomplete checkpoint without a plan stay
available with their private copies. The three jobs use the original
capture attempt and verify the same deployed TEST commit.
Cleanup plans use attempt-specific Blob names in one shared private TEST
container. A retry uses a create-only write for its own plan. Cleanup removes
the recorded Blob version and preserves the shared container. If the final
delete succeeds without an acknowledgement, a fresh retry uses the capture's
synthetic invoice ID to verify absence of the invoice and dependent Table
rows, and checks that the attempt's private copy containers are gone.
If a job is cancelled after capture, the original run and attempt identify its
private handoff for reviewed recovery with the same TEST commit.

The cross-biller scan checks ownership at the time of the read. A storage
cutover still needs a [writer fence and independent attribution](invoice-item-isolation.md#staged-rollout-and-rollback).

```sh
dotnet test --project src/Niobium.Invoicing.Deployment.Tests/Niobium.Invoicing.Deployment.Tests.csproj \
  --configuration Release \
  --filter 'FullyQualifiedName=Niobium.Invoicing.Deployment.Tests.DeployedInvoiceTests.Deployed_retained_blob_restores_the_committed_invoice_cutoff'
```

The ordinary delivery pipeline exercises the same-run rehearsal. The live
aged-copy result requires the dedicated runner and its own evidence report.

## Read-only production suite

Every merged PR starts production deployment followed by the separate
read-only suite. The merging agent must monitor the terminal result and
investigate failures immediately. Use the [production fixture inventory](environment-configuration.md#production-read-only-verification)
for masked coordinates, stored-token lookup and fallback handling. The
[reviewed workflow](../.github/workflows/azure-deploy.yml) invokes
[`read-only-fixture.py`](../scripts/read-only-fixture.py) for both merged
releases and current-release redeployment. The verifier supplies the existing
credential to the [HTTP client](../scripts/read-only-deployment.py).
Never create, modify or clean up production data to pass verification.

The route allowlist permits only GET health and invoice HTML reads on the configured service origin. Redirects, all other routes and all non-GET methods are rejected before network access. Five checks require the exact deployed merge SHA, missing-invoice behavior, missing-token behavior, successful existing test-invoice HTML and wrong-token rejection. Reports omit tokens, response content and billee fields. All five checks from the same client run inside the feature HTTP integration case, while its valid temporary test invoice still exists; local tests exercise write/route/redirect rejection and missing required fixture configuration.

## Remaining coverage and evidence

Follow the [delivery sequence](delivery-and-operations.md#required-delivery-sequence)
and [independent review handoff](pr-approval-handoff.md). Q25 assigns PR
creation to the branch author. Verify [active TEST deployment](reviewed-test-promotion.md)
before merge.

The resource-token cases verify invoice-item ownership for synthetic
principals. The [deployed registration tests](#deployed-test-environment-suite)
also exercise real Identity Profile creation and retrieval. Separate TEST
cases cover Notification receipts and individual invoice recovery. These
checks do not establish external entitlement administration, inbox delivery
or recovery of the whole account. The [progress ledger](implementation-progress.md)
records the limits of each result.


### Synthetic sign-in budget for scoped MCP acceptance

The private TEST email-code provider [permits five challenges per mailbox in an hour](https://github.com/niobium-nz/Niobium.Identity/blob/7afabbc384c4aa7b05f20d99b7f5d46d4ca338bd/src/Niobium.Identity.API.Core/Login.Email.cs#L62-L75). The fully opted-in first biller spends one code on initial read-only sign-in, three on independent directory/billee/issue grants, and one on the legacy draft sign-in (or read-only sign-in when drafts are disabled). It verifies first issuance through MCP rather than spending a sixth code to repeat a backend-only exchange. Normal baseline and dedicated exchange tests still exercise application-token issuance. The second equally authorized biller's grant is used to verify its own independently labeled records at matching IDs, not to work around a code limit.

An earlier TEST run completed the actual billee-to-invoice journey and then failed during legacy sign-in; its Invoicing 503 correlated with Identity 429 responses. Do not rotate accounts just to evade limits, increase Identity settings, or mistake that partial run for a full pass.

For the restoration preparation, ordinary deployed integration verifies the
actual GitHub run and attempt plus the exact health source/publisher/admission
marker and typed supported wire/persistence/OAuth values. Critical health keys
must use their canonical spelling, with no duplicate or ambiguous aliases.
The suite rechecks that complete release tuple at ordinary mutation boundaries,
including direct setup and destructive in-test/finally calls and the shared
notification/history/payment deletion callbacks after their waits. Drift latches
for the suite; later equal health does not admit new ordinary fixture mutations.
A guard on a single domain call or provider batch is not a transaction with its
internal writes. Repeated observations and exact ownership/version fences are
not atomic exclusion of an independent administrator's deployment.
Known synthetic storage creation coordinates are recorded before transport and
kept unconfirmed until acknowledgement or exact independent verification. A
failed initialization, uncertain result or final drift retains unresolved entries
without claiming any pre-existing data or guessing an unacknowledged row exists.
An absent row does not discharge a lost write acknowledgement for a synthetic
role or item probe; require terminal transport, or exact owned version-fenced
cleanup. A missing visual-cache header does not prove its parts expired: use a
bounded key-only exact digest range observation and retain custody if nonempty
or uncertain, without deleting residual parts based on a missing header.
The new custody report exposes ledger-entry counts (not unique live-row counts)
and a random correlation only. Its exact run-known synthetic/uncertain storage
coordinates, including stable configured reference owner IDs where needed, are
written only to a dedicated private TEST recovery Blob if conditional creation,
privacy and exact readback succeed within a bounded deadline. No raw ID appears
in this new report; existing explicit synthetic reference and recovery handoffs
retain their separately documented formats. Unknown server-assigned objects are
not fabricated from lost responses. Failure leaves private custody unconfirmed;
no business row is changed just to preserve the receipt.
Exact owned synthetic token-family revocation remains its separate narrow
credential cleanup, never replacement sign-in. The historical rollback drill
can rebind only its authenticated exact ABI1 target after its independently
verified hosted receipt. The staged protected workflow additionally supplies the
independently selected expected publisher SHA and fixed historical contract 1.
The future reviewed ABI2 transition must supply its verified expected contract,
not infer it from a missing marker. The current active predecessor
workflow does not yet project this extra environment input; its existing
trusted-main workflow protection and external native receipts remain necessary.
Historical rollback and split recovery runs have independent provenance and
must not be interpreted as ordinary current-run publication.
