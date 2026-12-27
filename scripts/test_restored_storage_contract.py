"""Exact inactive successor tests: no real packages, credentials or live calls."""
from dataclasses import replace
import importlib.util
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from test_release_custody import env, make_archive

ROOT = Path(__file__).resolve().parents[1]
stage = ROOT / ".github/reviewed-pipelines"

def selected(name, fallback):
    path = stage / name
    return path if path.is_file() else ROOT / fallback

def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module

custody = load("restored_storage_custody", selected("protected/scripts/release_custody.py", "scripts/release_custody.py"))
with patch.dict(sys.modules, {"release_custody": custody}):
    publisher = load("restored_storage_publisher", selected("deployment_identity.py", "scripts/deployment_identity.py"))

class RestoredStorageContractTests(unittest.TestCase):
    def metadata(self, contract, attempt="2"):
        return ("a"*40, "b"*40, "123", attempt, str(contract))

    def health(self, contract, **change):
        value={"status":"ready","commit":"a"*40,"releasePublisher":"b"*40,"releaseRun":"123","releaseAttempt":"2",
               "billeeWireVersion":2,"privatePersistenceVersion":1,"mcpOAuthChallengeVersion":1}
        if contract != 1:
            value["invoiceIdAdmissionContract"]=contract
        value.update(change)
        return publisher.PublicObservation(publisher.PublicResponseKind.HTTP,200,value)

    def test_artifact_contract_not_tier_or_runner_layout_selects_restored_placement(self):
        with TemporaryDirectory() as root:
            path=Path(root)/"package.zip"; make_archive(path)
            for tier in ("test","prod"):
                for storage in (1,2):
                    for obsolete_flag in ("false","true","unrecognized"):
                        with self.subTest(tier=tier,storage=storage,obsolete_flag=obsolete_flag), patch.object(
                            custody,"read_worker_metadata",return_value=self.metadata(storage)):
                            manifest=custody.create_manifest(path,env(tier,obsolete_flag),2)
                            self.assertEqual(storage,manifest.storageContract)
                            self.assertEqual("legacy-write" if storage==2 or tier=="prod" else "biller-scoped-write",manifest.itemLayout)
                            manifest.verify_file(path)
                            self.assertEqual(manifest,custody.PackageManifest.read(manifest.serialized()))

    def test_metadata_and_manifest_cannot_disagree(self):
        with TemporaryDirectory() as root:
            path=Path(root)/"package.zip"; make_archive(path)
            with patch.object(custody,"read_worker_metadata",return_value=self.metadata(2)):
                restored=custody.create_manifest(path,env(),2)
                self.assertEqual(2,restored.storageContract)
                for invalid in [replace(restored,storageContract=1,itemLayout="biller-scoped-write"),
                                replace(restored,itemLayout="biller-scoped-write"),replace(restored,storageContract=3)]:
                    with self.subTest(layout=invalid.itemLayout,storage=invalid.storageContract), self.assertRaises(custody.CustodyError):
                        invalid.verify_file(path)
            with patch.object(custody,"read_worker_metadata",return_value=self.metadata(2,"3")),self.assertRaisesRegex(
                custody.CustodyError,"assembly metadata differs"):
                custody.create_manifest(path,env(),2)
            with patch.object(custody,"read_worker_metadata",return_value=self.metadata(1)):
                old=custody.create_manifest(path,env(),2)
                self.assertFalse(custody.compatible(old,restored))
                self.assertFalse(custody.compatible(restored,old))
                self.assertTrue(custody.compatible(old,old))

    def test_running_storage_contract_refuses_upgrade_downgrade_and_bad_provenance_before_provision(self):
        from types import SimpleNamespace
        for current in (1,"2"):
            for target in (1,2):
                manifest=SimpleNamespace(storageContract=target,source="a"*40,publisher="b"*40,run=123,attempt=2)
                with self.subTest(current=current,target=target), patch.object(publisher,"strict_public_response",
                    return_value=self.health(current)):
                    if current==1 and target==1:
                        publisher.require_writer_compatibility("test",manifest)
                        publisher.verify_running_writer_contract("test",manifest)
                    else:
                        with self.assertRaises(SystemExit):
                            publisher.require_writer_compatibility("test",manifest)
                        with self.assertRaises(SystemExit):
                            publisher.verify_running_writer_contract("test",manifest)
        manifest=SimpleNamespace(storageContract=2,source="a"*40,publisher="b"*40,run=123,attempt=2)
        for malformed in (self.health("3"),self.health(None),self.health(2),self.health("2",releaseRun=""),
                          self.health("2",status="starting"),publisher.PublicObservation(publisher.PublicResponseKind.HTTP,503),publisher.PublicObservation(publisher.PublicResponseKind.HTTP,200,{})):
            with self.subTest(malformed=malformed),patch.object(publisher,"strict_public_response",return_value=malformed),self.assertRaises(SystemExit):
                publisher.require_writer_compatibility("test",manifest)
        with patch.object(publisher,"strict_public_response",return_value=self.health("2",commit="d"*40)),self.assertRaises(SystemExit):
            publisher.verify_running_writer_contract("test",manifest)

    def test_noncanonical_marker_alias_and_unknown_wire_refuse_historical_admission(self):
        from types import SimpleNamespace
        manifest=SimpleNamespace(storageContract=1,source="a"*40,publisher="b"*40,run=123,attempt=2)
        for field,value in (("InvoiceIdAdmissionContract","2"),("INVOICEIDADMISSIONCONTRACT",None),("ReleasePublisher","b"*40),
                            ("BilleeWireVersion",2),("billeeWireVersion","2"),("privatePersistenceVersion",True),("mcpOAuthChallengeVersion",2),("releaseAttempt","12345")):
            with self.subTest(field=field),patch.object(publisher,"strict_public_response",return_value=self.health(1,**{field:value})),self.assertRaises(SystemExit):
                publisher.require_writer_compatibility("test",manifest)

    def test_strict_observation_refuses_duplicate_marker_and_provenance(self):
        from unittest.mock import Mock
        from types import SimpleNamespace
        manifest=SimpleNamespace(storageContract=1,source="a"*40,publisher="b"*40,run=123,attempt=2)
        clean=json.dumps(self.health(1).body).encode()
        for suffix in (b',"invoiceIdAdmissionContract":"2","invoiceIdAdmissionContract":"2"}',b',"releasePublisher":"'+b'b'*40+b'"}',
                       b',"releaseAttempt":"2"}',b',"unknown":NaN}'):
            duplicate=clean[:-1]+suffix
            response=Mock();response.__enter__=Mock(return_value=response);response.__exit__=Mock(return_value=False)
            response.status=200;response.read.return_value=duplicate
            response.geturl.return_value="https://"+publisher.HOSTS["test"]+"/health"
            response.headers.get_content_type.return_value="application/json"
            opener=Mock();opener.open.return_value=response
            with patch.object(publisher.request,"build_opener",return_value=opener),self.assertRaises(SystemExit):
                publisher.require_writer_compatibility("test",manifest)
        expected=("historical-unmarked",manifest.source,manifest.publisher,"123","2")
        for field,value in (("releaseRun","124"),("releaseAttempt","3"),("releasePublisher","c"*40)):
            with patch.object(publisher,"strict_public_response",return_value=self.health(1,**{field:value})),self.assertRaisesRegex(SystemExit,"unchanged exact active writer provenance"):
                publisher.require_writer_compatibility("test",manifest,expected=expected)

    def test_legacy_mcp_fence_never_reopens_if_exact_storage_provenance_or_flag_drifted(self):
        from types import SimpleNamespace
        manifest=SimpleNamespace(environment="test",storageContract=1,itemLayout="biller-scoped-write",source="a"*40,publisher="b"*40,run=123,attempt=2)
        for value,health in (("false",self.health(1)),("true",self.health(1,releaseAttempt="3")),("true",self.health("2"))):
            with (patch.object(publisher,"deployment_target",return_value=("test","fixture")),
                  patch.object(publisher,"await_evidence"),patch.object(publisher,"read_existing_item_layout",return_value=value),
                  patch.object(publisher,"strict_public_response",return_value=health),patch.object(publisher,"app_settings_command") as command):
                with self.assertRaises(SystemExit):publisher.restore_fence({}, {}, manifest.source, manifest)
                command.assert_not_called()

    def test_old_configuration_check_is_not_new_compiled_writer_selection(self):
        from types import SimpleNamespace
        flag="BillingOptions__UseBillerScopedItemsForNewInvoices"
        for tier in ("test","prod"):
            value="true" if tier=="test" else "false"
            manifest=SimpleNamespace(environment=tier,storageContract=2,itemLayout="legacy-write")
            with patch.object(publisher,"app_settings_command",return_value=json.dumps([{"name":flag,"value":value}])) as call:
                publisher.verify_release_item_layout({},manifest)
                query=call.call_args.args
                self.assertIn("[].{name:name,value:(name=='"+flag+"' && value)}",query)
            for alias in (flag.upper(),flag.replace("__",":"),"KV_"+flag,flag):
                with patch.object(publisher,"app_settings_command",return_value=json.dumps(
                    [{"name":flag,"value":value},{"name":alias,"value":False}])),self.assertRaises(SystemExit):
                    publisher.verify_release_item_layout({},manifest)

if __name__ == "__main__":
    unittest.main()
