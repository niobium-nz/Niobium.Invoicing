# Exact reviewed release-controller installation

This is an engineering release procedure, not an operator script. The existing
protected main rules, native active TEST deployment requirement, independent
review, exact-head deployed suites and production/package workflows remain
unchanged. Do not introduce active pipeline bytes by direct push or run a
historical/unreviewed workflow.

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

The staged publisher checks exclusive creation of
`infra/.reviewed-item-layout` before signing or packaging. It acquires the
file afresh after validating the nonsecret selection against the release
manifest, before any wire fence change, and retains it throughout ordinary
provisioning. Only the target tier and the
canonical Boolean enter this short-lived file. A stale file or symbolic
link stops publication. The publisher removes its own file on normal exit
and on exceptions. Never seed, commit or recover it for a later run.

The separate runtime change must compare this selection during every
compilation of `main.bicepparam`. The selected Azd environment can shadow
the runner's process variables. Verify agreement and rejection of opposite,
absent or malformed selections in a credential-free compiler test before
runtime admission. The predecessor template still selects layout by tier
and ignores this file. Staging alone changes no deployment behavior.

Retain the complete protected predecessor and activate the exact reviewed
pair and helpers separately. Establish current equivalent environment
values through the separately authorized configuration process first.
Neither the binding nor its tests authorize a layout switch or migration.

## Source checkpoint versus release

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
