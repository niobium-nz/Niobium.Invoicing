"""Guard stored GitHub names separately from private test-runner inputs."""
from pathlib import Path
import os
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

    def test_customer_entra_bundle_is_not_projected(self):
        self.assertNotIn("INVOICEMCPENTRACONFIGURATION", self.workflow.upper())
        self.assertIn("secrets.AZURE_CLIENT_ID", self.test_job)
        self.assertIn("secrets.AZURE_CLIENT_ID", self.prod)

    def test_environment_specific_inputs_are_explicit(self):
        allowed = {"secrets.TEST_NOTIFICATION_RECIPIENT", "vars.TEST_MCP_OAUTH_PILOT_COMMIT"}
        for path in GITHUB.glob("workflows/*.yml"):
            scoped = set(re.findall(r"(?:vars|secrets)\.(?:TEST|PROD)_\w+", path.read_text()))
            self.assertFalse(scoped - allowed, path)

    def test_required_settings_fail_before_publish_without_disclosing_values(self):
        self.assertIn("- *check_test_settings", self.trusted)
        self.assertIn("run: *check_settings", self.prod)
        script = textwrap.dedent(self.test_job.split("run: &check_settings |\n")[1].split("          PY\n")[0]) + "PY\n"
        common = {"REFERENCE_INVOICE_BILLER", "REFERENCE_INVOICE_ID"}
        identity = {"IDENTITY_" + field for field in (
            "APPLICATION_ID", "ASSERTION_ISSUER", "ASSERTION_PUBLIC_KEY", "EXCHANGE_CLIENT_ID",
            "EXCHANGE_RESOURCE", "MAPPED_SUBJECT_ID")}
        for job, names in ((self.test_job, common | identity | {"REFERENCE_MANAGEMENT_GROUP_ID"}),
                           (self.prod, common | {"REFERENCE_INVOICE_TOKEN"})):
            settings = {}
            for name in names:
                context = "secrets" if name == "REFERENCE_INVOICE_TOKEN" else "vars"
                key = "REQUIRED_" + name
                self.assertIn(key + ": ${{ " + context + "." + name + " }}", job.split("azd package")[0])
                settings[key] = "synthetic-" + name
            for missing in [None, *settings]:
                with self.subTest(missing=missing):
                    env = settings | ({missing: " "} if missing else {})
                    result = subprocess.run(["bash", "-e"], input=script, text=True, capture_output=True, env=env)
                    self.assertEqual(missing is None, result.returncode == 0, result.stderr)
                    self.assertNotIn("synthetic-", result.stderr + result.stdout)
                    if missing:
                        self.assertIn(missing.removeprefix("REQUIRED_"), result.stderr)

    def test_operator_instructions_use_the_approved_test_host(self):
        root = GITHUB.parent
        origin = "https://test.api.invoicing.niobium.co.nz"
        test = (root / "src/Niobium.Invoicing.Deployment.Tests/DeployedMcpOAuthTests.cs").read_text()
        self.assertIn(f'const string approvedOrigin = "{origin}";', test)
        for name in ("authentication-rollout.md", "environment-configuration.md"):
            doc = (root / "docs" / name).read_text()
            self.assertIn(f"`{origin}`", doc)
            self.assertIn(f"`{origin}/mcp`", doc)
            for host in re.findall(r"https://([a-z0-9.-]+\.api\.invoicing\.niobium\.co\.nz)", doc):
                self.assertEqual("https://" + host, origin, name)

    def test_published_test_origin_matches_the_verified_host(self):
        publish = self.test_job.split("      - name: Publish\n")[1]
        self.assertIn("CUSTOM_DOMAIN_NAME: ${{ secrets.CUSTOM_DOMAIN_NAME }}", publish)
        self.assertNotIn("TEST_MCP_OAUTH_ISSUER", self.workflow)
        self.assertNotIn("TEST_MCP_OAUTH_RESOURCE", self.workflow)
        # Exercise the actual publication script with a stub in place of Azure.
        shell = textwrap.dedent(publish.split("run: |\n")[1].split("      - name:")[0])
        inputs = re.findall(r"APPSETTING_[A-Z_0-9]+", shell.split("for setting in")[1].split("; do")[0])
        environment = {**dict.fromkeys(inputs, "fixture"), "PATH": os.environ["PATH"],
                       "GITHUB_SHA": "a" * 40, "TEST_MCP_OAUTH_PILOT_COMMIT": "a" * 40,
                       "TEST_MCP_OAUTH_CLIENT_ID": "client", "TEST_MCP_OAUTH_CLIENT_SECRET": "fixture-secret",
                       "TEST_MCP_OAUTH_CALLBACK": "https://example.invalid/callback",
                       "TEST_MCP_OAUTH_SIGNING_KEY": "YWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWE="}
        stub = ('azd() { echo "$APPSETTING_BILLINGOPTIONS__GETINVOICEENDPOINT" '
                '"$APPSETTING_INVOICEMCPOAUTHOPTIONS__ISSUER" "$APPSETTING_INVOICEMCPOAUTHOPTIONS__RESOURCE"; }\n')
        host = "test.api.invoicing.niobium.co.nz"
        for domain in (host, "", "api.invoicing.niobium.co.nz", "other.example", host + "/"):
            result = subprocess.run(["bash", "-e"], input=stub + shell, text=True, capture_output=True,
                                    env={**environment, "CUSTOM_DOMAIN_NAME": domain})
            self.assertEqual(domain == host, result.returncode == 0, result.stderr)
            self.assertNotIn("fixture-secret", result.stdout + result.stderr)
            origin = "https://" + host
            expected = [f"{origin} {origin} {origin}/mcp"] * 3 if domain == host else []
            self.assertEqual(expected, result.stdout.splitlines())

    def test_reference_settings_follow_each_job_environment(self):
        for job in (self.test_job, self.trusted, self.prod):
            self.assertIn("environment: " + ("prod" if job == self.prod else "test"), job)
            for field in ("BILLER", "ID"):
                self.assertIn("vars.REFERENCE_INVOICE_" + field, job)
        self.assertIn("secrets.REFERENCE_INVOICE_TOKEN", self.prod)
        self.assertNotIn("secrets.REFERENCE_INVOICE_TOKEN", self.test_job + self.trusted)
        self.assertNotIn("TEST_NOTIFICATION_RECIPIENT", self.prod)
        self.assertIn("--require-fixture", self.prod)

    def test_exchange_settings_use_the_same_names_in_both_test_suites(self):
        for suffix in ("APPLICATION_ID", "ASSERTION_ISSUER", "ASSERTION_PUBLIC_KEY",
                       "EXCHANGE_CLIENT_ID", "EXCHANGE_RESOURCE"):
            lookup = f"vars.IDENTITY_{suffix}"
            for job in (self.test_job, self.trusted):
                self.assertIn(lookup, job)
        for name in ("IDENTITY_MAPPED_SUBJECT_ID", "REFERENCE_MANAGEMENT_GROUP_ID"):
            self.assertIn(f"vars.{name}", self.test_job)

    def test_only_selected_candidate_receives_test_oauth_secrets(self):
        for name in ("CLIENT_ID", "CALLBACK"):
            self.assertEqual(2, self.test_job.count("vars.MCP_OAUTH_" + name))
        for name, count in (("CLIENT_SECRET", 2), ("SIGNING_KEY", 1)):
            key = "secrets.MCP_OAUTH_" + name
            self.assertEqual(count, self.test_job.count(key))
            self.assertNotIn(key, self.trusted)
            self.assertEqual(count, self.test_job.count(
                "vars.TEST_MCP_OAUTH_PILOT_COMMIT == github.sha && " + key + " || ''"))
        self.assertNotIn("vars.MCP_OAUTH_", self.trusted)
        self.assertNotIn("TEST_MCP_OAUTH", self.prod)
        self.assertNotIn("secrets.TEST_MCP_OAUTH_", self.workflow)
