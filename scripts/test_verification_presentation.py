"""Source-level display configuration checks; no deployment or external service."""
import json
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


class VerificationPresentationTests(unittest.TestCase):
    def test_named_deployment_descriptor_matches_owning_identity_delivery(self):
        descriptor = json.loads((ROOT / "infra/verification-presentation.json").read_text())
        self.assertEqual({"test": "operator-assisted", "prod": "check-mailbox"}, descriptor)
        params = (ROOT / "infra/main.bicepparam").read_text()
        self.assertIn("var verificationPresentation = loadJsonContent('verification-presentation.json')", params)
        self.assertIn("param verificationPresentationHint = verificationPresentation[targetEnvironment]", params)

    def test_single_ordinary_nonsecret_projection_does_not_override_existing_settings(self):
        template = (ROOT / "infra/main.bicep").read_text()
        self.assertIn("@allowed(['', 'operator-assisted', 'check-mailbox'])", template)
        self.assertIn("param verificationPresentationHint string = ''", template)
        self.assertEqual(1, template.count("name: 'InvoiceVerificationPresentation__Hint'"))
        self.assertRegex(template, r"var verificationPresentationSettings = \[\s*\{\s*name: 'InvoiceVerificationPresentation__Hint'\s*value: verificationPresentationHint\s*\}\s*\]")
        self.assertEqual(1, template.count("var deploymentSettings = concat(concat(scopedItemPilotSettings, testRecipientLinkSettings, publicBillingEndpointSettings, invoiceMcpOAuthSettings, profileSettings, testProfileWorkloadSettings), verificationPresentationSettings)"))
        # Existing normalized name and Key Vault alias filtering also applies to the new reserved setting.
        self.assertIn("replace(toLower(setting.name), '__', ':')", template)
        self.assertIn("'kv_${settingName}'", template)
        self.assertIn("!contains(reservedDeploymentSettingNames, replace(toLower(setting.name), '__', ':'))", template)

    def test_both_existing_renderers_use_fixed_presentation_helper(self):
        server = ROOT / "src/Niobium.Invoicing.Server"
        helper = (server / "InvoiceVerificationPresentation.cs").read_text()
        self.assertIn('configuration?[Setting] switch', helper)
        self.assertIn('"operator-assisted" => OperatorInstruction', helper)
        self.assertIn('"check-mailbox" => MailboxInstruction', helper)
        self.assertIn('_ => NeutralInstruction', helper)
        self.assertNotRegex(helper, r"INVOICING_DEPLOYMENT_ENVIRONMENT|Issuer|ProfileServiceHost|HttpClient")
        self.assertIn("string instruction = InvoiceVerificationPresentation.Read(presentationConfiguration);",
                      (server / "InvoiceMcpOAuthBrowser.cs").read_text())
        self.assertIn("HtmlEncoder.Default.Encode(InvoiceVerificationPresentation.Read(configuration))",
                      (server / "InvoiceOperationsPage.cs").read_text())
        self.assertIn('data-verification-instruction=""',
                      (server / "OperationsPage/index.html").read_text())
