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
  It checks a strictly versioned **flat fictional profile**: exact
  expected invocation count and successful counters; every invocation's
  definition/execution correspondence and Passed result; no duplicate,
  missing, mismatched or nested results; each exact required method once.
  The fictional structural hierarchy must be exactly located and namespaced;
  unknown or duplicate/nested semantic elements anywhere beneath accepted
  result/definition/summary/counter nodes refuse. Optional StdOut/StdErr are
  bounded opaque text leaves only; they cannot embed further structures.
  Invalid coordinates, wrong test-source identity for candidate vs
  pinned-main, or observed/expected drift refuses before parsing.
- `scripts/test_summarize_deployed_acceptance.py` builds wholly fictional
  XML in memory. On this exact proposed source, 20/20 local synthetic
  unittest cases passed, including output nonprojection, both coordinate
  modes, incomplete/contradictory aggregate, selected method missing or
  duplicated, wrong test/exec mapping, skip/fail, malformed/foreign
  namespace and unexpected nested invocation/definition/counter structure,
  strict primitive/JS-safe coordinates, grammar/size/node/depth limits. No actual historical
  artifact or result content was accessed to develop these tests.
- This version intentionally refuses multiple/nested results, unknown
  counters or a new TRX grammar. Current actual Microsoft Testing Platform
  output shape **has not been qualified** by this prototype. First run
  an ordinary isolated toy runner using only fictional tests to check its
  actual emitted schema (including data rows, exact counters, optional
  namespaces and class/method details). Change the versioned profile
  with independent review if required; never reinterpret an unfamiliar
  shape as successful or silently omit unsupported invocations.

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
