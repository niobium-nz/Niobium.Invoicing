"""No Azure credentials or actual invoice data: validate exact synthetic ZIPs."""
import hashlib
import importlib.util
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from zipfile import ZipFile

spec=importlib.util.spec_from_file_location("capture",Path(__file__).with_name("read-recovery-capture.py"))
module=importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
VALUE=dict(cutoffUtc="2025-01-01T00:00:00Z",commit="a"*40,handoffDigest="B"*64,invoice=123)
NAME="test-invoice-retained-capture.json"

class CaptureReceiptTests(unittest.TestCase):
    def archive(self,root,entries,run="234-1",wrong_digest=False):
        path=Path(root)/"receipt.zip"
        with ZipFile(path,"w") as archive:
            for name,value in entries: archive.writestr(name,value)
        digest=hashlib.sha256(path.read_bytes()).hexdigest()
        return module.parse(path,"f"*64 if wrong_digest else digest,run)

    def test_exact_receipt(self):
        with TemporaryDirectory() as temp:
            value=self.archive(temp,[(NAME,json.dumps(VALUE))])
            self.assertEqual(value["run"],"234-1")
            self.assertEqual(value["commit"],"a"*40)
            self.assertEqual(value["invoice"],"123")

    def test_digest_archive_shape_and_owner_coordinates(self):
        with TemporaryDirectory() as temp:
            for opts in (dict(wrong_digest=True),dict(run="234-0"),dict(run="234-1/other")):
                with self.assertRaises(ValueError): self.archive(temp,[(NAME,json.dumps(VALUE))],**opts)
            for entries in ([(NAME,json.dumps(VALUE)),("extra","x")],[("../"+NAME,json.dumps(VALUE))],
                            [(NAME,'{"invoice":1,"invoice":2}')],[(NAME,"X"*8193)]):
                with self.assertRaises(ValueError): self.archive(temp,entries)

    def test_malformed_data_and_wrong_cutoff(self):
        with TemporaryDirectory() as temp:
            for changes in (dict(invoice=-1),dict(invoice=True),dict(commit="bad"),dict(handoffDigest="bad"),
                            dict(cutoffUtc="2099-01-01T00:00:00Z"),dict(cutoffUtc="2025-01-01T00:00:00"),
                            dict(cutoffUtc=123),dict(raw="unexpected")):
                with self.assertRaises(ValueError): self.archive(temp,[(NAME,json.dumps(VALUE|changes))])
