# Hosted TEST recovery rehearsal

<a id="rule-rehearsal"></a>

<!-- rule:rehearsal -->
Run the synthetic TEST rehearsal only through reviewed main. Hold the TEST deployment lock through capture, restore and cleanup. Require the same verified release and a copy aged 45 to 60 minutes for restore. Reconcile any unresolved original before fresh capture. Preserve uncertain fixtures. A successful drill proves only that invoice scenario.
<!-- /rule -->

The **TEST invoice recovery rehearsal** Actions workflow is the ordinary
operator entry point; run it on reviewed `main` and leave the optional deployment
run ID blank. It resolves the canonical TEST health revision and the exact
protected candidate TEST verification and pinned-main integration harness.
An explicit run ID is only an override for that same running, verified release.
A wrong, missing, superseded or unverified revision is refused. A reviewed
merge changing the rehearsal automatically runs it if the exact proven candidate
still runs in TEST. A feature push verifies selection and report contracts only.

The actual capture, aged restore and cleanup are the existing same-run,
TEST-only owned synthetic invoice drill. They share the deployment lock with
ordinary TEST changes and never permit a concurrent deployment while the
retained copy is aging. The restore requires a validated 45–60 minute old
private handoff and the original exact deployed revision. Cleanup uses the
same run/attempt, digest, version fences and owned fixture. No account-wide
capture, original business data mutation or PROD recovery is performed. The
summary identifies successful/failed/skipped stages, the cutoff, its age when
the report is generated, actual measured outage-to-verified and restore
durations from the completed synthetic report, and proof size/counts. A failed
run reports at most the newest bounded, completed and cleaned previous-main
rehearsal receipt, not a new success. The last verified drill's cutoff is not
an available restore point: the synthetic archive is cleaned up after proof.

## Avoiding unnecessary runner wait and operator work

