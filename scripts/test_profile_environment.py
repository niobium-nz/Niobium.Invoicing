"""Profile environment contract for the active exchange pipeline (no Azure calls)."""
import json
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[1]
MAP = "src/Niobium.Invoicing.Server/profile-environments.json"
EXPECTED = {"test": "https://test.api.identity.niobium.co.nz", "prod": "https://api.identity.niobium.co.nz"}


class ProfileEnvironmentTests(unittest.TestCase):
    def test_worker_and_infrastructure_share_the_reviewed_origins(self):
        self.assertEqual(EXPECTED, json.loads((ROOT / MAP).read_text()))
        project = (ROOT / "src/Niobium.Invoicing.Server/Niobium.Invoicing.Server.csproj").read_text()
        self.assertIn('<EmbeddedResource Include="profile-environments.json"', project)
        params = (ROOT / "infra/main.bicepparam").read_text()
        template = (ROOT / "infra/main.bicep").read_text()
        for source in (params, template):
            self.assertIn("loadJsonContent('../" + MAP + "')", source)
        self.assertIn("readEnvironmentVariable('AZURE_ENV_NAME')", params)
        self.assertIn("param profileServiceHost = string(profileOrigins[targetEnvironment])", params)
        self.assertIn("@allowed(['test', 'prod'])", template)
        self.assertIn("string(profileOrigins[environmentName])", template)
        self.assertIn("profileServiceHost == requiredProfileOrigin", template)
        self.assertIn(": fail('Identity Profile origin must match the target environment.')", template)

    def test_registration_table_is_provisioned_once_even_with_an_operator_override(self):
        template = (ROOT / "infra/main.bicep").read_text()
        required = re.search(r"var requiredStorageTables = (\[.*?\])", template)
        self.assertIsNotNone(required)
        names = re.findall(r"'([a-zA-Z]+)'", required[1])
        self.assertEqual(1, names.count("BillerHome"))
        self.assertEqual(1, names.count("BilleeDisablement"))
        self.assertEqual(1, names.count("Role"))
        self.assertEqual(1, names.count("RoleProvisioningOperation"))
        self.assertEqual(len(names), len(set(name.lower() for name in names)))
        self.assertIn("var requiredStorageTableNames = map(requiredStorageTables, requiredName => toLower(requiredName))", template)
        self.assertIn("!contains(requiredStorageTableNames, toLower(tableName))", template)
        self.assertIn("concat(configuredStorageTables, requiredStorageTables, invoiceMcpOAuthTables)", template)

    def test_deployment_inputs_and_authoritative_precedence(self):
        # A raw host is unnecessary; if the current workflow supplies one, it must agree.
        # Independent Bicep filtering below also protects against historical/raw overrides.
        text = (ROOT / ".github/workflows/azure-deploy.yml").read_text()
        deploy_steps = re.findall(r"^          AZURE_ENV_NAME: '(test|prod)'\n(.*?)^        run: ", text, re.MULTILINE | re.DOTALL)
        successor = "\n  manual-prod:\n" in text
        expected = ["test", "prod", "test", "prod"] if successor else ["test", "prod"]
        self.assertEqual(expected, [stage for stage, _ in deploy_steps])
        if successor:
            self.assertIn("\n  manual-test:\n", text)
            self.assertIn("\n  manual-source:\n", text)
            self.assertIn("\n  manual-compatibility:\n", text)
        for stage, raw in deploy_steps:
            supplied = re.findall(r"^          APPSETTING_PROFILEOPTIONS__PROFILESERVICEHOST: '([^']+)'$", raw, re.MULTILINE)
            if supplied:
                self.assertEqual([EXPECTED[stage]], supplied)
        self.assertEqual(len(expected), text.count("run: python3 scripts/deployment_identity.py publish"))
        source = (ROOT / "infra/main.bicep").read_text()
        self.assertRegex(source, r"name: 'ProfileOptions__ProfileServiceHost'\s+value: effectiveProfileOrigin")
        self.assertRegex(source, r"name: 'INVOICING_DEPLOYMENT_ENVIRONMENT'\s+value: environmentName")
        self.assertIn("profileSettings, testProfileWorkloadSettings)", source)
        self.assertIn("var testProfileWorkloadSettings = environmentName == 'test' ? [", source)
        self.assertIn("replace(toLower(setting.name), '__', ':')", source)
        self.assertIn("!contains(reservedDeploymentSettingNames,", source)
        self.assertRegex(source, r"appSettings: concat\(\s*callerAppSettings,[\s\S]+?deploymentSettings\s*\)")

    def test_dev_has_no_cloud_profile_fallback(self):
        template = (ROOT / ".azure/dev/.env").read_text()
        self.assertNotIn("api.identity.niobium.co.nz", template)
        self.assertNotIn("APPSETTING_PROFILEOPTIONS__PROFILESERVICEHOST", template)
