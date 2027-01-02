"""Invented receipt/shape tests; no deployed fixture or provider."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from uuid import uuid4
import xml.etree.ElementTree as ET

PATH = Path(__file__).with_name("verify-identity-trigger-v2.py")
spec = importlib.util.spec_from_file_location("trigger_v2", PATH)
v2 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(v2)
MANIFEST = PATH.parent / "fixtures" / "identity-trigger-v2-inventory.json"
NAMES = sorted(["Invented_first", "Invented_second (\"a\tb\nc\")"])
ASSEMBLY = v2.ASSEMBLIES["integration"]


def receipt():
    tag = lambda name: v2.NS + name
    r = ET.Element(tag("TestRun"))
    results = ET.SubElement(r, tag("Results"))
    definitions = ET.SubElement(r, tag("TestDefinitions"))
    entries = ET.SubElement(r, tag("TestEntries"))
    summary = ET.SubElement(r, tag("ResultSummary"), outcome="Completed")
    ET.SubElement(summary, tag("Counters"), {k: "2" if k in {"total", "executed", "passed"} else "0" for k in v2.COUNTERS})
    for name in NAMES:
        tid, eid = str(uuid4()), str(uuid4())
        ET.SubElement(results, tag("UnitTestResult"), testId=tid, executionId=eid, testName=name, outcome="Passed")
        d = ET.SubElement(definitions, tag("UnitTest"), id=tid, name=name)
        ET.SubElement(d, tag("Execution"), id=eid)
        ET.SubElement(d, tag("TestMethod"), className=ASSEMBLY + ".Invented", codeBase="/invented/" + ASSEMBLY + ".dll", name=name.split(" (", 1)[0])
        ET.SubElement(entries, tag("TestEntry"), testId=tid, executionId=eid)
    return r


class TriggerAcceptanceTests(unittest.TestCase):
    def check(self, node):
        return v2.verify_trx(ET.tostring(node, encoding="utf-8"), NAMES, ASSEMBLY)

    def test_exact_pinned_inventory_and_all_three_independent_phases(self):
        raw = MANIFEST.read_bytes()
        digest = hashlib.sha256(raw).hexdigest()
        inventory = v2.load_manifest(raw, digest)
        self.assertEqual({"deployment": 141, "integration": 591, "core": 439}, {k: len(x["cases"]) for k, x in inventory["phases"].items()})
        self.assertEqual(5, len(inventory["retiredIdentityJourneys"]))
        with self.assertRaises(ValueError):
            v2.load_manifest(raw, "f" * 64)
        for invalid in (raw.replace(b'"schema": 2', b'"schema": 1'), raw.replace(b'"schema": 2', b'"schema": 2, "schema": 2')):
            with self.assertRaises(ValueError):
                v2.load_manifest(invalid, hashlib.sha256(invalid).hexdigest())

    def test_exact_two_case_shape_and_pinned_whitespace_display_names(self):
        self.assertEqual(2, self.check(receipt()))

    def test_missing_duplicate_unknown_and_skipped_cases_refuse(self):
        for mode in ("missing", "duplicate", "unknown", "skip", "failure", "counter", "summary"):
            r = receipt(); rows = r.find(v2.NS + "Results")
            if mode == "missing": rows.remove(rows[0])
            elif mode == "duplicate": rows[1].set("testName", NAMES[0])
            elif mode == "unknown": rows[1].set("testName", "Invented_other")
            elif mode == "skip": rows[1].set("outcome", "NotExecuted")
            elif mode == "failure": rows[1].set("outcome", "Failed")
            elif mode == "counter": r.find(v2.NS + "ResultSummary").find(v2.NS + "Counters").set("passed", "1")
            else: r.find(v2.NS + "ResultSummary").set("outcome", "Failed")
            with self.subTest(mode=mode), self.assertRaises(ValueError): self.check(r)

    def test_nested_or_alias_receipt_structure_cannot_hide_extra_or_failed_cases(self):
        for mode in ("failed-nested", "duplicate-nested", "nested-group", "nested-counter", "alias"):
            r = receipt(); row = r.find(v2.NS + "Results")[0]
            if mode == "failed-nested":
                ET.SubElement(row, v2.NS + "UnitTestResult", outcome="Failed")
            elif mode == "duplicate-nested":
                ET.SubElement(row, v2.NS + "UnitTestResult", dict(row.attrib))
            elif mode == "nested-group":
                ET.SubElement(row, v2.NS + "Results")
            elif mode == "nested-counter":
                ET.SubElement(row, v2.NS + "Counters")
            else:
                ET.SubElement(row, "unitTestResult", outcome="Failed")
            with self.subTest(mode=mode), self.assertRaises(ValueError): self.check(r)
        # Existing MSTest Output is benign, opaque metadata; exact declared
        # test identities still have to match.
        r = receipt(); row = r.find(v2.NS + "Results")[0]
        output = ET.SubElement(row, v2.NS + "Output")
        ET.SubElement(output, v2.NS + "StdOut").text = "invented opaque fixture output"
        self.assertEqual(2, self.check(r))

    def test_execution_identity_and_project_mismatches_refuse(self):
        for mode in ("duplicate-id", "entry", "definition", "assembly", "class", "method"):
            r = receipt(); results = r.find(v2.NS + "Results"); defs = r.find(v2.NS + "TestDefinitions")
            method = defs[0].find(v2.NS + "TestMethod")
            if mode == "duplicate-id": results[1].set("testId", results[0].get("testId"))
            elif mode == "entry": r.find(v2.NS + "TestEntries")[0].set("executionId", str(uuid4()))
            elif mode == "definition": defs[0].set("name", NAMES[1])
            elif mode == "assembly": method.set("codeBase", "/invented/other.dll")
            elif mode == "class": method.set("className", "Invented.Foreign")
            else: method.set("name", "invented")
            with self.subTest(mode=mode), self.assertRaises(ValueError): self.check(r)

    def test_dtd_unicode_or_nonordinary_path_never_accepted(self):
        for raw in (b'<!DOCTYPE TestRun [<!ENTITY x "invented">]><TestRun/>', '<TestRun/>'.encode('utf-16'), b''):
            with self.assertRaises((ValueError, ET.ParseError, UnicodeError)):
                v2.verify_trx(raw, NAMES, ASSEMBLY)
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); ordinary = root / "receipt"; ordinary.write_bytes(b'invented')
            self.assertEqual(b'invented', v2.read_regular(ordinary, 100))
            alias = root / "alias"; alias.symlink_to(ordinary)
            with self.assertRaises(ValueError): v2.read_regular(alias, 100)
            with self.assertRaises(ValueError): v2.read_regular(ordinary, 1)

if __name__ == "__main__":
    unittest.main()
