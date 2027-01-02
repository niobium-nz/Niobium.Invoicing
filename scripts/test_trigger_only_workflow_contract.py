"""Offline checks of the exact local source-only v2 workflow contract."""
from pathlib import Path
from hashlib import sha256
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
GUARD = "Require the reviewed trigger-only v2 fixture before protected verification"
MANIFEST = "scripts/fixtures/identity-trigger-v2-inventory.json"
VERIFIER = "scripts/verify-identity-trigger-v2.py"
FILES = (".github/workflows/azure-deploy.yml", ".github/reviewed-pipelines/azure-deploy.yml")


class TriggerOnlyWorkflowContract(unittest.TestCase):
    def test_both_workflows_pin_exact_results_and_refuse_retired_inputs(self):
        manifest = sha256((ROOT / MANIFEST).read_bytes()).hexdigest()
        verifier = sha256((ROOT / VERIFIER).read_bytes()).hexdigest()
        for file in FILES:
            with self.subTest(file=file):
                source = (ROOT / file).read_text()
                self.assertEqual(3, source.count("TEST_OAUTH_VERIFICATION: trigger-only-v2"))
                self.assertNotIn("TEST_OAUTH_VERIFICATION: interactive", source)
                self.assertNotIn("TEST_OAUTH_VERIFICATION: discovery", source)
                self.assertNotIn("infra/test-login-reader.bicep", source)
                self.assertNotIn("TEST_MCP_OAUTH_CALLBACK:", source)
                self.assertNotIn("TEST_MCP_OAUTH_CLIENT_ID:", source)
                self.assertEqual(1, source.count("TEST_MCP_OAUTH_CLIENT_SECRET:"))
                self.assertEqual(3, source.count("--report-trx"))
                self.assertEqual(3, source.count(GUARD))
                for phase, directory, assembly in (
                    ("core", "unit", "Core"), ("integration", "local-integration", "Integration"),
                    ("deployment", "deployed", "Deployment")):
                    self.assertIn(f"python3 -B {VERIFIER} {phase} {MANIFEST} {manifest} artifacts/{directory}/Niobium.Invoicing.{assembly}.Tests_net10.0_x64.trx", source)
                for kind in ("local", "candidate", "trusted", "manual"):
                    label = f"Upload exact {kind} v2 TRX evidence"
                    block = source.split(label, 1)[1].split("\n      -", 1)[0]
                    self.assertIn("name: identity-v2-" + kind + "-", block)
                    self.assertIn("github.run_id", block)
                    self.assertIn("github.run_attempt", block)
                    self.assertIn("github.sha", block)
                    self.assertIn("if-no-files-found: error", block)
                    self.assertNotIn("if: always()", block)
                    self.assertNotIn("artifacts/deployed/\n", block)
                    if kind == "trusted":
                        self.assertIn("steps.source.outputs.sha", block)
                blocks = [part.split("\n      -",1)[0] for part in source.split(GUARD)[1:]]
                self.assertTrue(all(manifest in block and verifier in block for block in blocks))
                self.assertEqual(1, len(set(blocks)))
                command = "\n".join(row[10:] for row in blocks[0].splitlines()[2:] if row.strip())
                # Execute exact guard only against temporary copies of reviewed local files.
                with tempfile.TemporaryDirectory() as path:
                    base = Path(path)
                    def result():
                        return subprocess.run(["bash", "-c", command], cwd=base, capture_output=True).returncode
                    self.assertNotEqual(0, result())
                    for name in (MANIFEST, VERIFIER):
                        target = base / name
                        target.parent.mkdir(parents=True, exist_ok=True)
                        target.write_bytes((ROOT / name).read_bytes())
                    self.assertEqual(0, result())
                    (base / VERIFIER).write_text("fictional stale verifier")
                    self.assertNotEqual(0, result())
                    (base / VERIFIER).write_bytes((ROOT / VERIFIER).read_bytes())
                    source = base / VERIFIER
                    source.unlink()
                    source.symlink_to(ROOT / VERIFIER)
                    self.assertNotEqual(0, result())
                    source.unlink()
                    source.write_bytes((ROOT / VERIFIER).read_bytes())
                    (base / MANIFEST).write_text("{}")
                    self.assertNotEqual(0, result())

    def test_retired_optional_portal_workflow_not_available_in_v2_source(self):
        self.assertFalse((ROOT / ".github/workflows/portal-live-test.yml").exists())
        guide=(ROOT/"docs/operations/portal-live-acceptance.md").read_text()
        self.assertIn("Historical v1 acceptance only",guide)
        self.assertIn("do not dispatch the old browser workflow",guide)
        self.assertIn("ordinary Invoicing deployed integration",guide)
        for file in (ROOT/".github/workflows").glob("*.yml"):
            source=file.read_text()
            self.assertNotIn("verify_test_portal.py",source)
            self.assertNotIn("verify_test_scoped_items.py",source)

    def test_old_rollback_fails_before_protected_selection_and_fixture_removed(self):
        source = (ROOT / ".github/workflows/verified-release-rollback.yml").read_text()
        guard = source.split("Refuse retired TEST interactive rollback before protected operations", 1)[1].split("\n      -",1)[0]
        self.assertIn("inputs.action == 'rollback' && inputs.environment == 'test'", guard)
        self.assertIn("exit 1", guard)
        self.assertLess(source.index("Refuse retired TEST"), source.index("  select:"))
        self.assertIn("needs: contract", source)
        self.assertNotIn("TEST_ROLLBACK_DRILL:", source)
        self.assertNotIn("TEST_MCP_OAUTH_CLIENT_SECRET:", source)
        self.assertNotIn("TEST_OAUTH_VERIFICATION: interactive", source)
        self.assertFalse((ROOT / "infra/test-login-reader.bicep").exists())
        self.assertIn("Prove the existing designated PROD fixture", source)
