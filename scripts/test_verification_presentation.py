"""Source-level display configuration checks; no deployment or external service."""
import json
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


class VerificationPresentationTests(unittest.TestCase):
    def test_retired_stage_descriptor_is_not_projected(self):
        self.assertFalse((ROOT / "infra/verification-presentation.json").exists())
        params = (ROOT / "infra/main.bicepparam").read_text()
        self.assertNotIn("verificationPresentation", params)
        template = (ROOT / "infra/main.bicep").read_text()
        self.assertNotIn("verificationPresentationHint", template)
        self.assertNotIn("name: 'InvoiceVerificationPresentation__Hint'", template)

    def test_retired_setting_aliases_remain_reserved(self):
        template = (ROOT / "infra/main.bicep").read_text()
        self.assertIn("['invoiceverificationpresentation:hint', 'kv_invoiceverificationpresentation:hint']", template)
        self.assertIn("replace(toLower(setting.name), '__', ':')", template)
        self.assertIn("'kv_${settingName}'", template)
        self.assertIn("!contains(reservedDeploymentSettingNames, replace(toLower(setting.name), '__', ':'))", template)

    def test_both_existing_renderers_use_fixed_presentation_helper(self):
        server = ROOT / "src/Niobium.Invoicing.Server"
        helper = (server / "InvoiceVerificationPresentation.cs").read_text()
        self.assertIn("Read(IConfiguration? _) => MailboxInstruction", helper)
        self.assertNotIn("operator-assisted", helper)
        self.assertNotIn("No email is sent in TEST", helper)
        self.assertNotRegex(helper, r"INVOICING_DEPLOYMENT_ENVIRONMENT|Issuer|ProfileServiceHost|HttpClient")
        self.assertIn("string instruction = InvoiceVerificationPresentation.Read(presentationConfiguration);",
                      (server / "InvoiceMcpOAuthBrowser.cs").read_text())
        self.assertIn("HtmlEncoder.Default.Encode(InvoiceVerificationPresentation.Read(configuration))",
                      (server / "InvoiceOperationsPage.cs").read_text())
        self.assertIn('data-verification-instruction=""',
                      (server / "OperationsPage/index.html").read_text())
