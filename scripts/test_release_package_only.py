"""Synthetic checks of the package-only instrumentation; no real settings or network."""
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("package_only", Path(__file__).with_name("verify-release-package-only.py"))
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
                           ("AZURE_SUBSCRIPTION_ID", package.DEV_SUB),
                           ("OTHER_SYNTHETIC_VALUE", package.SENTINEL)):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "inherited"):
                package.validate_observed(self.observe([("test", {}), ("publish", {key: value})]))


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
