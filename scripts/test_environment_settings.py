"""Guard stored GitHub names separately from private test-runner inputs."""
from pathlib import Path
import re
import subprocess
import textwrap
import unittest

GITHUB = Path(__file__).resolve().parents[1] / ".github"
WORKFLOW = GITHUB / "workflows/azure-deploy.yml"


class EnvironmentSettingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = WORKFLOW.read_text()
        test, prod = cls.workflow.split("\n  prod:")
        cls.test_job, cls.trusted = test.split("\n  trusted-test:")
        cls.prod = prod

    def test_environment_specific_inputs_are_explicit(self):
        # Limit temporary aliases to the reviewed variable and secret names.
        aliases = {
            "vars.TEST_IDENTITY_APPLICATION_ID", "vars.TEST_IDENTITY_ASSERTION_PUBLIC_KEY",
            "vars.TEST_IDENTITY_ASSERTION_ISSUER", "vars.TEST_IDENTITY_EXCHANGE_CLIENT_ID",
            "vars.TEST_IDENTITY_EXCHANGE_RESOURCE", "vars.TEST_IDENTITY_MAPPED_SUBJECT_ID",
            "vars.TEST_REFERENCE_MANAGEMENT_GROUP_ID", "vars.TEST_INVOICE_BILLER",
            "vars.TEST_INVOICE_ID", "secrets.TEST_INVOICE_TOKEN",
        }
        for path in GITHUB.glob("workflows/*.yml"):
            allowed = {"secrets.TEST_NOTIFICATION_RECIPIENT", "vars.TEST_MCP_OAUTH_PILOT_COMMIT"}
            if path == WORKFLOW:
                allowed.update(aliases)
            scoped = set(re.findall(r"(?:vars|secrets)\.(?:TEST|PROD)_\w+", path.read_text()))
            self.assertFalse(scoped - allowed, path)

    def test_groups_cannot_mix_old_and_new_values(self):
        self.assertIn("- *check_test_settings", self.trusted)
        self.assertIn("run: *check_settings", self.prod)
        script = textwrap.dedent(self.test_job.split("run: &check_settings |\n")[1].split("          PY\n")[0]) + "PY\n"
        for job, expected in ((self.test_job, 9), (self.prod, 3)):
            # Every fallback must be covered by its pair in the preflight.
            pairs = set(re.findall(r"(vars|secrets)\.(\w+) \|\| \1\.(TEST_\w+)", job))
            self.assertEqual(expected, len(pairs))
            self.assertLess(job.index("OLD_REFERENCE_INVOICE_ID:"), job.index("azd package"))
            settings = {}
            for context, name, legacy in pairs:
                for prefix, key in (("NEW_", name), ("OLD_", legacy)):
                    self.assertIn(prefix + name + ": ${{ " + context + "." + key + " }}", job)
                    settings[prefix + name] = "synthetic-" + name

            def check(valid, **updates):
                result = subprocess.run(["bash", "-e"], input=script, text=True, capture_output=True,
                                        env={**settings, **updates})
                self.assertEqual(valid, result.returncode == 0, result.stderr)
                self.assertNotIn("synthetic-", result.stderr + result.stdout)

            check(True)
            for prefix in ("OLD_", "NEW_"):
                check(True, **{key: "" for key in settings if key.startswith(prefix)})
            check(False, **dict.fromkeys(settings, ""))
            for _, name, _ in pairs:
                check(False, **{"NEW_" + name: ""})
                check(False, **{"NEW_" + name: "synthetic-different"})

    def test_reference_settings_follow_each_job_environment(self):
        for job in (self.test_job, self.trusted, self.prod):
            self.assertIn("environment: " + ("prod" if job == self.prod else "test"), job)
            for field in ("BILLER", "ID"):
                self.assertIn("vars.REFERENCE_INVOICE_" + field + " || vars.TEST_INVOICE_" + field, job)
        self.assertIn("secrets.REFERENCE_INVOICE_TOKEN || secrets.TEST_INVOICE_TOKEN", self.prod)
        self.assertNotIn("secrets.REFERENCE_INVOICE_TOKEN", self.test_job + self.trusted)
        self.assertNotIn("TEST_NOTIFICATION_RECIPIENT", self.prod)
        self.assertIn("--require-fixture", self.prod)

    def test_exchange_settings_use_the_same_names_in_both_test_suites(self):
        for suffix in ("APPLICATION_ID", "ASSERTION_ISSUER", "ASSERTION_PUBLIC_KEY",
                       "EXCHANGE_CLIENT_ID", "EXCHANGE_RESOURCE"):
            lookup = f"vars.IDENTITY_{suffix} || vars.TEST_IDENTITY_{suffix}"
            for job in (self.test_job, self.trusted):
                self.assertIn(lookup, job)
        for name in ("IDENTITY_MAPPED_SUBJECT_ID", "REFERENCE_MANAGEMENT_GROUP_ID"):
            self.assertIn(f"vars.{name} || vars.TEST_{name}", self.test_job)

    def test_only_selected_candidate_receives_oauth_secrets(self):
        for name in ("CLIENT_ID", "CALLBACK"):
            self.assertEqual(2, self.test_job.count("vars.MCP_OAUTH_" + name))
        for name, count in (("CLIENT_SECRET", 2), ("SIGNING_KEY", 1)):
            key = "secrets.MCP_OAUTH_" + name
            self.assertEqual(count, self.workflow.count(key))
            self.assertEqual(count, self.test_job.count(
                "vars.TEST_MCP_OAUTH_PILOT_COMMIT == github.sha && " + key + " || ''"))
        self.assertNotIn("vars.MCP_OAUTH_", self.trusted + self.prod)
        self.assertNotIn("MCP_OAUTH", self.prod)
        self.assertNotIn("secrets.TEST_MCP_OAUTH_", self.workflow)
