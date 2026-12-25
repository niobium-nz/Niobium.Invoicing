# Exact reviewed release-controller installation

This is an engineering release procedure, not an operator script. The existing
protected main rules, native active TEST deployment requirement, independent
review, exact-head deployed suites and production/package workflows remain
unchanged. Do not introduce active pipeline bytes by direct push or run a
historical/unreviewed workflow.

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
  reviewed staged blob.

The existing local delivery-policy test entry point now verifies this actual
committed manifest against the exact Git tree when the preparation candidate
is tested in GitHub Actions; partial staging, missing manifest and stale
protected blob identities fail. The credential-free package-only workflow
also runs automatically on every exact release-controller candidate push.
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
from the exact prepared main. Its entire diff is exactly five paths: replace
the active workflow and Python publisher with their reviewed staged blobs,
and delete the two inert copies plus `activation.json`. No runtime
feature changes, controller rewrite, role assignments or unrelated docs in
this one-use transition.

The immutable main controller compares the complete protected predecessor,
the two pinned replacements and their staged main blobs; independently
checks that the candidate's Git compare has only the planned five changes,
and that all three staging records are absent from that candidate. An
ordinary exact workflow uses mode `active`; only the authenticated complete
one-use transition can yield `activation`. The new workflow's TEST preparation
rechecks that exact mode using the trusted main checkout. During activation it
uses the reviewed inert publisher for preparation (which supports the new
outputs); ordinary tests use the active publisher. All imports are from the
pinned main scripts, not candidate code, before the later exact candidate
publish. The current workflow must otherwise validate both deployed suites
and native active TEST deployment with normal independent review. The
credential-free package proof is also freshly generated for this exact head.

A native reviewed merge consumes the manifest and staged copies, leaving
only active publisher mode. The reviewed controller still rejects any future
unreviewed workflow or protected helper change. Any later publisher change
starts a new reviewed preparation, never an arbitrary branch override.
The normal merged PROD path independently verifies the actual deployed
package and read-only fixture; no history revert or optional session revoke
just because the controller was activated.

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
