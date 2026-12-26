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
        # Limit assertions about the ordinary PROD job to that exact job;
        # the reviewed successor adds separate manual TEST and PROD jobs.
        job_source = cls.workflow.split("\njobs:\n", 1)[1]
        boundaries = list(re.finditer(r"(?m)^  ([a-z][a-z-]*):\s*$", job_source))
        cls.jobs = {match[1]: job_source[match.start():boundaries[i + 1].start() if i + 1 < len(boundaries) else len(job_source)]
                    for i, match in enumerate(boundaries)}
        cls.test_job = cls.workflow.split("\n  trusted-test:", 1)[0]
        cls.trusted = cls.jobs["trusted-test"]
        cls.prod = cls.jobs["prod"]
        cls.activated = "manual-prod" in cls.jobs
        if cls.activated:
            # The actual reviewed successor must pair both manual jobs and the
            # protected current-release source/compatibility jobs.
            assert {"manual-test", "manual-source", "manual-compatibility"} <= cls.jobs.keys()

    def test_billee_entra_bundle_is_not_projected(self):
        self.assertNotIn("INVOICEMCPENTRACONFIGURATION", self.workflow.upper())
        self.assertIn("secrets.AZURE_CLIENT_ID", self.test_job)
        self.assertIn("secrets.AZURE_CLIENT_ID", self.prod)

    def test_all_azure_logins_support_shared_repository_variables(self):
        fields = {"client-id": "AZURE_CLIENT_ID", "tenant-id": "AZURE_TENANT_ID",
                  "subscription-id": "AZURE_SUBSCRIPTION_ID"}
        for path in GITHUB.glob("workflows/*.yml"):
            lines = path.read_text().splitlines()
            for index, line in enumerate(lines):
                if "uses: azure/login@" not in line:
                    continue
                with self.subTest(workflow=path.name, line=index + 1):
                    block = []
                    for following in lines[index + 1:]:
                        if following.lstrip().startswith("- "):
                            break
                        block.append(following.strip())
                    for field, name in fields.items():
                        self.assertIn(field + ": ${{ vars." + name + " || secrets." + name + " }}", block)

    def test_environment_specific_inputs_are_explicit(self):
        allowed = {"secrets.TEST_NOTIFICATION_RECIPIENT", "vars.TEST_INVOICE_BILLER",
                   "vars.TEST_INVOICE_ID", "secrets.TEST_INVOICE_TOKEN"}
        readiness_presence = "          READINESS_FIXTURE_CONFIGURED: ${{ (secrets.TEST_INVOICE_BILLER != '' && secrets.TEST_INVOICE_ID != '') || (vars.TEST_INVOICE_BILLER != '' && vars.TEST_INVOICE_ID != '') }}"
        for path in GITHUB.glob("workflows/*.yml"):
            text = path.read_text()
            if path.name == "registration-readiness.yml":
                # Only this fixed same-tier Boolean presence expression is allowed:
                # never project either fixture coordinate into the diagnostic.
                self.assertEqual(1, text.count(readiness_presence), path)
                text = text.replace(readiness_presence, "          READINESS_FIXTURE_CONFIGURED: false")
            if path.name == "verified-release-rollback.yml":
                # Protected PROD read-only before/after fixture checks require
                # the exact private stored coordinates; no other job gets them.
                for field, setting in (("READONLY_INVOICE_BILLER_ID", "TEST_INVOICE_BILLER"),
                                       ("READONLY_INVOICE_ID", "TEST_INVOICE_ID")):
                    projection = "          " + field + ": ${{ secrets." + setting + " }}"
                    self.assertEqual(2, text.count(projection), path)
                    text = text.replace(projection, "          " + field + ": masked")
                self.assertEqual(2, text.count("run: python3 scripts/read-only-fixture.py --report artifacts/rollback-prod/"), path)
            if path == WORKFLOW and self.activated:
                # Only the two reviewed PROD jobs project raw fixture coordinates,
                # each for the required presence check and private read-only check.
                for job in (self.prod, self.jobs["manual-prod"]):
                    self.assertIn("    environment: prod\n", job)
                    for setting, field in (("TEST_INVOICE_BILLER", "READONLY_INVOICE_BILLER_ID"),
                                           ("TEST_INVOICE_ID", "READONLY_INVOICE_ID")):
                        for projection in ("          REQUIRED_" + setting + ": ${{ secrets." + setting + " }}",
                                           "          " + field + ": ${{ secrets." + setting + " }}"):
                            self.assertEqual(1, job.count(projection), path)
                    self.assertIn("run: python scripts/read-only-fixture.py --report artifacts/production-read-only.json", job)
                for setting, field in (("TEST_INVOICE_BILLER", "READONLY_INVOICE_BILLER_ID"),
                                       ("TEST_INVOICE_ID", "READONLY_INVOICE_ID")):
                    for projection in ("          REQUIRED_" + setting + ": ${{ secrets." + setting + " }}",
                                       "          " + field + ": ${{ secrets." + setting + " }}"):
                        self.assertEqual(2, text.count(projection), path)
                        text = text.replace(projection, "          verified-private-projection: masked")
            scoped = set(re.findall(r"(?:vars|secrets)\.(?:TEST|PROD)_\w+", text))
            # The recovery scheduler's nonsecret Boolean is a separate new
            # TEST-only enable flag, never a credential or a raw fixture value.
            local_allowed = allowed | ({"vars.TEST_RECOVERY_REHEARSAL_ENABLED"}
                                       if path.name == "invoice-recovery-rehearsal.yml" else set())
            self.assertFalse(scoped - local_allowed, path)

    def test_required_settings_fail_before_publish_without_disclosing_values(self):
        self.assertIn("- *check_test_settings", self.trusted)
        self.assertIn("run: *check_settings", self.prod)
        script = textwrap.dedent(self.test_job.split("run: &check_settings |\n")[1].split("          PY\n")[0]) + "PY\n"
        common = {"TEST_INVOICE_BILLER", "TEST_INVOICE_ID"}
        identity = {"IDENTITY_" + field for field in (
            "APPLICATION_ID", "ASSERTION_ISSUER", "ASSERTION_PUBLIC_KEY", "EXCHANGE_CLIENT_ID",
            "EXCHANGE_RESOURCE")}
        # The reviewed successor resolves the token privately from the
        # designated Invoice row and permits the old secret only as fallback.
        # A token is therefore no longer a required prepublish setting there.
        prod_names = common if self.activated else common | {"TEST_INVOICE_TOKEN"}
        if self.activated:
            self.assertNotIn("REQUIRED_TEST_INVOICE_TOKEN", self.prod)
            self.assertIn("READONLY_INVOICE_TOKEN: ${{ secrets.TEST_INVOICE_TOKEN }}", self.prod)
            self.assertIn("scripts/read-only-fixture.py", self.prod)
        for job, names in ((self.test_job, common | identity), (self.prod, prod_names)):
            settings = {}
            for name in names:
                key = "REQUIRED_" + name
                if job == self.test_job and name != "IDENTITY_EXCHANGE_RESOURCE":
                    source = re.search(r"^      ([a-z-]+): \$\{\{ vars\." + name + r" \}\}$", job, re.M)
                    self.assertIsNotNone(source, name)
                    expected = "needs.prepare.outputs." + source[1]
                else:
                    expected = ("secrets." if name == "TEST_INVOICE_TOKEN" or
                                (self.activated and job == self.prod and name in common) else "vars.") + name
                self.assertIn(key + ": ${{ " + expected + " }}", job.split("azd package")[0])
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

    def test_reference_settings_follow_each_job_environment(self):
        for job in (self.jobs["test"], self.trusted):
            expected_environment = "    environment:\n      name: test\n      deployment: false\n" if self.activated else "    environment: test\n"
            self.assertIn(expected_environment, job)
            for field in ("BILLER", "ID"):
                source = "needs.prepare.outputs." + ("invoice" if field == "ID" else "biller")
                self.assertIn("TEST_INVOICE_" + field + ": ${{ " + source + " }}", job)
        # The tenant's designated TEST fixture stays scoped to its own environment.
        self.assertIn("    environment: test\n", self.jobs["deploy-test"])
        self.assertIn("    environment: prod\n", self.prod)
        for field in ("BILLER", "ID"):
            self.assertIn("REQUIRED_TEST_INVOICE_" + field + ": ${{ " +
                          ("secrets." if self.activated else "vars.") + "TEST_INVOICE_" + field + " }}", self.prod)
        self.assertIn("secrets.TEST_INVOICE_TOKEN", self.prod)
        self.assertNotIn("secrets.TEST_INVOICE_TOKEN", self.test_job + self.trusted)
        self.assertNotIn("TEST_NOTIFICATION_RECIPIENT", self.prod)
        if self.activated:
            self.assertIn("run: python scripts/read-only-fixture.py --report artifacts/production-read-only.json", self.prod)
        else:
            self.assertIn("--require-fixture", self.prod)

    def test_exchange_settings_use_the_same_names_in_both_test_suites(self):
        for suffix, output in (("APPLICATION_ID", "application"), ("ADDITIONAL_APPLICATION_IDS", "additional"),
                               ("EXCHANGE_CLIENT_ID", "exchange-client")):
            self.assertIn(output + ": ${{ vars.IDENTITY_" + suffix + " }}", self.test_job)
            for job in (self.test_job, self.trusted):
                self.assertIn("TEST_IDENTITY_" + suffix + ": ${{ needs.prepare.outputs." + output + " }}", job)
        for job in (self.test_job, self.trusted):
            self.assertIn("TEST_IDENTITY_EXCHANGE_RESOURCE: ${{ vars.IDENTITY_EXCHANGE_RESOURCE }}", job)
            self.assertNotIn("needs.prepare.outputs.exchange-resource", job)
        for name in ("TEST_INVOICE_BILLER", "TEST_INVOICE_ID", "TEST_IDENTITY_APPLICATION_ID"):
            self.assertIn(name + ":", self.test_job)
            self.assertIn(name + ":", self.trusted)
