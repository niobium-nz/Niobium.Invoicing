"""Invented supplied-data artifact closures. No actual GitHub access."""
from dataclasses import FrozenInstanceError, replace
from hashlib import sha256
from io import BytesIO
import json
import stat
import struct
from unittest.mock import patch
import unittest
from uuid import uuid4
import warnings
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile, ZipInfo
import xml.etree.ElementTree as ET

import identity_trigger_v2_artifact as artifact
from test_identity_trigger_v2 import v2

NAMES = ["Invented_first", "Invented_second"]
HEAD = "a" * 40
TRUSTED = "b" * 40


def manifest():
    return json.dumps({"schema": 2, "contract": v2.CONTRACT, "phases": {
        phase: {"assembly": assembly, "cases": NAMES}
        for phase, assembly in v2.ASSEMBLIES.items()},
        "retiredIdentityJourneys": {f"retired{i}": ["Invented_first"] for i in range(5)},
        "separateHandoff": "invented separate trigger not verified"}).encode()


def trx(phase, fail=False):
    tag = lambda name: v2.NS + name
    root = ET.Element(tag("TestRun"))
    results = ET.SubElement(root, tag("Results"))
    definitions = ET.SubElement(root, tag("TestDefinitions"))
    entries = ET.SubElement(root, tag("TestEntries"))
    summary = ET.SubElement(root, tag("ResultSummary"), outcome="Completed")
    ET.SubElement(summary, tag("Counters"), {k: "2" if k in {"total", "executed", "passed"} else "0" for k in v2.COUNTERS})
    assembly = v2.ASSEMBLIES[phase]
    for name in NAMES:
        tid, eid = str(uuid4()), str(uuid4())
        ET.SubElement(results, tag("UnitTestResult"), testId=tid, executionId=eid, testName=name, outcome="Failed" if fail else "Passed")
        definition = ET.SubElement(definitions, tag("UnitTest"), id=tid, name=name)
        ET.SubElement(definition, tag("Execution"), id=eid)
        ET.SubElement(definition, tag("TestMethod"), className=assembly + ".Invented", codeBase=assembly + ".dll", name=name)
        ET.SubElement(entries, tag("TestEntry"), testId=tid, executionId=eid)
    return ET.tostring(root)


def zip_rows(rows, compression=ZIP_DEFLATED):
    buffer = BytesIO()
    with warnings.catch_warnings():
        warnings.simplefilter("ignore", UserWarning)
        with ZipFile(buffer, "w", compression=compression) as archive:
            for name, data in rows:
                archive.writestr(name, data)
    return buffer.getvalue()


def rows(kind, fail=False):
    return [(name, trx(phase, fail)) for name, phase in artifact.MEMBERS[kind]]


def pin(kind, raw):
    return artifact.ArtifactPin(artifact.REPOSITORY, kind, 123, 2, HEAD,
                                TRUSTED if kind == "trusted" else None,
                                456, len(raw), sha256(raw).hexdigest())


