"""Exercise the production Publish shell with synthetic inputs and a local azd stub."""
import base64
import hashlib
import os
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest
import uuid

GITHUB = Path(__file__).resolve().parents[1] / ".github"
WORKFLOW = GITHUB / "workflows/azure-deploy.yml"
CLIENT = "APPSETTING_INVOICEMCPOAUTHOPTIONS__CLIENTS__0__"
BINDING = "APPSETTING_INVOICEIDENTITYBINDINGOPTIONS__BINDINGS__0__"
IDENTITY = "APPSETTING_IDENTITYSERVICEOPTIONS__IDTOKEN"
KEY = "APPSETTING_KV_INVOICEMCPOAUTHOPTIONS__SIGNINGKEY"


class ProductionMcpTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = WORKFLOW.read_text()
        cls.feature, prod = cls.workflow.split("\n  prod:")
        before, publish = prod.split("      - name: Publish\n")
        publish, after = publish.split("      - name: Run production read-only integration tests")
        cls.other_steps = before + after
        cls.inputs, script = publish.split("        run: |\n")
        cls.script = textwrap.dedent(script.split("\n      #")[0]) + "\n"
        private = subprocess.check_output(["openssl", "genrsa", "2048"])
        public = subprocess.check_output(["openssl", "pkey", "-pubout"], input=private).decode()
        cls.settings = {
            "CUSTOM_DOMAIN_NAME": "api.invoicing.niobium.co.nz",
            "MCP_OAUTH_ACCESS": "read",
            "MCP_OAUTH_CLIENT_ID": "sample-chatgpt",
            "MCP_OAUTH_CALLBACK": "https://chatgpt.com/synthetic/callback/",
            "MCP_OAUTH_CLIENT_SECRET": "synthetic-client-secret-0123456789",
            "MCP_OAUTH_SIGNING_KEY": base64.b64encode(b"k" * 32).decode(),
            "IDENTITY_APPLICATION_ID": str(uuid.uuid4()),
            "IDENTITY_ASSERTION_ISSUER": "synthetic-issuer",
            "IDENTITY_ASSERTION_PUBLIC_KEY": public,
            "IDENTITY_MAPPED_SUBJECT_ID": str(uuid.uuid4()),
            "MCP_BILLER_ID": str(uuid.uuid4()),
            "MCP_MANAGEMENT_GROUP_ID": str(uuid.uuid4()),
        }

    def test_activation_is_production_only_and_requires_a_merged_pr(self):
        self.assertNotIn("vars.MCP_OAUTH_ACCESS", self.feature)
        self.assertNotIn("vars.MCP_BILLER_ID", self.feature)
        self.assertNotIn("vars.MCP_MANAGEMENT_GROUP_ID", self.feature)
        self.assertIn("environment: prod", self.other_steps)
        self.assertIn("github.event_name == 'pull_request' && github.event.pull_request.merged == true "
                      "&& github.event.pull_request.base.ref == 'main'", self.other_steps)
        self.assertIn("--require-fixture", self.other_steps)
        self.assertIn("READONLY_API_URL: https://api.invoicing.niobium.co.nz", self.other_steps)

    def test_rollback_keeps_transaction_expiry_independent_of_customer_login(self):
        enabled = self.publish(self.settings)
        self.assertEqual("true", enabled["APPSETTING_INVOICEMCPOAUTHOPTIONS__ENABLED"])
        for access in ("disabled", ""):
            disabled = self.publish(self.settings | {"MCP_OAUTH_ACCESS": access})
            self.assertFalse(any("MCP" in name or "BINDINGS" in name for name in disabled))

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
        origin = "https://" + self.settings["CUSTOM_DOMAIN_NAME"]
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
        self.assertNotIn("REFERENCE_", self.inputs + self.script)
        self.assertNotIn("TOKENEXCHANGECLIENTIDS", self.inputs + self.script)
        self.assertNotIn("EXCHANGERESOURCE", self.inputs + self.script)
        for name in self.settings:
            if name in ("MCP_OAUTH_CLIENT_SECRET", "MCP_OAUTH_SIGNING_KEY"):
                gate = "(vars.MCP_OAUTH_ACCESS == 'read' || vars.MCP_OAUTH_ACCESS == 'read-draft')"
                self.assertIn(name + ": ${{ " + gate + " && secrets." + name + " || '' }}", self.inputs)
                self.assertEqual(1, self.inputs.count("secrets." + name))
            else:
                context = "secrets" if name == "CUSTOM_DOMAIN_NAME" else "vars"
                self.assertIn(name + ": ${{ " + context + "." + name + " }}", self.inputs)

    def publish(self, settings, success=True, vault="existing"):
        # Emit only the names and selected non-secret projections of this isolated environment.
        stub = """
        az() {
          [[ "$1" == keyvault && "$*" == *"niobiuminvoicing-kv-prod"* && "$*" != *"$EXPECTED_KEY"* ]] || exit 40
          if [[ "$2" == show ]]; then
            [[ "$*" == *"--resource-group fixture-prod"* && "$*" == *"--output none"* ]] || exit 41
            echo lookup >&2
            [[ "$VAULT" != lookup-failed ]]
            return
          fi
          [[ "$2" == secret && ( "$3" == list || "$*" == *"INVOICEMCPOAUTHOPTIONS--SIGNINGKEY"* ) ]] || exit 42
          echo "$3" >&2
          case "$3" in
            list)
              case "$VAULT" in
                list-failed) echo '[]'; return 1 ;;
                bad-metadata) echo '[{}]' ;;
                missing|write-failed) echo '[{"name":"OTHER"}]' ;;
                lowercase) echo '[{"name":"invoicemcpoauthoptions--signingkey"}]' ;;
                *) echo '[{"name":"INVOICEMCPOAUTHOPTIONS--SIGNINGKEY"}]' ;;
              esac ;;
            set)
              [[ "$*" == *"--output none"* && "$8" == --file && "$(<"$9")" == "$EXPECTED_KEY" ]] || exit 43
              [[ "$VAULT" != write-failed ]] ;;
            show)
              [[ "$VAULT" != read-failed ]] || return 1
              if [[ "$VAULT" == invalid ]]; then echo invalid; else echo "$EXPECTED_KEY"; fi ;;
            *) exit 44 ;;
          esac
        }
        azd() {
          [[ -z "${MCP_OAUTH_CLIENT_SECRET+x}${MCP_OAUTH_SIGNING_KEY+x}" ]] || exit 33
          if [[ "$1" == provision && "$MCP_OAUTH_ACCESS" == read* ]]; then
            echo provision >&2
            [[ "$APPSETTING_KV_INVOICEMCPOAUTHOPTIONS__SIGNINGKEY" == "$EXPECTED_KEY" ]] || exit 34
          else
            [[ -z "${APPSETTING_KV_INVOICEMCPOAUTHOPTIONS__SIGNINGKEY+x}" ]] || exit 35
          fi
          echo "$1"
          if [[ "$1" == provision ]]; then
            for name in ${!APPSETTING_@}; do
              [[ "$name" == APPSETTING_KV_* || "$name" == *PUBLICKEY ]] || echo "$name=${!name}"
            done
            if [[ "$MCP_OAUTH_ACCESS" == read* ]]; then
              [[ "$APPSETTING_IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY" == "$IDENTITY_ASSERTION_PUBLIC_KEY" ]] || exit 36
            fi
          fi
        }
        """
        env = {"PATH": os.environ["PATH"], IDENTITY + "AUDIENCE": "existing",
               "AZURE_RESOURCE_GROUP": "fixture-prod", "VAULT": vault,
               "EXPECTED_KEY": self.settings["MCP_OAUTH_SIGNING_KEY"], **settings}
        with tempfile.TemporaryDirectory() as temp:
            result = subprocess.run(["bash", "-e"], input=textwrap.dedent(stub) + self.script,
                                    env=env | {"TMPDIR": temp}, text=True, capture_output=True)
            self.assertEqual([], list(Path(temp).iterdir()))
        for name in ("MCP_OAUTH_CLIENT_SECRET", "MCP_OAUTH_SIGNING_KEY", "IDENTITY_ASSERTION_PUBLIC_KEY"):
            self.assertNotIn(self.settings[name], result.stdout + result.stderr)
        self.assertEqual(success, result.returncode == 0, result.stderr)
        if vault in ("lookup-failed", "list-failed", "bad-metadata", "write-failed", "read-failed", "invalid"):
            self.assertEqual(["package"], result.stdout.splitlines())
            self.assertNotIn("provision", result.stderr)
            return result.stderr.splitlines()
        if not success:
            self.assertEqual("", result.stdout, "validation must precede every azd command")
            self.assertIn("Invalid", result.stderr)
            return
        sequence = []
        if settings.get("MCP_OAUTH_ACCESS") in ("read", "read-draft"):
            sequence = ["lookup", "list"] + (["set"] if vault == "missing" else []) + ["show", "provision"]
        self.assertEqual(sequence, result.stderr.splitlines())
        lines = result.stdout.splitlines()
        self.assertEqual(["package", "provision", "deploy"], [line for line in lines if "=" not in line])
        return dict(line.split("=", 1) for line in lines if "=" in line)

    def test_absent_or_disabled_preserves_existing_production_identity(self):
        for settings in ({}, {**self.settings, "MCP_OAUTH_ACCESS": "disabled"}):
            self.assertEqual({IDENTITY + "AUDIENCE": "existing"}, self.publish(settings))

    def test_first_activation_seeds_the_key_before_app_settings_and_stops_on_vault_errors(self):
        existing = self.publish(self.settings)
        self.assertEqual(existing, self.publish(self.settings, vault="lowercase"))
        self.assertEqual(existing, self.publish(self.settings, vault="missing"))
        for failure in ("lookup-failed", "list-failed", "bad-metadata", "write-failed", "read-failed", "invalid"):
            with self.subTest(failure=failure):
                calls = self.publish(self.settings, success=False, vault=failure)
                self.assertEqual(failure == "write-failed", "set" in calls)

    def test_client_and_binding_agree_for_each_grant(self):
        for access in ("read", "read-draft"):
            values = self.settings | {"MCP_OAUTH_ACCESS": access}
            actual = self.publish(values)
            scopes = "invoicing.mcp.read" + (" invoicing.mcp.draft" if access == "read-draft" else "")
            self.assertEqual({
                IDENTITY + "AUDIENCE": values["IDENTITY_APPLICATION_ID"],
                IDENTITY + "ISSUER": values["IDENTITY_ASSERTION_ISSUER"],
                BINDING + "IDENTITYAPPLICATIONID": values["IDENTITY_APPLICATION_ID"],
                BINDING + "IDENTITYSUBJECTID": values["IDENTITY_MAPPED_SUBJECT_ID"],
                BINDING + "BILLERID": values["MCP_BILLER_ID"],
                BINDING + "MANAGEMENTGROUPID": values["MCP_MANAGEMENT_GROUP_ID"],
                BINDING + "MAYREADMCP": "true",
                BINDING + "MAYCREATEMCPDRAFTS": str(access == "read-draft").lower(),
                "APPSETTING_INVOICEMCPOAUTHOPTIONS__ENABLED": "true",
                "APPSETTING_INVOICEMCPOAUTHOPTIONS__ISSUER": "https://api.invoicing.niobium.co.nz",
                "APPSETTING_INVOICEMCPOAUTHOPTIONS__RESOURCE": "https://api.invoicing.niobium.co.nz/mcp",
                "APPSETTING_INVOICEMCPOAUTHOPTIONS__MAXIMUMSTARTSPERMINUTE": "16",
                CLIENT + "TYPE": "Confidential",
                CLIENT + "CLIENTID": values["MCP_OAUTH_CLIENT_ID"],
                CLIENT + "REDIRECTURIS__0": values["MCP_OAUTH_CALLBACK"],
                CLIENT + "CLIENTSECRETSHA256": hashlib.sha256(values["MCP_OAUTH_CLIENT_SECRET"].encode()).hexdigest(),
                CLIENT + "ALLOWEDSCOPES": scopes,
            }, actual)

    def test_partial_or_invalid_input_prevents_deployment(self):
        cases = [(name, " ") for name in self.settings]
        cases.extend([
            ("MCP_OAUTH_ACCESS", "draft"),
            ("CUSTOM_DOMAIN_NAME", "test.api.invoicing.niobium.co.nz"),
            ("MCP_OAUTH_CALLBACK", "https://chatgpt.com.evil.invalid/callback"),
            ("MCP_OAUTH_CALLBACK", "https://chatgpt.com/*"),
            ("MCP_OAUTH_CALLBACK", "https://chatgpt.com/callback#fragment"),
            ("MCP_OAUTH_CALLBACK", "http://chatgpt.com/callback"),
            ("MCP_OAUTH_CLIENT_SECRET", "short"),
            ("MCP_OAUTH_CLIENT_SECRET", self.settings["MCP_OAUTH_SIGNING_KEY"]),
            ("MCP_OAUTH_SIGNING_KEY", base64.b64encode(b"k" * 31).decode()),
            ("MCP_BILLER_ID", str(uuid.UUID(int=0))),
            ("IDENTITY_ASSERTION_PUBLIC_KEY", "-----BEGIN PUBLIC KEY-----\nYQ==\n-----END PUBLIC KEY-----"),
        ])
        for name, bad in cases:
            with self.subTest(name=name):
                self.publish(self.settings | {name: bad}, success=False)
