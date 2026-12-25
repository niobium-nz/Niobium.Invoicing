import importlib.util
import json
from dataclasses import replace
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch
from zipfile import ZipFile
import unittest

import release_custody as custody
from test_release_custody import env, make_archive

spec=importlib.util.spec_from_file_location("rollback_release",Path(__file__).with_name("rollback-release.py"))
module=importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
# Stage one tests load the exact inactive reviewed replacement, while the
# actual active predecessor remains untouched until controlled activation.
staged=Path(__file__).resolve().parents[1]/".github/reviewed-pipelines/deployment_identity.py"
if staged.is_file():
    source=importlib.util.spec_from_file_location("staged_delivery",staged)
    module.delivery=importlib.util.module_from_spec(source)
    source.loader.exec_module(module.delivery)


def receipt(root,manifest,name):
    path=Path(root)/name
    with ZipFile(path,"w") as archive:
        archive.writestr("release-package-receipt.json",json.dumps(custody.sanitized_receipt(manifest)))
    selected={"tier":manifest.environment,"source":manifest.source,"publisher":manifest.publisher,
              "run":manifest.run,"attempt":manifest.attempt,"artifact":999,"digest":custody.sha_file(path)}
    return path,selected


def fixture(root,action="check",other=None):
    package=Path(root)/"package.zip"
    make_archive(package)
    current=custody.create_manifest(package,env(),2)
    target=replace(current,source="c"*40,run=124)
    if other:
        target=other(target)
    current_path,current_receipt=receipt(root,current,"current.zip")
    target_path,target_receipt=receipt(root,target,"target.zip")
    selection={"tier":"test","action":action,"current":current_receipt,"target":target_receipt}
    settings=env() | {"ROLLBACK_SELECTION":json.dumps(selection),"RUNNER_TEMP":str(root),
                      "GITHUB_ACTIONS":"true","GITHUB_REF":"refs/heads/main"}
    report=Path(root)/"report.json"
    return current,target,current_path,target_path,settings,report


class RollbackContractTests(unittest.TestCase):
    def test_receipt_is_bound_to_exact_GitHub_archive_and_selected_release(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            chosen=module.selection(settings)
            self.assertEqual(custody.sanitized_receipt(target),module.read_receipt(q,chosen["target"]))
            with self.assertRaises(custody.CustodyError):
                module.read_receipt(q,chosen["target"] | {"digest":"1"*64})
            with self.assertRaises(custody.CustodyError):
                module.read_receipt(q,chosen["target"] | {"publisher":"e"*40})
            with self.assertRaises(custody.CustodyError):
                module.selection(settings | {"GITHUB_REF":"refs/heads/feature"})

    def test_private_manifest_must_match_every_digest_receipt_coordinate(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            private=Mock()
            private.load_manifest.return_value=target
            data=module.read_receipt(q,module.selection(settings)["target"])
            self.assertEqual(target,module.manifest_from(private,data))
            private.load_manifest.return_value=replace(target,source="d"*40)
            with self.assertRaises(custody.CustodyError):
                module.manifest_from(private,data)

    def test_check_verifies_both_compatible_packages_and_does_not_deploy(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root)
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",return_value={"same":"setting"}), \
                 patch.object(module.delivery,"observed_package_identity",return_value=module.identity(current),create=True), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(0,module.main(settings,p,q,report,False))
                deploy.assert_not_called()
                self.assertEqual(2,private.restore_bytes.call_count)
            evidence=json.loads(report.read_text())
            self.assertEqual("compatible_verified_check",evidence["status"])
            self.assertTrue(evidence["packageBytesVerified"])
            self.assertEqual(target.sha256,evidence["packageSha256"])

    def test_incompatible_release_refuses_before_package_or_deployment(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback",lambda x:replace(x,wire=1))
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(1,module.main(settings,p,q,report,False))
                private.restore_bytes.assert_not_called()
                deploy.assert_not_called()
            self.assertIn("incompatible",json.loads(report.read_text())["reason"])

    def test_restore_uses_exact_private_package_and_same_configuration_readback(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback")
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",return_value={"same":"value"}) as configuration, \
                 patch.object(module.delivery,"observed_package_identity",return_value=module.identity(current),create=True), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(0,module.main(settings,p,q,report,False))
                deploy.assert_called_once()
                self.assertEqual(target,deploy.call_args.args[3])
                self.assertEqual((settings,target,target),configuration.call_args.args)
            evidence=json.loads(report.read_text())
            self.assertEqual("package_deployed",evidence["status"])
            self.assertTrue(evidence["verifiedHealth"])
            self.assertEqual("required",evidence["acceptance"])

    def test_changed_configuration_after_restore_is_not_reported_as_success(self):
        with TemporaryDirectory() as root:
            current,target,p,q,settings,report=fixture(root,"rollback")
            private=Mock()
            private.load_manifest.side_effect=[current,target]
            with patch.object(module.custody,"AzureCustody",return_value=private), \
                 patch.object(module,"compatible_configuration",side_effect=[{"same":"old"},{"same":"new"}]), \
                 patch.object(module.delivery,"observed_package_identity",return_value=module.identity(current),create=True), \
                 patch.object(module,"deploy_exact") as deploy,patch("builtins.print"):
                self.assertEqual(1,module.main(settings,p,q,report,False))
                deploy.assert_called_once()
            self.assertIn("changed",json.loads(report.read_text())["reason"])

if __name__=="__main__":
    unittest.main()