class ArtifactClosureTests(unittest.TestCase):
    def verify(self, kind, raw, expected=None, observed=None, inventory=None, digest=None):
        expected = expected or pin(kind, raw)
        observed = observed or artifact.ObservedArtifact(expected, expected.name(), False)
        inventory = inventory or manifest()
        return artifact.verify_artifact(expected, observed, raw, inventory,
                                        digest or sha256(inventory).hexdigest())

    def test_all_exact_kinds_and_frozen_digest_only_result(self):
        for kind in artifact.MEMBERS:
            for compression in (ZIP_STORED, ZIP_DEFLATED):
                with self.subTest(kind=kind, compression=compression):
                    raw = zip_rows(rows(kind), compression)
                    receipt = self.verify(kind, raw)
                    self.assertEqual(receipt.kind, kind)
                    self.assertEqual(receipt.zip_digest, sha256(raw).hexdigest())
                    self.assertEqual([2] * len(artifact.MEMBERS[kind]), [m.cases for m in receipt.members])
                    with self.assertRaises(FrozenInstanceError):
                        receipt.kind = "invented"
                    self.assertNotIn("Invented_first", repr(receipt))

    def test_observed_pin_refuses_wrong_native_coordinates_or_name(self):
        raw = zip_rows(rows("trusted")); expected = pin("trusted", raw)
        for changes in ({"repository":"other/repo"}, {"run":124}, {"attempt":1},
                        {"head":"c"*40}, {"trusted":"d"*40}, {"artifact":457},
                        {"size":len(raw)+1}, {"digest":"f"*64}, {"kind":"candidate"}):
            other = replace(expected, **changes)
            observed = artifact.ObservedArtifact(other, expected.name(), False)
            with self.subTest(changes=changes), self.assertRaisesRegex(ValueError, artifact.REFUSAL):
                self.verify("trusted", raw, expected, observed)
        # bool compares equal to int in Python; both records independently
        # require genuine numeric coordinates even when equality would pass.
        first = replace(expected, attempt=1)
        malformed = artifact.ObservedArtifact(replace(first, attempt=True), first.name(), False)
        with self.assertRaises(ValueError):
            self.verify("trusted", raw, first, malformed)
        for observed in (artifact.ObservedArtifact(expected, "old-v1", False),
                         artifact.ObservedArtifact(expected, expected.name(), True)):
            with self.assertRaises(ValueError):
                self.verify("trusted", raw, expected, observed)
        with self.assertRaises(ValueError):
            self.verify("trusted", raw, expected, digest="f"*64)

    def test_repin_never_allows_missing_extra_alias_duplicate_symlink_or_failed_trx(self):
        correct = rows("candidate"); name, body = correct[0]
        symlink = ZipInfo(name); symlink.create_system = 3
        symlink.external_attr = (stat.S_IFLNK | 0o777) << 16
        cases = [[], correct+correct, correct+[("extra.txt", b"invented")],
                 [("../"+name, body)], [(name.upper(), body)], [(symlink, b"invented")],
                 rows("candidate", True)]
        for index, case in enumerate(cases):
            with self.subTest(case=index), self.assertRaisesRegex(ValueError, artifact.REFUSAL):
                self.verify("candidate", zip_rows(case))

    def test_oversized_central_directory_refused_before_zipfile_allocates(self):
        raw = zip_rows(rows("candidate"))
        end = len(raw) - 22
        signature, disk, directory_disk, entries_disk, entries, size, offset, comment = struct.unpack_from("<4s4H2IH", raw, end)
        central = raw[offset:end]
        oversized = central * 100
        # The declared EOCD count is still one. All byte and outer SHA pins
        # are recomputed, but impossible central size must refuse preparse.
        malformed = raw[:offset] + oversized + struct.pack("<4s4H2IH", signature, disk, directory_disk,
                    entries_disk, entries, len(oversized), offset, comment)
        with patch.object(artifact, "ZipFile", side_effect=AssertionError("late bound")):
            with self.assertRaisesRegex(ValueError, artifact.REFUSAL):
                self.verify("candidate", malformed)

    def test_repin_never_allows_prefix_trailer_comment_or_unknown_extra(self):
        raw = zip_rows(rows("candidate"))
        name, body = rows("candidate")[0]
        extra = ZipInfo(name); extra.extra = b"\xff\xff\x01\x00x"
        buffer = BytesIO()
        with ZipFile(buffer, "w") as archive:
            archive.comment = b"invented"
            archive.writestr(name, body)
        for candidate in (b"prefix"+raw, raw+b"trailer", buffer.getvalue(), zip_rows([(extra,body)])):
            with self.assertRaisesRegex(ValueError, artifact.REFUSAL):
                self.verify("candidate", candidate)


if __name__ == "__main__":
    unittest.main()
