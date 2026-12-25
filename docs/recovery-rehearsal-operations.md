# Hosted TEST recovery rehearsal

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

A separate GitHub [environment wait timer](https://docs.github.com/actions/reference/workflows-and-actions/deployments-and-environments#wait-timer)
could free the idle runner without surrendering the workflow-level TEST lock.
It requires one-time repository administrator configuration of a new main-only,
secret-free wait environment, plus the remaining age check (a late start or
changed timer must never bypass 45–60 minute verification). A scheduled
separate restore would instead need durable private handoff, expiry/retry
and cleanup admission, exact release revalidation and an overlap policy when
a TEST deployment occurs during the gap. A cron cannot prove punctual start.
This increment retains the already proven isolated single-workflow wait:
it avoids new privileged configuration and automatic retries, and does not
add an extra manual operator step. Revisit the no-runner wait if actual
runner contention or private/billed hosting makes it worthwhile.

## Cadence versus proof

An independently verified single invoice at simulated loss is not the
service-wide one-hour RPO or four-hour RTO engineering target. The
hypothetical 20-minute capture start with 15-minute verification budget
would yield 35 minutes maximum age on schedule, or 55 minutes after one
missed start, before scheduler delay. There is no ongoing verified copy
inventory, independent backup destination or recurring schedule yet.
The repeated aged restore (at least 45 minutes per run) and the proposed
20-minute backup cadence are distinct operations; running the full locked
rehearsal every 20 minutes would queue indefinitely. No repeating schedule
or additional storage/compute was enabled. Use one bounded review-driven
or manual rehearsal and measure its cost and timing; create a separately
verified backup capture schedule only after destination and capacity are
established. Track delayed/cancelled/failed captures and oldest actual
recoverable cutoff before claiming regular coverage. #139 remains open for
repeated hosted measurements, recovery custody/frequency and missing-run
rehearsals rather than treating acceptance of the operator workflow as a
production recovery guarantee.
