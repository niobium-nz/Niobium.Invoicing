"""Recovery receipt metadata and missed-run reporting use fictional evidence only."""
from datetime import datetime, timedelta, timezone
import importlib.util
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

spec=importlib.util.spec_from_file_location("recovery_report",Path(__file__).with_name("report-recovery-rehearsal.py"))
report=importlib.util.module_from_spec(spec)
spec.loader.exec_module(report)

COMMIT="a"*40
NOW=datetime(2026,12,25,12,0,tzinfo=timezone.utc)
CUTOFF=NOW-timedelta(minutes=46)
OUTAGE=CUTOFF+timedelta(minutes=45,seconds=1)
ENV={k:"success" for k in ("SELECT_RESULT","CAPTURE_RESULT","RESTORE_RESULT","CLEANUP_RESULT")}
ENV.update(EXPECTED_COMMIT=COMMIT,CUTOFF_UTC=CUTOFF.isoformat())


def fixture():
    core=dict(schema=1,environment="test",commit=COMMIT,completed=True,restoredRows=31,
              restoredRevisions=7,restoredPaymentOperations=2,restoredPaymentIndexRows=1,restoreMilliseconds=1800)
    return dict(restoreEvidence=core,cutoffUtc=CUTOFF.isoformat(),outageUtc=OUTAGE.isoformat(),backupAgeMilliseconds=2701000,
                outageToVerifiedMilliseconds=33000,backupBytes=224248,removedRows=32,staleCutoffRejected=True,usedHandoff=True)


def write(root, kind, value):
    directory=root/kind
    directory.mkdir()
    (directory/report.NAME).write_text(json.dumps(value),encoding="utf-8")


