# Exact reviewed release-controller installation

<a id="rule-activation"></a>

<!-- rule:activation -->
Check the protected `PIPELINE_FILES` registry before editing deployment code. Prepare exact replacement blobs and the complete predecessor manifest in one reviewed change. Activate separately with only the reviewed replacements and removal of their staging records. Keep the workflow and publisher coupled. Require exact package proof before Azure work. No runtime or unrelated documentation changes belong in activation.
<!-- /rule -->

This is an engineering release procedure, not an operator script. The existing
protected main rules, native active TEST deployment requirement, independent
review, exact-head deployed suites and production/package workflows remain
unchanged. Do not introduce active pipeline bytes by direct push or run a
historical/unreviewed workflow.

Compare the [active registry](../scripts/delivery-policy.cjs) with the
[activation checks](../scripts/reviewed-pipeline-activation.cjs) and
[contract tests](../scripts/reviewed-pipeline-activation.test.cjs).
Read `.github/reviewed-pipelines/activation.json` from immutable main
when a transition is staged. It selects the exact replacements.
A past installation's path count or blob list never authorizes a new one.

For the coordinated prospective [Identity trigger-only v2 transition](identity-trigger-only-v2.md), the retained staged preparation manifest must match exact final local Git blobs to pass the source contract. That local data is not itself activation or the native replacement gate. The independently reviewed native transition preserves existing protection until the genuine v2 proof is established; neither the old reader nor a synthetic v1 success may bootstrap it. The historical ordinary installation below does not authorize new execution.

## Installation receipts

The two-phase installation was performed as separate protected reviewed
changes:

