"""Keep the ordinary parameter contract independent of the selected Azd environment."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]


class OrdinaryLayoutParameterTests(unittest.TestCase):
    def test_every_compilation_checks_the_independent_selection_and_exact_boolean(self):
        # The separate publisher must be installed first. No fallback for a lost
        # explicit false or a selected Azd environment shadowing the runner input.
        params = (ROOT / "infra/main.bicepparam").read_text()
        self.assertIn("var targetEnvironment = readEnvironmentVariable('AZURE_ENV_NAME')", params)
        self.assertIn("var selectedLayout = readEnvironmentVariable('USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES')", params)
        self.assertIn("var reviewedLayout = loadTextContent('./.reviewed-item-layout')", params)
        self.assertIn(
            "param useBillerScopedItemsForNewInvoices = (reviewedLayout == '${targetEnvironment}:${selectedLayout}' "
            "&& (selectedLayout == 'true' || selectedLayout == 'false')) "
            "? selectedLayout == 'true' : fail(", " ".join(params.split()))

    def test_template_projects_only_the_bound_option_and_reserves_its_name(self):
        template = (ROOT / "infra/main.bicep").read_text()
        self.assertIn("param useBillerScopedItemsForNewInvoices bool", template.splitlines())
        self.assertEqual(1, template.casefold().count("billingoptions__usebillerscopeditemsfornewinvoices"))
        self.assertIn("var scopedItemPilotSetting = 'BillingOptions__UseBillerScopedItemsForNewInvoices'", template)
        self.assertIn("var scopedItemPilotSettings = [ { name: scopedItemPilotSetting "
                      "value: useBillerScopedItemsForNewInvoices ? 'true' : 'false' } ]", " ".join(template.split()))
        self.assertIn("var deploymentSettings = concat(scopedItemPilotSettings,", template)
        self.assertIn("var normalizedDeploymentSettingNames = map(deploymentSettings,", template)
        self.assertIn("!contains(reservedDeploymentSettingNames,", template)
