"""Guard the production deployment boundary. Shared projection tests live in test_deployment_identity."""
from pathlib import Path
import unittest

GITHUB = Path(__file__).resolve().parents[1] / ".github"


class ProductionMcpTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        workflow = (GITHUB / "workflows/azure-deploy.yml").read_text()
        # The manual reviewed PROD workflow is a distinct operation with its
        # own admission and reconciliation tests, not a second ordinary publish.
        prod = workflow.split("\n  prod:", 1)[1].split("\n  manual-source:", 1)[0]
        before, publish = prod.split("      - name: Publish\n", 1)
        cls.inputs, after = publish.split("      - name: Run production read-only integration tests")
        cls.other_steps = before + after
        cls.settings = ("CUSTOM_DOMAIN_NAME", "MCP_OAUTH_ACCESS", "MCP_OAUTH_CLIENT_ID", "MCP_OAUTH_CALLBACK",
                        "MCP_OAUTH_CLIENT_SECRET", "MCP_OAUTH_SIGNING_KEY", "IDENTITY_APPLICATION_ID",
                        "IDENTITY_ADDITIONAL_APPLICATION_IDS", "IDENTITY_ASSERTION_ISSUER", "IDENTITY_ASSERTION_PUBLIC_KEY",
                        "IDENTITY_EXCHANGE_CLIENT_ID", "IDENTITY_EXCHANGE_RESOURCE")

    def test_production_requires_a_merged_pr(self):
        self.assertIn("environment: prod", self.other_steps)
        self.assertIn("github.event_name == 'pull_request' && github.event.pull_request.merged == true "
                      "&& github.event.pull_request.base.ref == 'main'", self.other_steps)
        if "scripts/read-only-fixture.py" in self.other_steps:
            self.assertIn("--require-fixture", (GITHUB.parent / "scripts/read-only-fixture.py").read_text())
            self.assertIn("READONLY_INVOICE_BILLER_ID: ${{ secrets.TEST_INVOICE_BILLER }}", self.other_steps)
            self.assertIn("READONLY_INVOICE_ID: ${{ secrets.TEST_INVOICE_ID }}", self.other_steps)
        else:
            self.assertIn("--require-fixture", self.other_steps)
        self.assertIn("READONLY_API_URL: https://api.invoicing.niobium.co.nz", self.other_steps)

    def test_rollback_keeps_transaction_expiry_independent_of_billee_login(self):
        # The deployment reserves these settings and replaces caller overrides.
        # OAuthRetentionStorageTests exercises the corresponding worker with login off.
        infra = GITHUB.parent / "infra"
        self.assertIn("param maintainMcpOAuthTransactions = true\n", (infra / "main.bicepparam").read_text())
        template = (infra / "main.bicep").read_text()
        self.assertIn("var invoiceMcpOAuthCleanupEnabled = invoiceMcpOAuthEnabled || maintainMcpOAuthTransactions", template)
        self.assertIn("var invoiceMcpOAuthTables = invoiceMcpOAuthCleanupEnabled &&", template)
        self.assertIn("name: 'INVOICEMCPOAUTHOPTIONS__ENABLED'\n    value: invoiceMcpOAuthEnabled ? 'true' : 'false'", template)
        self.assertIn("name: 'INVOICEMCPOAUTHOPTIONS__CLEANUPENABLED'\n    "
                      "value: invoiceMcpOAuthCleanupEnabled ? 'true' : 'false'", template)
        for switch in ("AzureWebJobs.InvoiceMcpOAuthCleanup.Disabled", "AzureWebJobs_InvoiceMcpOAuthCleanup_Disabled"):
            self.assertIn(f"name: '{switch}'\n    value: invoiceMcpOAuthCleanupEnabled ? 'false' : 'true'", template)

    def test_production_setup_uses_the_published_host(self):
        docs = GITHUB.parent / "docs"
        guide = (docs / "authentication-rollout.md").read_text().split(
            "### Production ChatGPT connection")[1].split("### OAuth maintenance")[0]
        origin = "https://api.invoicing.niobium.co.nz"
        self.assertNotIn("test.api.", guide)
        for suffix in ("", "/mcp", "/oauth/authorize", "/oauth/token"):
            self.assertIn(f"`{origin}{suffix}`", guide)

    def test_production_inventory_lists_every_input_and_access_mode(self):
        inventory = (GITHUB.parent / "docs/environment-configuration.md").read_text().split(
            "## Production MCP OAuth")[1].split("## Invoice terminology")[0]
        for name in self.settings:
            self.assertIn(f"`{name}`", inventory)
        for mode in ("disabled", "read", "read-draft"):
            self.assertIn(f"`{mode}`", inventory)

    def test_only_opted_in_production_publish_receives_its_secrets(self):
        self.assertNotIn("MCP_OAUTH", self.other_steps)
        for name in self.settings:
            if name in ("MCP_OAUTH_CLIENT_SECRET", "MCP_OAUTH_SIGNING_KEY"):
                gate = "(vars.MCP_OAUTH_ACCESS == 'read' || vars.MCP_OAUTH_ACCESS == 'read-draft')"
                self.assertIn(name + ": ${{ " + gate + " && secrets." + name + " || '' }}", self.inputs)
                self.assertEqual(1, self.inputs.count("secrets." + name))
            else:
                context = "secrets" if name == "CUSTOM_DOMAIN_NAME" else "vars"
                self.assertIn(name + ": ${{ " + context + "." + name + " }}", self.inputs)