- Preparation [#168](https://github.com/niobium-nz/Niobium.Invoicing/pull/168),
  merged `ac294844dba08a34eccf95dcfeaec9443cc4466f`, [independent exact-head
  approval](https://github.com/niobium-nz/Niobium.Invoicing/pull/168#pullrequestreview-6512157783),
  both actual TEST suites 118/118 and [standard PROD read-only
  acceptance](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51891896645).
- Activation [#169](https://github.com/niobium-nz/Niobium.Invoicing/pull/169),
  merged `cdd45fba22503a6b9e3e662961a2013be67f700f`, the exact five-path
  tested tree `5b65835bd1ea14482740f4745748236793b13ae8`,
  [independent exact-head approval](https://github.com/niobium-nz/Niobium.Invoicing/pull/169#pullrequestreview-6512386563),
  both actual [TEST suites](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51892547126)
  118/118 each. The actual private TEST release package was retained and
  independently observed via the bounded public digest receipt and exact
  running release provenance. [Standard PROD delivery](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51897975489)
  then passed all five exact-merge read-only checks and retained the private
  package receipt. The existing configured fixture credential fallback passed;
  automatic stored-credential read access remains unqualified (#137).

The installation did not enable optional incompatible-session mutation,
reviewed promotion, signed-client activation, rollback or new application
configuration. The corresponding current-release manual operation, actual
restoration and external-client acceptance remain distinct gates.

## Prepare the reviewed publisher once

Choose a `feature/reviewed-release-*` preparation branch from the actual
current main after the signed-TEST client contract is independently reviewed,
merged and accepted. Keep the currently protected active Azure Deployment
workflow, `scripts/deployment_identity.py`, Azure template, coverage,
TEST credential and storage recovery helpers byte-identical to the predecessor.
The new compatible reviewed-main TEST publisher helper supports its old caller
as well as the next workflow; the new release custody, promotion, manual
release, OAuth reconciliation and source-proof helpers are additive. The
runtime must be capable of reporting the new package provenance while the
ordinary old publisher still works. Do not enable optional signed-client,
session invalidation, promotion App, restore or production feature settings
during installation.

Review the full new workflow and Python publisher as inert files under
`.github/reviewed-pipelines/`. Prepare its exact **committed Git blob** manifest
at `.github/reviewed-pipelines/activation.json`, using schema 1:

- `base`: an object mapping every current `PIPELINE_FILES` protected path to
  its actual Git blob SHA in the preparation tree, including the reviewed
  additive controller/helper bytes. Do not use branch names, commit SHAs
  instead of blob IDs, placeholders, or the candidate's later generated files.
- `replacements`: exactly the two fixed path/staged-path pairs
  (`.github/workflows/azure-deploy.yml` / its inert copy, and
  `scripts/deployment_identity.py` / its inert copy), each with the SHA of its
  reviewed staged blob. For later maintenance of an already known protected helper,
its deterministic staged location is `.github/reviewed-pipelines/protected/`
followed by its full source-relative path. The trusted registry cannot be
redefined by a candidate; use a nonempty exact subset, and couple both active
workflow/Python publisher files whenever either changes.

The existing local delivery-policy test entry point now verifies this actual
committed manifest against the exact Git tree when the preparation candidate
is tested in GitHub Actions; partial staging, missing manifest and stale
protected blob identities fail. The credential-free package-only workflow
also runs automatically on every exact release-controller candidate push;
reviewers verify its exact-head result during this first preparation because
the predecessor remains active. The updated immutable `PIPELINE_FILES`
registry includes both the credential-free package workflow and the actual
package-only proof program; subsequent ordinary preparations must match these
reviewed bytes, or use the exact reviewed staged replacement mechanism. Matching
successful job/step labels cannot substitute for immutable source provenance.
The existing active publisher certifies the preparation with its normal
candidate and independent pinned-main TEST tests; obtain real independent
approval and a successful active native TEST deployment and merge normally.
The ordinary previous production workflow still applies. The no-op
environment deployment:false compatibility canary runs on the reviewed main
installation, without cloud credentials or a deployment record. If the
existing environment uses an incompatible custom protection rule, report the
actual result before activating non-deployment jobs.

## Activate only the exact reviewed pair

After preparation is merged and actual hosted contract results are verified,
create an independent `feature/reviewed-release-*` activation candidate
from the exact prepared main. For the first installation its entire diff is exactly five paths: replace
the active workflow and Python publisher with their reviewed staged blobs,
and delete the two inert copies plus `activation.json`. A future known-helper
transition may select a different exact nonempty reviewed subset; its diff is
exactly the selected modified protected paths, their removed staged copies and
the removed manifest. The pair remains coupled. No unreviewed runtime feature
changes, role assignments, protected source additions/deletions/renames or
unrelated docs can hitch a ride on this one-use transition.

The immutable main controller compares the complete protected predecessor,
the two pinned replacements and their staged main blobs; independently
checks that the candidate's Git compare has only the planned replacements
and staging-record removals, and that the records are absent from the candidate.
An ordinary exact workflow uses mode `active`; the reviewed coupled publisher
transition yields `activation`, and a known protected-helper-only replacement
yields `helper-activation`. The new workflow's TEST preparation rechecks that
exact mode using the trusted main checkout. During the coupled publisher
activation it uses the reviewed inert publisher for preparation (which supports
the new outputs); ordinary and helper-only transitions use the unchanged active
publisher. All release-controller activations also require the exact credential-free
package-only workflow's completed actual package and synthetic provenance upload
before any Azure-bearing job: the initial admission waits only a bounded period
for that exact branch/source/attempt and refuses genuine failure, and subsequent
publisher rechecks authenticate the successful current attempt again and record
its exact public run/attempt ID. Subsequent dedicated preparation branches
also receive this automatic gate even while their active publisher remains
unchanged; the very first preparation still uses the predecessor workflow
and its exact hosted result is checked before native merge. All imports are from the
pinned main scripts, not candidate code, before the later exact candidate
publish. The current workflow must otherwise validate both deployed suites
and native active TEST deployment with normal independent review. The
credential-free package proof is also freshly generated for this exact head.

A native reviewed merge consumes the manifest and staged copies, leaving
only active publisher mode. The reviewed controller still rejects any future
unreviewed workflow or protected helper change. A known helper can be updated
through its own exact reviewed staged transition rather than forcing new file
names. If a helper changes an interface used by immutable-main preparation or
the active publisher, keep the bootstrap compatible or include the necessary
coupled replacements. Changing the registry itself is a distinct reviewed
contract change: preserve/version the historical inventory for earlier custody
receipts rather than applying newly protected paths retroactively. Any later
publisher change starts a new reviewed preparation, never an arbitrary branch override.
The normal merged PROD path independently verifies the actual deployed
package and read-only fixture; no history revert or optional session revoke
just because the controller was activated.

## Ordinary invoice item placement (#164)

**Superseded, 28 December 2026 NZDT.** The prior explicit-tier/layout compiler
binding from #185/#186 was inert preparation and did not activate scoped
migration. Do not activate that staged layout program or request TEST/PROD
environment layout declarations. The owner instructed restoration of the
original invoice and item keys, preserving existing historical scoped data and
rejecting conflicting IDs before business creation. See
[the new contract and acceptance gates](invoice-item-isolation.md).

The previous protected predecessor remains the active publisher until a
separately reviewed compatible change. The inert prepared successor can inspect and classify offline old compiled packages
without the marker and exact restored packages with immutable assembly metadata
`InvoiceIdAdmissionContract=2`. The publisher and operational rollback are
**historical predecessor only**. Before first activation, independently verify
the actual current TEST and PROD historical native receipt and retained immutable
PE as ABI1. A missing health marker is recorded as `historical-unmarked`, not
classified as a general storage ABI. This controller itself can only publish
verified ABI1 packages and must be replaced before ABI2 can ever be active; it
refuses ABI2 even if observed and selected both report ABI2.
The PEReader verifies the actual package and never executes it; package
classification does not use the obsolete tier layout declaration. The
successor keeps the historical predecessor configuration fixed (TEST `true`,
PROD `false`), rejects obsolete selectable input, and preserves the previously
reviewed credential-free Bicep/compiler module checks and checksum-pinned
Azd installation before token-bearing login. Explicit stage and the exact
compiler adapter bind the **actual** Azure compilation; compiler projections
and all transitive name contributors refuse competing keys, and the optional
native snapshot check retains its existing Azd failure semantics. No new
placement option is introduced. The planned contract 2 runtime preserves this old configuration
until a separately reviewed removal; its compiled writer ignores the flag.
The strict, duplicate-safe health observation binds exact active writer marker
state, source, run, attempt, and publisher. Recheck this tuple and canonical
setting immediately after the potentially
lengthy compilation or ready observation, before signing, fence, provision,
reconciliation and again before deploying after lengthy custody; check
exact new package provenance before any existing MCP fence reopening. PROD
package ABI admission and compiled preflight precede signing-reference mutation;
TEST's existing trusted-main prepare may still reapply its independently
admitted TEST signing reference before the separate candidate package is built.
The existing deployment lock plus repeated readbacks are not an atomic lock
against independent Azure configuration/host writers. The prepared publisher
refuses cross-ABI and same-ABI2 publication or rollback.
A separately reviewed transition must authenticate the current exact native
custody receipt and retained immutable PE, including distinguishing a missing
health marker from a verified historical binary, before permitting any ABI2
operation. An external administrative deployment is outside this protected
predecessor-only invariant; stop and reconcile exact custody if it occurs. The separately reviewed stop/drain and cross-tier/external-writer
operational gate remains deliberately closed; a later source change needs
actual TEST verification before any normal restored production release. A new release storage-admission
contract must bind the actual restored writer, package, trusted deployed
test expectations and rollback eligibility. The previously reviewed staged compiler
and configuration checks must not be bypassed or used to misreport the new
placement. A staged source change or old historical TEST/PROD result does
not authorize a cutover. A previous publisher that does not enforce the new
reservation is not eligible for rollback after restored writes. Retain both
historical readers and fail closed on unknown contract or drift. Exact
publisher/test transition, independent reviews, native gates and separately
authorized production effects remain mandatory.

## Source checkpoint versus release

**Historical WIP guidance.** See [installation receipts](#installation-receipts)
for the reviewed release controller. Separate preparations still require
their own activation and acceptance.

The cumulative inactive WIP is a development checkpoint, not a branch to
merge or run. Generate the actual manifest only from the selected reviewed
preparation tree on the then-current main. The explicit source-shape and
real isolated Git tree tests demonstrate the transition logic, not an actual
hosted staged activation. Do not enable optional App promotion, session
reconciliation or rollback until the corresponding independent actual hosted
acceptance and any genuinely required owner-scoped identities/settings.

See [#134](https://github.com/niobium-nz/Niobium.Invoicing/issues/134),
[#136](https://github.com/niobium-nz/Niobium.Invoicing/issues/136),
[#137](https://github.com/niobium-nz/Niobium.Invoicing/issues/137),
[#154](https://github.com/niobium-nz/Niobium.Invoicing/issues/154) and
[#156](https://github.com/niobium-nz/Niobium.Invoicing/issues/156).
