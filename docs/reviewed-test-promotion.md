# Reviewed TEST promotion (#156)

A successful old TEST run does not satisfy GitHub's required **active**
deployment rule after another candidate has deployed to the same environment.
On 25 December 2026 exact PR #143 had two 109/109 deployed test suites,
protected TEST verification and independent 5he11 approval, but native
expected-head squash merge returned `Missing successful active test deployment`.
The normal exact latest rerun is required; no protection bypass.

The reviewed release controller is installed through the two-phase exact
preparation/activation procedure. Normal feature verification and protected
independent review remain in effect. The optional promotion mode must remain
disabled until the actual supported separate-identity review/merge/production
path is qualified. Installation alone does not prove a two-candidate promotion
or independently authorize a new App or repository setting.

## Ordinary operation

The existing [independent approval handoff](pr-approval-handoff.md) requires
actual deployed TEST evidence **before** formal approval. That rule is unchanged.
Every admission/auto-merge decision requires the designated independent `5he11`
account on the exact current non-author head, not another write collaborator;
all unresolved change requests and native thread/check requirements still apply.
The review agent must separately document actual model, effort and exhaustive
code/security coverage on every pushed candidate.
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

## Optional promotion identity: actual repository feasibility

A read-only GitHub repository metadata check on 26 December 2026 returned the
current repository owner's type as **User**, not Organization. GitHub's
[workload-federation policy prerequisite](https://docs.github.com/en/apps/creating-github-apps/registering-a-github-app/creating-a-workload-federation-policy-for-a-github-app)
requires an **organization-owned private GitHub App**. The previously proposed
keyless federation cannot be enabled for this personal owner. A personal
account can [register a private App](https://docs.github.com/en/apps/creating-github-apps/registering-a-github-app/registering-a-github-app)
and [install it only on this repository](https://docs.github.com/en/apps/using-github-apps/installing-your-own-github-app),
but that is not native keyless federation. Do not transfer the repository,
create an App, add a key, use a broad PAT or enable the optional promotion mode
merely to satisfy the proposed design. Keep `REVIEWED_TEST_PROMOTION_ENABLED`
unset/false until a supported, reviewed identity and actual workflow proof
exist. This does not prevent reviewed installation of the publisher or its
other default-off features.

### Current no-new-credential approach (recommended)

Use the existing authorized implementation agent's normal expected-head
protected merge after independent candidate/pinned-main evidence, current
active successful deployment and separate formal approval are verified.
The new publisher's exact stale-head admission and feature-only workflow
trigger still eliminate obsolete WIP runs. If TEST is displaced before native
merge, the agent requests ordinary exact re-certification rather than
manufacturing a status or carrying stale evidence forward.

[GitHub native auto-merge](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/configuring-pull-request-merges/managing-auto-merge-for-pull-requests-in-your-repository)
is supported on this public personal repository. The exact one-time
non-bypassing repository setting was authorized and verified on 26 Dec 2026:
`allow_auto_merge=true`, existing main ruleset and empty bypass actors
unchanged. An authorized agent can select it for an exact current PR only
within the applicable scope, and GitHub waits for all required checks and
protection, including the native required active environment deployment. It
does **not** re-certify an inactive/displaced deployment or carry an old review
across changed source. Recheck head/base, native active TEST and required
status before selecting; on drift, disable the specific PR selection and
recertify normally, never change repository protections.

The first actual qualification [#179](https://github.com/niobium-nz/Niobium.Invoicing/pull/179)
selected squash auto-merge at 16:24:27 UTC for the exact ready corrected head
d290f097 only after both deployed suites passed 123/123, current native active
TEST and protected status were green. It remained OPEN/CHANGES_REQUESTED
until the distinct formal 5he11 approval. Native squash completed at
16:26:57 UTC, exact tested tree on main c81fa59f. Both ordinary merged-PR
events fired: actual PROD read-only [51975224709](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51975224709)
succeeded with fresh exact running health and custody; [package selector
51975224685](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51975224685)
succeeded and correctly skipped unchanged Contracts publication. This proves
the normal no-new-credential auto-merge and downstream event path in the
actual repository, not changed-package publication or a two-PR automatic
displacement/re-certification controller. [Exact acceptance receipt](https://github.com/niobium-nz/Niobium.Invoicing/issues/156#issuecomment-8097970293).
Native organization-only merge queue and GitHub App federation are not assumed
available under the personal owner.

### Future fully unattended promotion (requires separate identity decision)

If the owner expressly chooses a scoped personal private GitHub App with secure
private-key custody/rotation, implement and review that distinct supported
authentication method before enabling automation. Install it **only** on
Niobium.Invoicing, with Contents write (native merge API), Actions write (exact
rerun), Pull requests read, Deployments read, Commit statuses read, implicit
Metadata read. No admin, review-write, secret administration, ruleset bypass,
Azure or package-publish permission. Do not record a raw key in source,
workflow inputs, logs or public artifacts. The existing candidate implements
the future organization-owned keyless federation path only; it is not evidence
that personal private-key operation has been implemented or approved.

If an eligible organization-owned private App becomes available, the existing
[workload federation design](https://docs.github.com/en/actions/how-tos/secure-your-work/security-harden-deployments/workload-federation-in-github-apps)
applies to the exact immutable default-branch `.github/workflows/pr-promotion.yml`
with only `workflow_run` and `workflow_dispatch` events.
Federation is a public-preview feature; verify actual availability. Its
short-lived installation tokens from `actions/create-github-app-token@v3`
require no permanent key. The controller uses that App only after read-only
admission, repeats exact checks before merge/rerun, and native GitHub still
enforces all branch rules. Its authenticated bot actor may retry only the exact
current source with the required approval or explicit prior source-only TEST
deferral evidence.

After actual reviewed source installation and a separately authorized supported
identity proof, configure `REVIEWED_TEST_PROMOTION_APP_CLIENT_ID` and the exact
`REVIEWED_TEST_PROMOTION_APP_ACTOR` and enable only when the exact promotion,
recertification, active deployment, protected merge and normal merged-PR
downstream workflows are demonstrated. A GitHub App installation token may
trigger the normal merged-PR events; verify the actual PROD and package runs.
A `GITHUB_TOKEN` merge does not provide ordinary workflow chaining;
`workflow_dispatch` and `repository_dispatch` are documented exceptions
([trigger behavior](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/trigger-a-workflow)).
Explicit dispatch would materially change the release provenance and package
flow, so do not silently substitute it. Any alternative trusted normal release
trigger requires its own reviewed exact-source and actual downstream proof.

## Acceptance still required

Synthetic tests cover native active/inactive status, exact review and current
source, missing/foreign/stale signals, exact run and entry job selection, no
retry for actual failed builds/tests, prior active slot reservation, deferral
pending status and stale attempt race, scoped app rerun identity, normal native
squash and lost acknowledgement readback. Actual supported promotion identity (if chosen), workflow event payload,
active native deployment API behavior, two eligible PRs with normal protected
merges, normal PROD/package trigger and measured queue reduction require hosted
acceptance before enabling optional automation. The personal-owner federation limitation is verified. The one-time native
repository option and first exact #179 auto-merge are now verified; no App,
broader permission or protection change was made. The actual two-candidate
displacement/re-certification and any separately chosen fully unattended App
identity remain open, including ordinary changed-package downstream proof if
that path is selected.
