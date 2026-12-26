# Fixed deployed acceptance receipt: source-only prototype (#156)

This **non-deploy WIP** proposes a pure parser for future verification of
named, unskipped successful test methods. It is not a review, a protected
deployment status, artifact acquisition, a release verifier, or an automatic
merge grant. Current deployed runs remain evaluated using the existing
genuine required gates and exact independently reviewed source.

## Why and scope

The actual #179/#180 native integration jobs expose complete passing
aggregates but sometimes suppress the individual passing method output.
An independently verified full unfiltered result plus the exact mandatory
test source is useful, but should not be described as a directly observed
named test receipt. See [the #156 design note](https://github.com/niobium-nz/Niobium.Invoicing/issues/156#issuecomment-8098646268).

The current prototype defines a small **fixed**, source-reviewed profile of
non-data-row deployment methods: the operations page's mandatory owned
directory case, ordinary first scoped-write case, and scoped owned
lifecycle case. It emits only the corresponding fixed labels (each occurs
exactly once and passed), complete invocation totals, suite type, and
already independently established exact release/test/publisher/run/attempt
coordinates. Result names, raw XML, test IDs, execution IDs, output, paths,
fixture records, credentials and arbitrary messages never enter the
summary or fixed error categories. A passing parent method confirms that
method's execution, not separate per-statement telemetry: nested
assertions still require exact source review.

## Pure boundary and synthetic evidence

- `scripts/summarize_deployed_acceptance.py` is a pure function, no CLI,
  filesystem, environment, network, cloud or credential use. Only
  explicitly supplied bounded UTF-8 synthetic TRX is accepted in this WIP.
  It checks a strictly versioned **flat MSTest v4.4.0 receipt profile**:
  exact expected invocation count and successful counters; each invocation's
  definition/execution/result/entry correspondence and Passed outcome; no
  duplicate, missing, mismatched or nested results; each exact required
  method once. The root requires exactly seven uniquely namespaced blocks:
  Times, TestSettings, TestLists, TestEntries, TestDefinitions, Results
  and ResultSummary. Times contains only four bounded opaque timestamp
  fields; settings contains the default settings name, a nonzero identifier,
  and a single Deployment leaf with bounded opaque deployment-root metadata.
  Exactly the two standard test lists are accepted by canonical UUID and
  fixed name. Each entry and result has the same exact test and execution
  identity as its definition and belongs to the standard uncategorized list;
  entry order is not identity. The entire flat grammar has explicit
  emitted attribute sets: root run ID shape only, known opaque run/test
  names and runner/path/timing fields bounded and nonprojected, root and
  container attributes exact, fixed unit-test type, normalized results
  directory equal to the execution ID, and the producer's Completed
  summary. Unknown, foreign or unsupported attributes (including future
  semantic/hierarchy extensions), non-whitespace body or tail text,
  duplicates and nested or unexpected elements refuse uniformly.
  Optional StdOut/StdErr remain bounded opaque text leaves only, with
  no attributes or embedded structure. Neither root run ID, timestamp,
  path nor deployment metadata establishes provenance. Invalid coordinates, wrong test-source
  identity for candidate vs pinned-main, or observed/expected drift refuses
  before parsing.
- `scripts/test_summarize_deployed_acceptance.py` builds wholly fictional
  XML in memory. On this exact proposed source, 35/35 local synthetic
  unittest cases passed: strict four-block metadata, unique lists,
  normalized UUIDs, exact entry/result/definition bindings, the complete
  prior and expanded attribute schemas, fixed result type and execution
  association, missing/duplicate/nested/foreign/unknown fields, bounded
  nonprojected opaque values and the previous count/coordinate assertions.
  No actual historical artifact or result content was acquired to develop
  these tests.
- A separate, single isolated [fictional hosted runner proof](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52000816442)
  ran MSTest.Sdk 4.4.0 with .NET SDK 10.0.405: two fictional flat test
  methods passed 2/2, and the runner's fixed structural diagnostic
  corroborated the four additional metadata blocks, two entries,
  definitions and results, exact fictional method roster and 16 counters.
  Its previous strict parser correctly refused the then-unrecognized
  grammar, so that diagnostic job itself concluded failure. The present
  source-only correction uses the observed shape and official TestFX
  v4.4.0 source at [a81dff85: metadata](https://github.com/microsoft/testfx/blob/a81dff85c81f88b1cd0421619225b1037341d201/src/Platform/Microsoft.Testing.Extensions.TrxReport/TrxReportEngine.Metadata.cs#L93-L133)
  [a81dff85: flat results/entries](https://github.com/microsoft/testfx/blob/a81dff85c81f88b1cd0421619225b1037341d201/src/Platform/Microsoft.Testing.Extensions.TrxReport/TrxReportEngine.Results.cs),
  [a81dff85: definitions](https://github.com/microsoft/testfx/blob/a81dff85c81f88b1cd0421619225b1037341d201/src/Platform/Microsoft.Testing.Extensions.TrxReport/TrxReportEngine.Results.Definitions.cs)
  and [a81dff85: root/constants](https://github.com/microsoft/testfx/blob/a81dff85c81f88b1cd0421619225b1037341d201/src/Platform/Microsoft.Testing.Extensions.TrxReport/TrxReportEngine.cs).
  This correction has not rerun the hosted fixture, read its raw report, or
  qualified the actual deployed application output. See [receipt](https://github.com/niobium-nz/Niobium.Invoicing/issues/156#issuecomment-8102116089).
- The narrow profile intentionally refuses multiple/nested results, test
  category/property/attachment extensions, unknown counters and unfamiliar
  grammar. Data rows and the full production roster remain unqualified.
  Do not reinterpret an unfamiliar report as successful or silently omit
  unsupported invocations. Any future trusted activation requires separate
  exact review, authorized runner integration and actual qualification.

## Future trusted integration (separate reviewed change)

The pure function cannot establish origin from arbitrary supplied
coordinates. Before using it in a future approved ordinary method-result
receipt, a trusted reviewed controller must establish the release
candidate, pinned publisher, test source, workflow run/attempt, actual
successful complete test step and current native deployment using the
normal existing admission; verify its independently observed coordinates
against the exact expected context. Candidate vs pinned-main test-source
identities are distinct from the deployed release source. Bind an exact
expected invocation count and fixed method profile to reviewed source
without selecting from an observed result or allowing untrusted workflow
input to supply arbitrary names or counts. This prototype verifies all
*supplied* invocations against the exact expected count and the three
fixed required names. A matching count alone is not proof every other
expected test ran: establish a separately reviewed full expected identity
roster, including data-row-aware identities, from the trusted source/runner
profile for any future claim of full exact roster completion. When the
test set changes, review the expected counts/identity roster/profile as
part of that change.

Run the parser only in that future authorized runner scope on its own
newly emitted exact result; never fetch/materialize a restricted prior
TRX, collect arbitrary stdout, add a generic artifact extraction surface,
or rerun a historical test solely to reconstruct a receipt. Use exact
scoped output and a fixed schema that can be read by the independent
reviewer without exposure of business data. Preserve ordinary complete
aggregate/coverage, active deployment, actual native required status,
independent code/security review and genuine 5he11 approval. Treat the
new receipt as supplementary evidence until the actual reviewed
integration and normal gate behavior qualify. No new privilege, storage
or actual operation is authorized or changed by this WIP.
