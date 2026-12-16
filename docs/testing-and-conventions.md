# Testing, conventions and change recipes

Current cancellation/payment-history behavior and the versioned checkpoint fence are documented in [invoice lifecycle](invoice-lifecycle.md). Use the [public registration evidence](implementation-progress.md#public-registration-verification) for the two-user API checks and the [ChatGPT checklist](authentication-rollout.md#chatgpt-verification-before-cutover) for interactive verification. Historical counts below describe their named revisions.

## Executable evidence

The 2026-11-12 exporter-verification follow-up passed 123 unit and 51 local
integration cases, zero skips, after preserving explicit telemetry service
identity across the installed Functions resource detector. Four new cases verify
configured/absent name and version settings for metrics and traces. Both Release
builds passed with zero warnings/errors. Coverage is 92.25% combined: Contracts
100.00%, Core 90.92%, Server 91.61%. The candidate deployed suite has 28 cases,
including an actual current-deployment Application Insights assertion; live
results for the latest head are recorded in PR #18.

The B07 / Q28 #13 queue-measurement continuation on 2026-11-11 passed all 123
unit cases and 47 component/storage integration cases with zero skips. Nine new
cases collect the actual consumer's measurements through OpenTelemetry and cover
failure/cancellation, wall-clock changes, repeated delivery and enqueue metadata
boundaries. Combined authored line coverage is 92.14% (Contracts 100.00%, Core
90.92%, Server 90.84%). These are local results; deployed telemetry ingestion and
current-head CI require separate evidence. The 2026-11-12 delivery correction
resumes the already authorized normal feature pipeline. See
[queue measurements](queue-observability.md) and the latest
[progress checkpoint](implementation-progress.md#queue-measurements-continuation-2026-11-11).

[Core.Tests.csproj](../src/Niobium.Invoicing.Core.Tests/Niobium.Invoicing.Core.Tests.csproj) uses MSTest.Sdk 4.4.0, Moq 4.20.72, FluentAssertions 8.10.0, AutoFixture/AutoFixture.AutoMoq 4.18.1. [MSTestSettings.cs](../src/Niobium.Invoicing.Core.Tests/MSTestSettings.cs) enables method-level parallelization. `global.json` selects Microsoft.Testing.Platform. Use the verified [commands](configuration-and-development.md#toolchain-and-safe-commands), not guessed VSTest switches.

**Verified current local suite:** the unchanged unit suite passed 123 cases at the current main baseline; the resource-token follow-up passed 38 local integration cases, zero skipped in the opted-in run. Four new local cases cover the real registered item ownership controls. The main baseline had 60 unit cases; original discovery had 26. Counts include data rows. The preceding debug-view change's authored application line coverage was 91.82%: Contracts 100.00%, Core 90.92%, Server 87.88%. New live CI evidence must be verified for the pushed head separately. CI enforces 90% combined and 80% per module using the union of local suite coverage; generated sources are excluded. The conflict-resolution follow-up verified the earlier 114/16 suites against a normal Release build with style enforcement enabled. Exact commands, historical baseline results and remaining blockers are in the [implementation ledger](implementation-progress.md).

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

The [integration guide](integration-tests.md) documents opt-in isolation, cleanup and commands. Storage tests skip without the emulator endpoint; skips are not passing storage evidence. The deployed suite uses the actual test host, storage, incoming queue and Notification enqueue path. External profile provisioning and provider receipts are outside its assertions. Twenty Node policy tests and thirteen Python tooling tests cover pre-merge validation, authenticated readiness without workflow PR creation, coverage union, real test resource configuration and read-only production request boundaries.

Seven deployed cases passed after test deployment in [run 41039036249](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/41039036249), zero failed/skipped. Their terminal CI result must still be verified for every subsequent feature commit. Still outside their coverage: direct-resource authorization in Azure, external profiles, Notification inbox/provider crash recovery, delivery confirmations and backup/restore. No load-test result, recovery SLA or production guarantee is claimed.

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
| Billing calculation or new field | [data](domain-and-data.md), `Invoice.BuildNew`, `InvoiceDomain.UpdateAsync`, both InvoiceExtensions classes | Decide policy, trace request->snapshot->storage->HTML/message, test meaningful boundaries; review compatibility |
| Endpoint/auth change | [API](api-and-messaging.md), [security](security.md), `NewInvoice.Run`, matched middleware | Trace trigger plus application checks and direct-resource access; test actual HTTP status/result execution |
| Persistence/key change | [data](domain-and-data.md), `UpsertFlow`, matched table adapter | Review all key builders/clients and old records; test concurrency/partial failure; agree migration separately |
| Notification change | `EmailFlow`, [Notification boundary](niobium-integration.md#notification-boundary), Q11 | Preserve biller->sender mapping, MessageId and reconstruction inputs; test failures before/after enqueue and downstream behavior |
| Dependency upgrade | csproj files and [provenance](niobium-integration.md) | Compare resolved graph/pinned implementations, rerun relevant tests, inspect registration/mapping/serialization changes |
| Deployment change | [delivery](delivery-and-operations.md), both workflows, azure.yaml hooks | Check exact event/branch/conditions and secret flows; authorization before any dispatch/deploy |
| Documentation/XML only | [coverage](discovery/coverage.md), [validation](discovery/validation.md) | Verify source/decisions, links, XML and unchanged C# non-comment tokens/directives; no runtime fixes |

Compatibility/versioning rules beyond current workflow version strings are Unknown. No supported public API version prefix is declared. Coordinate DTO/event/schema changes with consumers, especially direct table clients; no silent symbol renames or spelling corrections (`Anually`, `Occurried`, `GetEmbededResourceAsStringAsync`).

The owner now requires tested feature deployment before PR creation and one valid approval of the current PR head before merging, followed by automatic production deployment and read-only verification. See [delivery](delivery-and-operations.md) for enforcement and the remaining repository protection administration; no externally enforced branch rules or release SLA is assumed. [LICENSE.md](../LICENSE.md) contains an MIT license with its existing Microsoft copyright notice. Preserve license notices; the notice is observed text, not proof of provenance for every dependency. Dependency license/distribution obligations need their own review when changing or distributing packages, including the resolved assertion library; no compliance conclusion was reached here.

The 2026-10-31 correction replaces the deployed sink case with real queue ingestion and real Notification enqueue, adds owner-requested persistent test-fixture generation, and adds the production read-only client. Run [41053195543](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/41053195543) passed all eight deployed cases and all five read-only checks against test, but its automatic-PR job failed on the repository's Actions setting. The follow-up adds a ninth deployed case for fixture-ID collisions and stronger cleanup ownership checks; its latest-head CI result must be verified separately.

PR #6 review adds two deployed reference-lifecycle cases, bringing the suite to eleven, and expands the Node policy suite to seventeen cases. The latter reject forged green workflow names, altered/missing trusted pipeline files, privileged feature contexts and stale successful runs; they also cover package-file renames in both directions. The Python suite remains thirteen cases. Local policy/build results and live results for each updated head are recorded separately in the implementation ledger and PR.
