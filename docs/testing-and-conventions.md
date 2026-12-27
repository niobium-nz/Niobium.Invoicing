# Testing, conventions and change recipes

Current cancellation/payment-history behavior and the versioned checkpoint fence are documented in [invoice lifecycle](invoice-lifecycle.md). Use the [public registration evidence](implementation-progress.md#public-registration-verification) for the two-user API checks and the [ChatGPT checklist](authentication-rollout.md#chatgpt-verification-before-cutover) for interactive verification. Historical counts below describe their named revisions.

## Choose the checks

Start with the [change recipes](#change-recipes), [build commands](configuration-and-development.md#toolchain-and-safe-commands)
and [integration suites](integration-tests.md). Check the actual
[Azure Deployment job](../.github/workflows/azure-deploy.yml) for current
commands and thresholds. The historical inventory below is not a test list
for this revision.

## Executable evidence

The build for PR #104 passed 340 Core and 326 local integration
cases. The candidate and trusted suites each passed 86 cases against Azure
TEST. The [release record](implementation-progress.md#public-registration-verification)
identifies the exact commit and distinguishes the tested API from live
ChatGPT sign-in. Check the results for each new revision before release.

### Earlier test milestones

The 2026-11-12 exporter-verification follow-up passed 123 unit and 51 local
integration cases, zero skips, after preserving explicit telemetry service
identity across the installed Functions resource detector. Four new cases verify
configured/absent name and version settings for metrics and traces. Both Release
builds passed with zero warnings/errors. Combined coverage reached 92.25%
(Contracts 100.00%, Core 90.92%, Server 91.61%). The candidate suite had
28 cases, including an Application Insights check for the deployed revision.
PR #18 records those results.

The B07 / Q28 #13 queue-measurement continuation on 2026-11-11 passed all 123
unit cases and 47 component/storage integration cases with zero skips. Nine new
cases collect the actual consumer's measurements through OpenTelemetry and cover
failure/cancellation, wall-clock changes, repeated delivery and enqueue metadata
boundaries. Combined authored line coverage was 92.14% (Contracts 100.00%, Core
90.92%, Server 90.84%). These local results required separate evidence for
deployed telemetry ingestion. The 2026-11-12 delivery correction resumed
the feature pipeline. See [queue measurements](queue-observability.md) and the
[progress checkpoint](implementation-progress.md#queue-measurements-continuation-2026-11-11).

[Core.Tests.csproj](../src/Niobium.Invoicing.Core.Tests/Niobium.Invoicing.Core.Tests.csproj) uses MSTest.Sdk 4.4.0, Moq 4.20.72, FluentAssertions 8.10.0, AutoFixture/AutoFixture.AutoMoq 4.18.1. [MSTestSettings.cs](../src/Niobium.Invoicing.Core.Tests/MSTestSettings.cs) enables method-level parallelization. `global.json` selects Microsoft.Testing.Platform. Use the verified [commands](configuration-and-development.md#toolchain-and-safe-commands), not guessed VSTest switches.

At the resource-token milestone the unit suite passed 123 cases and the
local integration suite passed 38 with storage enabled and zero skips.
Four new local cases covered registered item ownership controls. Earlier
baselines had 60 unit cases on main and 26 at discovery. Counts include
data rows. The preceding debug-view change measured 91.82% application
line coverage (Contracts 100.00%, Core 90.92%, Server 87.88%). The earlier
conflict-resolution follow-up verified the 114 unit and 16 integration
cases with Release style enforcement. The [implementation ledger](implementation-progress.md)
records the commands, results and remaining blockers.

The following historical inventory describes those scenarios. For new
revisions CI requires 90% combined and 80% per module using the union of
local suite coverage, excluding generated sources.

| Suite | Count | Evidence | Limits |
| --- | --- | --- | --- |
| IssueFlowTests | 4 | Notification selection, child-flow ordering and cancellation forwarding | Mocked child flows |
| UpsertFlowTests | 8 | New invoice, pre-freeze replacement, party lookup, cancellation, totals and overpayment | Synthetic repository fixture |
| EmailFlowTests | 19 | Token preservation, freeze-before-enqueue, failure ordering, stable notification parameters | Controlled broker; no provider receipt |
| HTMLFlowTests | 31 | Saved-token authorization, read-only draft/frozen debug viewing, HTML/URL encoding, localization and line rendering | No browser or Functions HTTP binding |
| InvoiceValidationTests | 37 | Shared identity/ownership/currency/date/item/overflow checks, null/empty defaults, unchanged quantity/rounding policy | U01 business decisions remain open |
| InvoiceReplayTests | 17 | Exact/frozen replay, stale/concurrent writes, known partial recovery, unknown-outcome blocking, legacy tokens, stable defaults and JSON compatibility | Mocked failure injection; no automatic abandoned-writer recovery |
| ContractCalculationTests | 7 | Public monetary helpers, overflow and invoice-item construction | Existing quantity/rounding behavior, not a new policy |
| TransportEntryTests | 7 | Health response, public-view guards and actual Service Bus parse/sanitize entry point | Host-independent transport component checks |
| StorageFlowTests | 9 | Real registration/adapters and local Table HTTP calls, ETags/stale rejection, competing claims, partial checkpoint repair, replay/public HTML and registered item ownership grants | Azurite; synthetic profile and controlled outgoing broker |
| HttpBoundaryTests | 12 | Installed token parser, ASP.NET status result execution, issuance notify suppression and manual email key/route binding | Does not run Functions middleware or a deployed host |
| EmailInvoiceTests | 3 | Await shared flow before empty 201, forward biller/invoice/cancellation and propagate failures | Controlled flow; real Functions key enforcement is checked by the deployed suite |
| DebugInvoiceTests | 7 | Function-key GET binding, executed HTML/no-store result, invalid IDs, awaiting/cancellation and missing-invoice errors | Controlled flow; real key enforcement is checked by the deployed suite |

The [integration guide](integration-tests.md) covers local isolation,
cleanup and commands. Without the emulator endpoint the storage cases skip.
Only an opted-in run verifies storage behavior. At the debug-view
milestone, 20 Node and 13 Python tests covered delivery policy, readiness,
coverage, fixture configuration and production request boundaries.

An [earlier deployment](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/41039036249)
passed seven tests with no skips. That run did not exercise Azure resource
authorization, external profiles, provider recovery, delivery confirmations
or restores. The [deployed suite](integration-tests.md#deployed-test-environment-suite)
now exercises verified email registration, Profile operations and user
isolation. Check the scope of each run before relying on it for release.

An additional outside-repository S01 verification used the built Server registrations, matched resource controls/signature issuer, synthetic claims/credentials and mocked invoice lookup. Eight assertions checked the absence of an application InvoiceItem descriptor, owned-partition bounds in the grant and locally generated SAS, rejection of omitted/empty/unowned/biller-key partitions, and preservation of the Invoice personalized grant. The external entitlement store was replaced with an empty synthetic provider. This is recorded evidence, not a tracked CI test or an audit of deployed identities/entitlements.

## Observed conventions and quality settings

- Contracts/Core use `Niobium.Invoicing` root namespace; domains/flows/options add subnamespaces; Server uses `Niobium.Invoicing.Server`. Contracts/Core now use file-scoped namespaces following the main formatting update. Primary constructors inject dependencies; private/internal helpers are common.
- Methods conventionally use Async suffix and CancellationToken. Pass tokens where supported, but review inherited behavior rather than claiming automatic cancellation/rollback.
- Flows coordinate, domains transform/render/save, repositories abstract persistence. `IFlow` and framework assembly scanning determine DI discovery. Preserve attributes and inheritance when adding a component.
- Public DTOs are mutable properties, with selected C# required members. Nullable annotations are enabled. There is no automatic validation merely from this style.
- Contracts/Core enable recommended .NET analyzers, code style in build and TreatWarningsAsErrors. Existing exclusions are CA1848, CA2254, CA1305, CA1310, CA1711, CA1852; Core also excludes CS8618. Server does not adopt the same warning policy. Do not generalize one project's settings to all projects or add suppressions to hide regressions.
- [.editorconfig](../.editorconfig) prefers four spaces, CRLF, a final newline, explicit types, and specific qualification/style rules. Existing files vary in BOM/newline/style. Preserve local conventions rather than running a repository-wide formatter.
- Test names describe scenarios with underscores; Moq verifies boundaries. Do not confuse a test's descriptive name with evidence beyond its assertions.
- No persistent XML output setting was enabled by this documentation change. Temporary compiler validation is recorded in [validation](discovery/validation.md).

The test project declares a CodeCoverage package Update of 18.10.0, but **MSBuild evaluation and assets resolve 18.11.0** through MSTest.Sdk. Record declared and effective settings separately; no dependency upgrade was made.

## Change recipes

| Change | Read / representative code | Required checks for authorized implementation work |
| --- | --- | --- |
| Billing calculation or new field | [Calculation policy](invoice-calculation-policy.md), [validation](billing-validation.md), [model ownership](model-contracts.md) | Trace requests through storage, history, HTML and messages. Test accepted boundaries and preservation of historical values |
| Endpoint/auth change | [API](api-and-messaging.md), [security](security.md), [application contract](../src/Niobium.Invoicing.Integration.Tests/ApplicationReleaseContractTests.cs) | Trace trigger, middleware and application guard. Test actual HTTP status, actor permissions and cross-owner denial. Check serializer and semantic revisions |
| Persistence/key change | [Model ownership](model-contracts.md), [history](invoice-history.md), [item layout](invoice-item-isolation.md), [recovery](invoice-recovery.md) | Check key builders, old writers, committed references and direct readers. Test concurrency and partial failure. Migration needs separate approval |
| Notification change | `EmailFlow`, [receipts](invoice-lifecycle.md#provider-delivery-receipts), [queue contracts](release-rollback.md), Q11 and Q28 | Preserve sender mapping and frozen replay identity. Test failure before and after enqueue, late and duplicate receipts, and notification contract compatibility |
| Dependency upgrade | csproj files and [provenance](niobium-integration.md) | Compare resolved graph/pinned implementations, rerun relevant tests, inspect registration/mapping/serialization changes |
| Deployment change | [Delivery](delivery-and-operations.md), [protected activation](reviewed-release-activation.md), [environment inventory](environment-configuration.md) | Check workflow event, source, privileges, settings, hooks and exact deployment proof before dispatch or deployment |
| Documentation/XML only | [coverage](discovery/coverage.md), [validation](discovery/validation.md) | Verify source/decisions, links, XML and unchanged C# non-comment tokens/directives; no runtime fixes |

Check [release compatibility](release-rollback.md) before changing any wire
contract. Preserve legacy spellings unless a separately reviewed compatibility
change authorizes a rename, including `Anually`, `Occurried` and `GetEmbededResourceAsStringAsync`. Keep consumer and direct-storage compatibility
explicit. Follow the [delivery sequence](delivery-and-operations.md#required-delivery-sequence)
and [independent approval handoff](pr-approval-handoff.md) for every push.

[LICENSE.md](../LICENSE.md) contains an MIT license with its existing Microsoft copyright notice. Preserve license notices and check dependency provenance separately. Dependency license/distribution obligations need their own review when changing or distributing packages, including the resolved assertion library. This guide makes no compliance determination.

### Earlier delivery pipeline checks

The 2026-10-31 correction replaced the deployed sink case with real queue ingestion and real Notification enqueue, added persistent test fixtures and introduced the production read-only client. Run [41053195543](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/41053195543) passed all eight deployed cases and all five read-only checks against test, but its automatic-PR job failed on the repository's Actions setting. The follow-up added a ninth deployed case for fixture-ID collisions and stronger cleanup ownership checks.

PR #6 added two deployed invoice fixture lifecycle cases, bringing the
suite to eleven. It also expanded the Node policy suite to seventeen tests
covering forged workflow names, altered or missing pipeline files,
privileged feature contexts, stale runs and package file renames in both
directions. The Python suite then had thirteen tests.