The actual successful [2 December NZDT run](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/46753298830)
occupied 8 seconds for selection, 75 seconds for capture, 46 minutes 11 seconds
for its restore job and 95 seconds for cleanup. The restore job's wait step
alone took 43 minutes 57 seconds. The [report](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/46753298830/artifacts/15547428392)
recorded a 224,265-byte synthetic copy aged 45 minutes 48.6 seconds, with
31 rows, seven revisions and two payment operations verified in 39.6 seconds.
This is observed runner occupation, not an invoice fleet recovery test.
Standard hosted runners in this public repository do not accrue billable
minutes under [GitHub's current policy](https://docs.github.com/actions/how-tos/monitor-workflows/view-job-execution-time).
The old billed-runner estimates in the [proposed schedule](delivery-and-operations.md#comparing-capture-intervals-and-cost)
are therefore hypothetical; Azure storage, transactions and monitoring can
still cost money. No actual Azure bill is implied.

The workflow's secret-free age gate uses a GitHub [environment wait timer](https://docs.github.com/actions/reference/workflows-and-actions/deployments-and-environments#wait-timer)
to free the idle runner without surrendering the workflow-level TEST lock.
The dedicated environment `test-recovery-age` was provisioned on 25 December
2026 UTC and its native configuration independently read back: 45-minute wait
timer, exactly one custom branch policy (`main`), no required reviewers,
zero secrets and variables. It is not the existing TEST deployment
environment and uses no Azure federation. A new repository would need this
one-time environment setup; the existing operator need only run the workflow.
The recurring enable flag remains unset; no timer run or cloud cost was
initiated by setting up the empty environment. The workflow keeps its global TEST lock while
the environment timer waits, and then checks the captured cutoff again.
Without the timer, the existing restore-job wait remains a bounded fallback;
a delayed, expired or changed timer never bypasses the 45–60 minute age
requirement of the restore harness. The age job has no Azure/token permission. All recovery jobs are non-binary
deployment jobs and use GitHub's environment `deployment: false` option
(see [official behavior](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/control-deployments)).
Environment access and wait timer remain in place, but a synthetic recovery or
metadata lookup cannot replace the active native TEST app deployment needed by
another PR (#156). Verify the existing environment has no custom deployment
protection App that rejects non-deployment mode; preserve the environment rules.
Reported active step time excludes scheduler/environment wait; it is not billed
minutes. Do not split ongoing capture and restore across independent uncoordinated
workflows, because an intervening deployment can invalidate exact runtime proof.

## Repeat, missed-run and interrupted cleanup

Before any fresh synthetic capture, the workflow atomically claims one durable
admission and an original run/attempt record in the dedicated private
`TestRecoveryAdmission` table in the existing TEST data account. No new Azure
role, account or user data store is required. Its contents are synthetic
workflow run/attempt and bounded capture-receipt metadata (including the
synthetic invoice identifier), never actual invoice records or credentials. A second
original cannot be admitted while one is unresolved. At successful verified
cleanup the workflow atomically marks that exact attempt complete and clears
its active pointer in one ETag-conditional table transaction. This survives
runner loss, missed schedules, arbitrarily old unresolved attempts and
artifact expiry; an old completed attempt cannot be recaptured or cleaned
again. Private state is not copied to GitHub. Daily enabled checks read only
the dedicated admission state using the existing TEST workflow identity and
storage credential through the additive reviewed `recovery-admission-resources.py`
helper (reuse the existing masking/CLI transport without altering the protected
Azure Deployment `test-resources.py`); no application, signing or Service Bus
secrets are retrieved for this metadata stage. The table is auto-created only on first
claim, not during an idle read. Do not configure TTL or delete its custody
records.

The workflow always rechecks an active original even if it is outside the
recent workflow history; explicit historical overrides cannot bypass an active
original. A bounded latest-30-completed-reviewed-main/three-recent-attempt scan
is retained for older captures predating this state and available older receipt
artifacts; it cannot prove an unlimited pre-adoption history. Before introducing
the first durable admission, inspect existing rehearsal history; any unknown
original discovered by the bounded legacy scan is durably claimed before
further work. Each exact capture checks repository, workflow path, ancestry,
run/attempt and completed capture/cutoff steps. After actual successful
capture/cutoff, the original hosted step atomically seals the exact synthetic
invoice identifier, accepted deployment commit, UTC cutoff and private handoff
digest into both active and original-attempt admission rows, conditionally on
their current ETags. The seal is immutable and both copies must agree; a lost
acknowledgement can be read back safely. Once sealed, later cleanup no longer
depends on retention or successful upload of the public capture artifact.
It authenticates the exact prior completed reviewed-main run/attempt and
validates actual completed capture/cutoff and uniquely attempted seal step,
then reads that exact active receipt again from private storage. Unsealed
legacy captures retain the original authenticated public artifact digest path.
If a seal write fails before commit but the cutoff was successful, the capture
job still fails (no aged restore) but its upload step explicitly preserves the
independently validated public synthetic fallback unless the job was canceled.
The next cleanup can use that exact receipt without guessing whether the seal
committed.
If the durable admission was written but the reviewed actual capture step was explicitly
completed/skipped, it can be completed even if the claim acknowledgement was lost,
without guessing any private records. Missing job
or step metadata is uncertainty, not proof of no capture. A failed/cancelled job
with a validated cutoff can still perform its own guarded cleanup even if the
public artifact upload failed.

For a retained exact receipt, the same authenticated TEST fixture harness
reopens its private Blob, validates the original commit, run/attempt, digest,
ownership, complete rows and ETags, and deletes only that fixture. It can
resume an interrupted cleanup after a later compatible TEST deployment while
still checking the exact original scope and real currently healthy TEST host.
No old binary is deployed, and restore is not attempted across releases.
A successful later cleanup writes a small public synthetic completion receipt
in addition to its private durable terminal state; no new capture starts in
that run. A sealed original with valid workflow history can be reconciled
without the public receipt, even if the artifact expired or the runner lost
its seal acknowledgement. A cancellation before a durable seal and without
an authenticated public receipt, missing historical workflow proof, or
inconsistent private seal is reported as unverified and keeps its admission,
indefinitely stopping fresh capture instead of guessing that no fixture
exists. Report the original run-attempt in that exception. No blind deletion, raw evidence export or real data access.

The normal Actions workflow is the only operator entry point. Leave inputs
blank with `mode=run` for a fresh rehearsal, or `mode=reconcile` for
cleanup-only. If older than the bounded history, supply the exact original
recovery workflow run ID, optionally with `-attempt` (for example
`123456-1`), in `capture_run`. This is not a deployment run ID.
Capture and completion receipts are retained at most 90 days (subject to
repository retention); a complete private seal is not subject to that artifact
expiry. Missing original workflow proof, no authenticated sealed/public receipt
or incompatible private state is an explicit exception, not grounds for guessed deletion.

## Cadence versus proof

An independently verified single invoice at simulated loss is not the
service-wide one-hour RPO or four-hour RTO engineering target. The
hypothetical 20-minute capture start with 15-minute verification budget
would yield 35 minutes maximum age on schedule, or 55 minutes after one
missed start, before scheduler delay. There is no ongoing verified copy
inventory or independent backup destination yet. The workflow offers scheduled
weekly synthetic capture/restore and daily bounded cleanup-only reconciliation with a durable original admission,
not the real backup cadence.
The repeated aged restore (at least 45 minutes per run) and the proposed
20-minute backup cadence are distinct operations; running the full locked
rehearsal every 20 minutes would queue indefinitely. The optional schedule is deliberately disabled unless the repository variable
`TEST_RECOVERY_REHEARSAL_ENABLED=true` is set after hosted repeat and reconciliation
proof. The weekly UTC start is Sunday 14:47 (Monday 03:47 NZDT / 02:47 NZST);
daily cleanup-only checks run at 14:17 UTC. These are requests to a scheduler,
not guaranteed start deadlines. A disabled schedule uses no Azure access and
does not occupy the TEST deploy lock. The daily coordinator never creates a
new invoice; on an interrupted or missed weekly drill it cleans only the
exact proven original synthetic fixture, then reports no new accepted restore.
Track actual last cutoffs, timing and incurred Azure resources before enabling
or adjusting cadence; no actual repeating schedule or new Azure resources
are activated by the source change. #139 remains open for hosted repeated
capture/restore and interrupted/cancelled recovery, actual cadence proof and
separately verified backup custody/frequency. It does not establish a production
recovery guarantee.

The credential-free contract lane also compiles the deployment test project and selects only `RetainedRestoreHandoffTests`, including exact cleanup-only environment guards. It does not enter `DeployedInvoiceTests`' actual Azure fixture initialization. A non-main manual dispatch can verify this exact public-source contract without consuming a serialized TEST deployment or accessing Azure; all actual rehearsal jobs remain current-main-only. Real capture/restore/cadence acceptance is separate.
