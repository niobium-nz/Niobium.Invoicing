"""Fictional TEST storage access preparation; no actual Azure subprocess."""
from contextlib import redirect_stdout
import importlib.util
from io import StringIO
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec=importlib.util.spec_from_file_location("resources",Path(__file__).with_name("test-resources.py"))
resources=importlib.util.module_from_spec(spec)
spec.loader.exec_module(resources)
ENV=dict(AZURE_ENV_NAME="test",APP_SHORT_NAME="niobiuminvoicing",AZURE_RESOURCE_GROUP="rg-niobium-invoicing-test",
         GITHUB_ACTIONS="true",GITHUB_REPOSITORY="niobium-nz/Niobium.Invoicing",GITHUB_REF="refs/heads/main")

class RecoveryResourcesTests(unittest.TestCase):
    def test_only_exact_test_storage_key_is_requested_and_masked(self):
        with tempfile.TemporaryDirectory() as temp:
            target=Path(temp)/"env"
            out=StringIO()
            with patch.dict(os.environ,ENV|{"GITHUB_ENV":str(target)},clear=True),patch.object(resources.sys,"argv",["resources","recovery-admission"]),patch.object(resources,"azure",return_value="synthetic-test-storage-key") as azure,redirect_stdout(out):
                resources.main()
            azure.assert_called_once_with("storage","account","keys","list","--resource-group","rg-niobium-invoicing-test",
               "--account-name","niobiuminvoicingstdtest","--query","[0].value")
            self.assertEqual(target.read_text().splitlines(),["TEST_ENVIRONMENT=test","TEST_STORAGE_ACCOUNT=niobiuminvoicingstdtest","TEST_STORAGE_KEY=synthetic-test-storage-key"])
            self.assertEqual(out.getvalue().strip(),"::add-mask::synthetic-test-storage-key")

    def test_nonmain_other_account_group_or_repository_is_rejected_without_azure(self):
        for change in (dict(AZURE_ENV_NAME="prod"),dict(APP_SHORT_NAME="other"),dict(AZURE_RESOURCE_GROUP="other"),
                       dict(GITHUB_REF="refs/heads/feature"),dict(GITHUB_REPOSITORY="other/repo"),dict(GITHUB_ACTIONS="false")):
            with patch.dict(os.environ,ENV|change,clear=True),patch.object(resources.sys,"argv",["resources","recovery-admission"]),patch.object(resources,"azure") as azure:
                with self.assertRaises(ValueError): resources.main()
                azure.assert_not_called()
