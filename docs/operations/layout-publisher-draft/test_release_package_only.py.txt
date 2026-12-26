"""Synthetic checks of the package-only instrumentation; no real settings or network."""
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

root = Path(__file__).resolve().parents[1]
staged_verifier = root / ".github/reviewed-pipelines/protected/scripts/verify-release-package-only.py"
verifier = staged_verifier if staged_verifier.is_file() else Path(__file__).with_name("verify-release-package-only.py")
spec = importlib.util.spec_from_file_location("package_only", verifier)
package = importlib.util.module_from_spec(spec)
spec.loader.exec_module(package)


@unittest.skipUnless(shutil.which("true"), "Hosted Unix executable required")
class PackageOnlyChildProofTests(unittest.TestCase):
    def observe(self, commands):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            evidence = root / "observed.jsonl"
            wrapper = root / "wrapper.py"
            wrapper.write_text(package.make_wrapper(shutil.which("true"), evidence))
            for command, variables in commands:
                subprocess.run([sys.executable, str(wrapper), command], env=variables, check=True, timeout=5)
            records = evidence.read_text()
            self.assertNotIn(package.SENTINEL, records)
            self.assertNotIn(package.DEV_GROUP, records)
            self.assertNotIn(package.DEV_SUB, records)
            return [json.loads(row) for row in records.splitlines()]

    def test_observed_clean_tests_and_publish(self):
        rows = self.observe([("test", {}), ("publish", {}), ("fictional-private-arg", {})])
        self.assertEqual([r["command"] for r in rows], ["test", "publish", "other"])
        package.validate_observed(rows)

    def test_missing_publish_or_child_contamination_fails(self):
        with self.assertRaisesRegex(ValueError, "not observed"):
            package.validate_observed(self.observe([("test", {})]))
        for key, value in (("MCP_OAUTH_CLIENT_SECRET", package.SENTINEL),
                           ("AZURE_RESOURCE_GROUP", package.DEV_GROUP),
                           ("AZURE_ENV_NAME", "dev"),
                           ("AZURE_CLIENT_SECRET", package.SENTINEL),
                           ("ACTIONS_ID_TOKEN_REQUEST_TOKEN", package.SENTINEL),
                           ("GITHUB_TOKEN", package.SENTINEL),
                           ("USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES", "true"),
                           ("AZURE_SUBSCRIPTION_ID", package.DEV_SUB),
                           ("OTHER_SYNTHETIC_VALUE", package.SENTINEL)):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "inherited"):
                package.validate_observed(self.observe([("test", {}), ("publish", {key: value})]))


class PrivatePackagePipeTests(unittest.TestCase):
    @unittest.skipUnless(os.name == "posix", "Unix-domain socket constraint")
    def test_deep_runner_home_keeps_isolated_short_pipe_and_cleans_it(self):
        root = Path(__file__).resolve().parents[1]
        staged = root / ".github/reviewed-pipelines/deployment_identity.py"
        source = staged if staged.is_file() else root / "scripts/deployment_identity.py"
        spec = importlib.util.spec_from_file_location("private_pipe_publisher", source)
        publisher = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(publisher)
        with tempfile.TemporaryDirectory(prefix="long-credential-free-package-test-") as directory:
            deep = Path(directory) / ("x" * 75)
            deep.mkdir()
            env = {"PATH": os.environ.get("PATH", "/usr/bin"),
                   "REVIEWED_RELEASE_PUBLISHER_SHA": "a" * 40,
                   "TESTINGPLATFORM_PIPE_DIRECTORY": package.SENTINEL,
                   "MCP_OAUTH_CLIENT_SECRET": package.SENTINEL,
                   "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES": "true"}
            with publisher.clean_build_environment(env, deep) as cleaned:
                pipe = Path(cleaned["TESTINGPLATFORM_PIPE_DIRECTORY"])
                self.assertTrue(pipe.is_dir())
                self.assertLessEqual(len(os.fsencode(pipe / ("0" * 32))), 103)
                self.assertEqual(0, pipe.stat().st_mode & 0o077)
                self.assertNotEqual(str(pipe), package.SENTINEL)
                self.assertNotIn("MCP_OAUTH_CLIENT_SECRET", cleaned)
                self.assertNotIn("USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES", cleaned)
                self.assertTrue(Path(cleaned["HOME"]).is_relative_to(deep))
                self.assertTrue(Path(cleaned["TMPDIR"]).is_relative_to(deep))
                self.assertTrue(Path(cleaned["AZURE_CONFIG_DIR"]).is_relative_to(deep))
                rows = PackageOnlyChildProofTests().observe([("test", {"TESTINGPLATFORM_PIPE_DIRECTORY": str(pipe)}),
                                                            ("publish", {"TESTINGPLATFORM_PIPE_DIRECTORY": str(pipe)})])
                package.validate_observed(rows, require_pipe=True)
            self.assertFalse(pipe.exists())

    def test_package_child_short_pipe_proof_is_required(self):
        rows = PackageOnlyChildProofTests().observe([("test", {}), ("publish", {})])
        with self.assertRaisesRegex(ValueError, "short private"):
            package.validate_observed(rows, require_pipe=True)


class PackageOnlyWorkflowTests(unittest.TestCase):
    def test_each_release_candidate_head_triggers_without_installation_dispatch(self):
        path = Path(__file__).resolve().parents[1] / ".github/workflows/release-package-only-contract.yml"
        source = path.read_text()
        on_push = source.split("  push:\n", 1)[1].split("  workflow_dispatch:", 1)[0]
        self.assertIn("branches: [\'feature/reviewed-release-*\']", on_push)
        self.assertNotIn("paths:", on_push)
        self.assertIn("permissions:\n  contents: read", source)
        self.assertNotIn("id-token:", source)
        self.assertNotIn("azure/login", source)


if __name__ == "__main__":
    unittest.main()
