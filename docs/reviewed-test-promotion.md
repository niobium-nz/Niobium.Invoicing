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

The existing [independent approval handoff](pr-approval-handoff.md) requires
actual deployed TEST evidence **before** formal approval. That rule is unchanged.
Public source verification and ordinary full TEST verification are automatic on
exact current repository-owned `feature/**` pushes, including a fresh unapproved PR.
Other pushes (for example inactive `wip/` checkpoints) do not create an Azure
Deployment run or enter TEST's shared queue. The trusted admission check still
rejects superseded/replaced feature heads and validates the actual push event,
including case, repository and maintainer authority.
With reviewed promotion mode enabled, only a distinct previously approved
still-current successful active candidate may temporarily reserve TEST before
another deployment. If the new public build is deferred to preserve that slot,
the independent controller writes only explicit protected pending status,
never a green deployed status.
An actual approval signal is non-privileged and carries no candidate artifacts.
The immutable-main controller fetches the run and actual PR, review and current
head via GitHub. If the exact approved candidate is active, promote it; if its
valid earlier TEST deployment was displaced, request
a native rerun of the original publisher admission job and dependent verification.
A **separate ordinary TEST resume lane** handles a draft/unapproved candidate
whose successful public build was deferred due to a prior approved active slot.
It requires the exact current original maintainer push, immutable trusted
publisher and explicit exact previous-attempt deferral (all Azure jobs skipped),
and checks no prior approved active slot remains; no formal review is required
to generate its initial TEST evidence. PR close/open/ready or review dismissal
signals wake a bounded oldest-first search of up to 50 open owned feature PRs;
a manual exact PR number can resume an older deferred draft. If several drafts
were deferred, a successful nondeferred ordinary unapproved TEST completion
can wake the next bounded candidate, after rechecking no exact approved
active slot. A deferred completion, failed test or approved active promotion
never chains itself. No recursive retry loop, actual failed test retry or
unreviewed merge. Formal approval remains
required solely for promotion/merge and reviewed-candidate re-certification.

With independent deployed proof complete and the exact native TEST deployment
still active, the immutable main controller rechecks formal review, current
feature/main, independent trusted test, protected status target and actual
public TEST health before submitting a normal expected-head squash merge.
It verifies the resulting PR and exact squash tree/predecessor. A short wait
allows the existing independent readiness controller to issue its status;
the promotion controller does not mint successful certification or an approval.

The shared TEST publisher will defer any subsequent actual deployment if another
distinct approved candidate still has the active successful exact TEST proof
and its open PR is waiting for native merge. A confirmed stale head/base or old
pinned-main proof does not reserve TEST; genuinely unavailable native evidence
is reported rather than guessed. There is no endless held runner:
the job records a source-only deferred result and finishes. After the earlier
merge, update the next feature to the new current main, then its exact revision
requires ordinary independent review and tests. A changed base or head never
inherits an earlier review or status. A manual workflow dispatch accepts a
repository PR number for exceptional resume, not a source SHA/run-ID guess,
and never changes the native merge approval requirements; a verified deferred
ordinary TEST retry deliberately does not require pre-test approval. No actual
customer/invoice operation is performed by this controller.

## Preserve native deployment history

GitHub's [non-deployment environment mode](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/control-deployments)
allows a job to use the same existing environment secrets/vars, branch policy,
required reviewers and wait timer without creating a deployment record. Use
`environment: {name: test, deployment: false}` for non-publishing preparation,
candidate/trusted verification, synthetic recovery, diagnostics/alert operations
and likewise for read-only PROD readiness. Real binary publication or verified
rollback still creates its ordinary native deployment record. Existing
environment custom deployment protection Apps are incompatible with this mode;
do not remove or weaken a rule. The reviewed environment-no-deployment-contract
canary uses an existing environment without credentials or Azure access and
checks the latest native deployment records and active statuses did not change.
Run the TEST canary through the shared lock before enabling changes; use the
same reviewed one-click check for PROD if needed. The recovery age environment
retains its wait timer without creating a native deployment record.
A still in-progress later actual deployment never allows a prior candidate
to merge. A later failed deployment does not by itself erase an older
still-successful native record, but real running health and final native
rules must agree.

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
and either exact current independent PR approval is still valid or the immediately
preceding exact attempt was a successful authenticated public build explicitly
deferred before any Azure job. The latter can resume ordinary TEST only.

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
