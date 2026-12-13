"""Guard stored GitHub names separately from private test-runner inputs."""
from pathlib import Path
import re
import unittest

GITHUB = Path(__file__).resolve().parents[1] / ".github"
WORKFLOW = GITHUB / "reviewed-pipelines/azure-deploy.yml"


class EnvironmentSettingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = WORKFLOW.read_text()
        test, prod = cls.workflow.split("\n  prod:")
        cls.test_job, cls.trusted = test.split("\n  trusted-test:")
        cls.prod = prod

    def test_environment_specific_inputs_are_explicit(self):
        # Ignore the legacy right-hand names while they are migration aliases.
        for path in [WORKFLOW, *GITHUB.glob("workflows/*.yml")]:
            if path.name == WORKFLOW.name and path != WORKFLOW:
                continue  # The active predecessor still uses the original settings.
            text = re.sub(r"(vars|secrets)\.\w+ \|\| \1\.TEST_\w+", "", path.read_text())
            scoped = set(re.findall(r"(?:vars|secrets)\.((?:TEST|PROD)_\w+)", text))
            self.assertFalse(scoped - {"TEST_NOTIFICATION_RECIPIENT", "TEST_MCP_OAUTH_PILOT_COMMIT"}, path)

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
