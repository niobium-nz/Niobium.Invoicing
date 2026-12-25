# Reviewed TEST promotion (proposed staged activation, #156)

A successful old TEST run does not satisfy GitHub's required **active**
deployment rule after another candidate has deployed to the same environment.
On 25 December 2026 exact PR #143 had two 109/109 deployed test suites,
protected TEST verification and independent 5he11 approval, but native
expected-head squash merge returned `Missing successful active test deployment`.
The normal exact latest rerun is required; no protection bypass.

This source is inactive review material; do not enable it until the two-phase
reviewed publisher and controller installation is complete, with independent
exact-head tests/approval. Existing rules, workflows and any prior approved
candidate remain in effect.

## Ordinary operation

Public source verification remains automatic on exact current repository-owned
feature pushes. With the reviewed promotion mode enabled, the trusted main
publisher runs actual shared TEST only when an open ready PR has a distinct
current-head approval from an eligible collaborator and review threads are
resolved. An unreviewed public build remains valid source evidence but writes
only an explicit protected pending status, never a green deployed status.
An actual approval signal is non-privileged and carries no candidate artifacts.
The immutable-main controller fetches the run and actual PR, review and current
head via GitHub; on a confirmed deferred exact candidate it requests a native
rerun of the original publisher admission job and all dependent verification.
It never loops retrying actual failed tests or a displaced completion.

With independent deployed proof complete and the exact native TEST deployment
still active, the immutable main controller rechecks formal review, current
feature/main, independent trusted test, protected status target and actual
public TEST health before submitting a normal expected-head squash merge.
It verifies the resulting PR and exact squash tree/predecessor. A short wait
allows the existing independent readiness controller to issue its status;
the promotion controller does not mint successful certification or an approval.

The shared TEST publisher will defer a later review-ready deployment if another
distinct approved candidate still has the active successful exact TEST proof
and its open PR is waiting for native merge. There is no endless held runner:
the job records a source-only deferred result and finishes. After the earlier
merge, update the next feature to the new current main, then its exact revision
requires ordinary independent review and tests. A changed base or head never
inherits an earlier review or status. A manual workflow dispatch accepts a
repository PR number for exceptional resume, not a source SHA/run-ID guess,
and still enforces the same review and native merge requirements. No actual
customer/invoice operation is performed by this controller.

## One-time identity, no permanent key

Use a dedicated organization-owned private GitHub App installed **only** on
Niobium.Invoicing, with repo permissions Contents write (the native merge API
requires it), Actions write (exact rerun), Pull requests read, Deployments
read, Commit statuses read, implicit Metadata read. No admin, review-write,
secrets, ruleset bypass, Azure or package-publish permission. Configure
[GitHub App workload federation](https://docs.github.com/en/actions/how-tos/secure-your-work/security-harden-deployments/workload-federation-in-github-apps)
for the immutable default-branch `.github/workflows/pr-promotion.yml` in this
repository, only `workflow_run` and `workflow_dispatch` events. GitHub currently
marks the federation feature public preview; verify it is available before
adoption. This provides short-lived installation tokens via
`actions/create-github-app-token@v3`, without a persistent app key. The
review controller uses that App only after read-only admission, and repeats
exact checks immediately before merge/rerun. Native GitHub still enforces all
branch rules. Its bot account may trigger a retry only if exact configured actor,
a distinct maintainer originally pushed it, actual GitHub retry identity matches,
and exact current independent PR approval is still valid.

After actual reviewed staged source installation and a bounded hosted test:
- Set repository variable `REVIEWED_TEST_PROMOTION_APP_CLIENT_ID` to the
  installed private App's client ID, and
  `REVIEWED_TEST_PROMOTION_APP_ACTOR` to its actual bot login (for example
  `your-promotion-app[bot]`; verify actual identity, do not invent it).
- Enable `REVIEWED_TEST_PROMOTION_ENABLED=true` only after tests prove
  token scope, actual approval signal context, exact retry, active deployment/
  merge and normal merged-PR downstream workflows.
- If the workload federation preview is not offered, do not silently replace
  it with a broad long-lived token or impersonate the owner. Record the precise
  alternative and get the relevant owner decision.

Unlike merges using an ordinary GITHUB_TOKEN, a GitHub App installation access
token can trigger the normal existing PR-close production and package workflows
([GitHub trigger documentation](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/trigger-a-workflow)).
The actual first native approved merge must prove both standard downstream
workflows run; do not assume production/package release from a successful
merge alone. No extra automatic session invalidation or package publication
is introduced. Keep `#134` manual reviewed redeployment separately authorized,
with optional OAuth reconciliation explicitly false for ordinary releases.

## Acceptance still required

Synthetic tests cover native active/inactive status, exact review and current
source, missing/foreign/stale signals, exact run and entry job selection, no
retry for actual failed builds/tests, prior active slot reservation, deferral
pending status and stale attempt race, scoped app rerun identity, normal native
squash and lost acknowledgement readback. Actual GitHub App federation,
workflow event payload, active native deployment API behavior, two eligible
PRs with normal protected merges, normal PROD/package trigger and measured
queue reduction require hosted acceptance before enabling. No real App,
permissions or repository setting has been created by this proposed source.