class RecoveryReceiptTests(unittest.TestCase):
    def test_valid_exact_synthetic_aged_receipt(self):
        verified=report.proof(fixture(),COMMIT,NOW)
        self.assertEqual(verified["elapsed"],33000)
        self.assertEqual(verified["age"],2701000)
        self.assertEqual(verified["cutoff"],CUTOFF)

    def test_wrong_tier_commit_missing_handoff_and_invalid_timings_are_refused(self):
        for changes in (dict(environment="prod"),dict(commit="b"*40),dict(completed=False),dict(restoredRows=0),
                        dict(restoreMilliseconds=50000)):
            value=fixture()
            value["restoreEvidence"].update(changes)
            with self.assertRaises(ValueError):
                report.proof(value,COMMIT,NOW)
        for changes in (dict(usedHandoff=False),dict(staleCutoffRejected=False),
                        dict(backupAgeMilliseconds=2701001.9+1000),dict(outageToVerifiedMilliseconds=4*60*60*1000+1),
                        dict(backupAgeMilliseconds=float("nan")),dict(cutoffUtc=(NOW+timedelta(seconds=1)).isoformat())):
            value=fixture()|changes
            with self.assertRaises(ValueError):
                report.proof(value,COMMIT,NOW)

    def test_success_reports_measured_age_and_duration_not_a_current_backup(self):
        with TemporaryDirectory() as path:
            root=Path(path)
            write(root,"current-recovery",fixture())
            out=report.summary(ENV,root,NOW)
            self.assertIn("46.0 minutes",out)
            self.assertIn("outage-to-verified 33.00 s",out)
            self.assertIn("not an available current backup",out)
            self.assertIn("55 minutes",out)
            with self.assertRaises(ValueError):
                report.summary(ENV|dict(CUTOFF_UTC=(CUTOFF-timedelta(seconds=1)).isoformat()),root,NOW)

    def test_dotnet_seventh_fractional_digit_matches_python_capture_precision(self):
        cutoff=CUTOFF.replace(microsecond=933128)
        outage=OUTAGE.replace(microsecond=933128)
        value=fixture()|dict(cutoffUtc=cutoff.isoformat().replace("+00:00","9+00:00"),
                             outageUtc=outage.isoformat().replace("+00:00","9+00:00"))
        self.assertEqual(cutoff,report.proof(value,COMMIT,NOW)["cutoff"])
        with TemporaryDirectory() as path:
            root=Path(path)
            write(root,"current-recovery",value)
            out=report.summary(ENV|dict(CUTOFF_UTC=cutoff.isoformat()),root,NOW)
            self.assertIn("New completed and cleaned synthetic recovery: verified",out)
        for invalid in ("2026-12-25T12:00:00.12345678Z","2026-12-25T12:00:00"):
            with self.assertRaises(report.ReceiptValidationError):
                report.instant(invalid)

    def test_missing_flat_receipt_reports_a_fixed_reason_not_an_artifact_path(self):
        with TemporaryDirectory() as path:
            root=Path(path)
            summary=root/"summary"
            self.assertEqual(1,report.main(ENV|dict(GITHUB_STEP_SUMMARY=str(summary),RUNNER_TEMP=str(root))))
            self.assertIn("expected receipt file missing",summary.read_text())
            self.assertNotIn(str(root),summary.read_text())

    def test_failed_restore_reports_prior_proof_only_even_when_current_capture_succeeded(self):
        with TemporaryDirectory() as path:
            root=Path(path)
            write(root,"previous-recovery",fixture())
            failed=ENV|dict(RESTORE_RESULT="failure",CLEANUP_RESULT="skipped",PREVIOUS_RUN="234",PREVIOUS_COMMIT=COMMIT)
            out=report.summary(failed,root,NOW)
            self.assertIn("No new accepted recovery",out)
            self.assertIn("/actions/runs/234",out)
            self.assertIn("Private handoff retained",out)
            self.assertNotIn("New completed and cleaned synthetic recovery",out)
            no_prior=report.summary(failed|dict(PREVIOUS_RUN=""),root,NOW)
            self.assertIn("No readable completed/cleaned",no_prior)
            self.assertNotIn("Latest independently verified cutoff",no_prior)

    def test_receipt_with_unrelated_data_does_not_leak_it(self):
        with TemporaryDirectory() as path:
            root=Path(path)
            write(root,"current-recovery",fixture()|dict(recipient="private-example@example.invalid"))
            self.assertNotIn("private-example",report.summary(ENV,root,NOW))

    def test_oversized_or_missing_receipt_is_not_success(self):
        with TemporaryDirectory() as path:
            root=Path(path)
            with self.assertRaises(OSError):
                report.summary(ENV,root,NOW)
            write(root,"current-recovery",fixture()|dict(big="x"*9000))
            with self.assertRaises(ValueError):
                report.summary(ENV,root,NOW)

    def test_uncertain_capture_requires_original_exact_evidence(self):
        with TemporaryDirectory() as path:
            root=Path(path)
            failed=dict(CAPTURE_RESULT="cancelled",CLEANUP_RESULT="skipped",ORIGINAL_CAPTURE_RUN="234-1")
            out=report.summary(failed,root,NOW)
            self.assertIn("privately retained",out)
            self.assertIn("234-1",out)
            self.assertNotIn("New completed and cleaned synthetic recovery",out)
            cleaned=report.summary(failed|{"CLEANUP_RESULT":"success"},root,NOW)
            self.assertNotIn("Capture may be incomplete",cleaned)

    def test_reconciliation_never_claims_new_restore_and_reports_measured_occupation(self):
        with TemporaryDirectory() as path:
            env=dict(RECONCILIATION_STATUS="pending",RECONCILIATION_RESULT="success",
                     RECONCILIATION_RUN="234-1",RECOVERY_SCHEDULE_ENABLED="true",ACTIVE_SECONDS="123")
            out=report.summary(env,Path(path),NOW)
            self.assertIn("Reconciled original synthetic fixture",out)
            self.assertIn("123 seconds",out)
            self.assertIn("weekly synthetic rehearsal",out)
            self.assertNotIn("New completed and cleaned synthetic recovery",out)
            missing=report.summary(env|dict(RECONCILIATION_STATUS="unverified_capture",UNVERIFIED_CAPTURE_RUN="345-2"),Path(path),NOW)
            self.assertIn("Unverified or expired original capture",missing)
            self.assertIn("345-2",missing)
            self.assertIn("no fresh capture",missing)
