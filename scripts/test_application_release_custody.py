"""Exercise the exact inert prepared/active v2 custody bytes, no live service."""
import hashlib
import importlib.util
import json
import sys
import unittest
from dataclasses import replace
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
import release_custody as custody
from test_release_custody import env,make_archive,immutable_metadata

staged=Path(__file__).resolve().parents[1]/".github/reviewed-pipelines/protected/scripts/release_custody.py"
if staged.is_file():
    spec=importlib.util.spec_from_file_location("application_v2_custody",staged)
    custody=importlib.util.module_from_spec(spec)
    sys.modules[spec.name]=custody
    spec.loader.exec_module(custody)


class ApplicationReleaseCustodyTests(unittest.TestCase):
    def setUp(self):
        proof=patch.object(custody,"read_worker_metadata",return_value=immutable_metadata(custody,"a"*40,"b"*40,"123","2"))
        proof.start()
        self.addCleanup(proof.stop)

    def test_manifest_and_receipt_preserve_exact_legacy_canonical_bytes(self):
        with TemporaryDirectory() as root:
            package=Path(root)/"package.zip";make_archive(package)
            current=custody.create_manifest(package,env(),2)
            self.assertEqual(current.schema,2)
            self.assertEqual(current,custody.PackageManifest.read(current.serialized()))
            previous=replace(current,schema=1,applicationContractSchema=None,applicationContractSha256=None)
            original={key:value for key,value in json.loads(current.serialized()).items()
                      if key not in {"applicationContractSchema","applicationContractSha256"}}
            original["schema"]=1
            expected=(json.dumps(original,sort_keys=True,separators=(",",":"))+"\n").encode()
            self.assertEqual(expected,previous.serialized())
            self.assertEqual(previous,custody.PackageManifest.read(expected))
            receipt=custody.sanitized_receipt(previous)
            self.assertEqual(receipt["schema"],1)
            self.assertNotIn("applicationContractSchema",receipt)
            self.assertNotIn("applicationContractSha256",receipt)
            self.assertEqual(hashlib.sha256(expected).hexdigest(),receipt["manifestSha256"])
            self.assertFalse(custody.compatible(previous,previous))
            self.assertFalse(custody.compatible(current,previous))

    def test_actual_descriptor_required_and_recomputed_independently(self):
        with TemporaryDirectory() as root:
            path=Path(root)/"package.zip";make_archive(path)
            current=custody.create_manifest(path,env(),2)
            current.verify_file(path)
            changed=replace(current,applicationContractSha256="f"*64)
            with self.assertRaisesRegex(custody.CustodyError,"application contract"):
                changed.verify_file(path)
            self.assertFalse(custody.compatible(current,changed))
            self.assertTrue(custody.compatible(current,replace(current,source="e"*40)))
            make_archive(path,include_application=False)
            with self.assertRaisesRegex(custody.CustodyError,"application contract descriptor"):
                custody.create_manifest(path,env(),2)

    def test_missing_duplicate_unknown_and_retroactive_evidence_refused(self):
        with TemporaryDirectory() as root:
            path=Path(root)/"package.zip";make_archive(path)
            saved=custody.create_manifest(path,env(),2)
            for kind in ("old-extra","unknown","missing","bool","duplicate"):
                data=json.loads(saved.serialized())
                if kind=="old-extra":data["schema"]=1
                elif kind=="unknown":data["applicationContractSchema"]=2
                elif kind=="missing":del data["applicationContractSha256"]
                elif kind=="bool":data["applicationContractSchema"]=True
                raw=saved.serialized().replace(b'"schema":2',b'"schema":2,"schema":2') if kind=="duplicate" else json.dumps(data).encode()
                with self.subTest(kind=kind),self.assertRaises(custody.CustodyError):
                    custody.PackageManifest.read(raw)
