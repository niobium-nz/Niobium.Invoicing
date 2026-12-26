"""Synthetic-only tests for the future fixed deployed-suite receipt."""
from dataclasses import replace
import json
import unittest
from unittest.mock import patch
from uuid import UUID
import xml.etree.ElementTree as ET

import summarize_deployed_acceptance as receipt

N = receipt.NS
SECRET_TEXT = "FICTIONAL-RESULT-OUTPUT-DO-NOT-PROJECT"
SOURCE = "a" * 40
PUBLISHER = "b" * 40
REQUIRED = tuple(receipt.METHODS)
OTHER = ("Fictional.Suite", "FictionalExtra")


def guid(number):
    return str(UUID(int=number))


def fixture(methods=REQUIRED + (OTHER,)):
    root = ET.Element(N + "TestRun", {"name": SECRET_TEXT, "id": guid(8000)})
    ET.SubElement(root, N + "Times",
                  {name: "2030-01-01T00:00:00.0000000Z"
                   for name in ("creation", "queuing", "start", "finish")})
    settings = ET.SubElement(root, N + "TestSettings", {"name": "default", "id": guid(9000)})
    ET.SubElement(settings, N + "Deployment", {"runDeploymentRoot": SECRET_TEXT})
    lists = ET.SubElement(root, N + "TestLists")
    for list_id, name in receipt.TEST_LISTS.items():
        ET.SubElement(lists, N + "TestList", {"id": str(list_id), "name": name})
    entries = ET.SubElement(root, N + "TestEntries")
    definitions = ET.SubElement(root, N + "TestDefinitions")
    results = ET.SubElement(root, N + "Results")
    summary = ET.SubElement(root, N + "ResultSummary", {"outcome": "Completed"})
    ET.SubElement(summary, N + "Counters",
                  {"total": str(len(methods)), "executed": str(len(methods)), "passed": str(len(methods))}
                  | {name: "0" for name in receipt.COUNTERS})
    for position, (class_name, method) in enumerate(methods, 1):
        test, execution = guid(position), guid(1000 + position)
        definition = ET.SubElement(definitions, N + "UnitTest",
                                   {"id": test, "name": SECRET_TEXT, "storage": SECRET_TEXT})
        ET.SubElement(definition, N + "Execution", {"id": execution})
        ET.SubElement(definition, N + "TestMethod", {"className": class_name, "name": method,
                                                       "codeBase": SECRET_TEXT,
                                                       "adapterTypeName": SECRET_TEXT})
        association = {"testId": test, "executionId": execution,
                       "testListId": str(receipt.UNCATEGORIZED)}
        ET.SubElement(entries, N + "TestEntry", association)
        row = ET.SubElement(results, N + "UnitTestResult", association | {
            "testName": SECRET_TEXT, "outcome": "Passed",
            "testType": str(receipt.UNIT_TEST_TYPE), "relativeResultsDirectory": execution,
            "computerName": SECRET_TEXT, "duration": "00:00:00.0000001",
            "startTime": "2030-01-01T00:00:00.0000000Z",
            "endTime": "2030-01-01T00:00:00.0000001Z",
        })
        ET.SubElement(ET.SubElement(row, N + "Output"), N + "StdOut").text = SECRET_TEXT
    ET.SubElement(ET.SubElement(summary, N + "Output"), N + "StdOut").text = SECRET_TEXT
    return root


def raw(root):
    return ET.tostring(root, encoding="utf-8", xml_declaration=True)


def coords(count=4, suite="candidate"):
    return receipt.Coordinates(SOURCE, SOURCE if suite == "candidate" else PUBLISHER,
                               PUBLISHER, 12345, 1, suite, count)


class AcceptanceReceiptTests(unittest.TestCase):
    def assert_refusal(self, document, expected=None, observed=None, message=None):
        expected = expected or coords()
        observed = observed or expected
        with self.assertRaises(receipt.ReceiptError) as info:
            receipt.summarize(document if isinstance(document, bytes) else raw(document),
                              expected, observed)
        self.assertNotIn(SECRET_TEXT, str(info.exception))
        if message is not None:
            self.assertEqual(message, str(info.exception))

    def test_valid_candidate_output_contains_only_fixed_labels_and_bindings(self):
        summary = receipt.summarize(raw(fixture()), coords(), coords())
        self.assertEqual({
            "schema": 1, "profile": "deployed-owned-acceptance-v1",
            "source": SOURCE, "testSource": SOURCE, "publisher": PUBLISHER,
            "run": 12345, "attempt": 1, "suite": "candidate",
            "total": 4, "passed": 4,
            "required": {"operations-owned-directory": 1, "ordinary-first-scoped-write": 1,
                         "scoped-owned-lifecycle": 1},
        }, summary)
        rendered = json.dumps(summary)
        for hidden in (SECRET_TEXT, guid(1), guid(1001), guid(8000), guid(9000),
                       str(receipt.UNCATEGORIZED), str(receipt.UNIT_TEST_TYPE),
                       "2030-01-01", "00:00:00.0000001", receipt.CLASS, REQUIRED[0][1]):
            self.assertNotIn(hidden, rendered)

    def test_valid_pinned_main_distinguishes_test_source_from_running_release(self):
        expected = coords(suite="pinned-main")
        summary = receipt.summarize(raw(fixture()), expected, expected)
        self.assertEqual("pinned-main", summary["suite"])
        self.assertEqual(SOURCE, summary["source"])
        self.assertEqual(PUBLISHER, summary["testSource"])

    def test_any_coordinate_drift_refuses_before_parsing(self):
        expected = coords()
        for observed in (replace(expected, run=12346), replace(expected, attempt=2),
                         replace(expected, source="c"*40, test_source="c"*40),
                         replace(expected, publisher="c"*40), coords(5),
                         coords(suite="pinned-main")):
            with self.subTest(observed=observed):
                self.assert_refusal(b"not even XML", expected, observed, "release coordinates differ")

    def test_invalid_coordinates_refused(self):
        expected = coords()
        for bad in (replace(expected, source="invalid"), replace(expected, run=True),
                    replace(expected, attempt=0), replace(expected, expected_total=5001),
                    replace(expected, expected_total=2), replace(expected, suite="other"),
                    replace(expected, test_source=PUBLISHER)):
            with self.subTest(bad=bad):
                self.assert_refusal(raw(fixture()), bad, bad, "invalid release coordinates")

    def test_strict_primitive_coordinates_and_safe_numeric_bound(self):
        class DerivedString(str):
            pass
        current = coords()
        for bad in (replace(current, source=DerivedString(SOURCE), test_source=DerivedString(SOURCE)),
                    replace(current, suite=DerivedString("candidate")),
                    replace(current, publisher=DerivedString(PUBLISHER)),
                    replace(current, run=2**53), replace(current, attempt=10000)):
            self.assert_refusal(raw(fixture()), bad, bad, "invalid release coordinates")
        accepted = replace(current, run=2**53-1, attempt=9999)
        self.assertEqual(2**53-1, receipt.summarize(raw(fixture()), accepted, accepted)["run"])

    def test_missing_required_definition_and_duplicate_invocation_fail(self):
        for methods in (REQUIRED[1:] + (OTHER, ("Fictional.Suite", "Other")),
                        REQUIRED[:2] + (REQUIRED[0], OTHER)):
            self.assert_refusal(fixture(methods), message="required test missing or duplicated")

    def test_result_display_name_is_never_used_to_credit_required_method(self):
        root = fixture(REQUIRED[1:] + (OTHER, ("Fictional.Suite", "Other")))
        row = root.find(N + "Results")[2]
        row.set("testName", REQUIRED[0][1])
        self.assert_refusal(root, message="required test missing or duplicated")

    def test_result_failure_or_skip_even_if_summary_claims_pass(self):
        for result in ("Failed", "NotExecuted", "Skipped", "Inconclusive", "passed"):
            root = fixture()
            root.find(N + "Results")[0].set("outcome", result)
            self.assert_refusal(root, message="unsuccessful test result")

    def test_missing_extra_failed_or_malformed_counters_refused(self):
        for field, value in (("total", "3"), ("executed", "3"), ("passed", "3"),
                             ("failed", "1"), ("notExecuted", "1"), ("error", "1"),
                             ("passed", "04"), ("total", "+4"), ("extra", "0")):
            root = fixture()
            root.find(N + "ResultSummary").find(N + "Counters").set(field, value)
            self.assert_refusal(root)
        root = fixture()
        del root.find(N + "ResultSummary").find(N + "Counters").attrib["notExecuted"]
        self.assert_refusal(root, message="unexpected result counter fields")

    def test_wrong_summary_outcome_refuses(self):
        for outcome in ("Failed", "Passed", "CompletedWithWarning"):
            root = fixture()
            root.find(N + "ResultSummary").set("outcome", outcome)
            self.assert_refusal(root, message="unsuccessful result summary")

    def test_exact_result_definition_execution_mapping(self):
        for key, value in (("testId", guid(99)), ("testId", guid(2)),
                           ("executionId", guid(1002)), ("executionId", guid(99))):
            root = fixture()
            root.find(N + "Results")[0].set(key, value)
            self.assert_refusal(root, message="missing, duplicate or mismatched test result")

    def test_duplicate_test_definition_and_invalid_id_fail(self):
        root = fixture()
        root.find(N + "TestDefinitions")[0].set("id", guid(2))
        self.assert_refusal(root, message="duplicate test definition")
        root = fixture()
        root.find(N + "TestDefinitions")[0].find(N + "Execution").set("id", guid(1002))
        self.assert_refusal(root, message="duplicate test definition")
        root = fixture()
        root.find(N + "Results")[0].set("testId", SECRET_TEXT)
        self.assert_refusal(root, message="invalid result identifier")

    def test_unknown_result_children_and_nested_result_fail(self):
        for mode in ("unknown", "nested", "missing"):
            root = fixture()
            results = root.find(N + "Results")
            if mode == "unknown":
                results[0].tag = N + "OtherTestResult"
            elif mode == "nested":
                ET.SubElement(results[0], N + "UnitTestResult")
            else:
                results.remove(results[0])
            self.assert_refusal(root, message="unexpected result invocation structure")

    def test_duplicate_section_and_foreign_namespace_refused(self):
        root = fixture()
        ET.SubElement(root, N + "Results")
        self.assert_refusal(root, message="unexpected result document structure")
        root = fixture()
        ET.SubElement(root, "{urn:fictional}Results")
        self.assert_refusal(root, message="unexpected result document structure")

    def test_unknown_or_foreign_nested_semantic_structures_refused(self):
        for placement, tag in (
            ("root", N + "OtherSection"),
            ("root", "{urn:fictional}UnitTestResult"),
            ("row", "{urn:fictional}UnitTestResult"),
            ("definition", N + "UnitTest"),
            ("definition", "{urn:fictional}TestMethod"),
            ("summary", "{urn:fictional}Counters"),
            ("execution", N + "UnitTest"),
            ("counter", N + "ResultSummary"),
            ("method", N + "TestDefinitions"),
            ("output", N + "OtherOutput"),
            ("stdout", "{urn:fictional}UnitTestResult"),
        ):
            root = fixture()
            definition = root.find(N + "TestDefinitions")[0]
            row = root.find(N + "Results")[0]
            summary = root.find(N + "ResultSummary")
            output = row.find(N + "Output")
            parent = {
                "root": root, "row": row, "definition": definition,
                "summary": summary, "execution": definition.find(N + "Execution"),
                "counter": summary.find(N + "Counters"), "method": definition.find(N + "TestMethod"),
                "output": output, "stdout": output.find(N + "StdOut"),
            }[placement]
            with self.subTest(placement=placement, tag=tag):
                ET.SubElement(parent, tag)
                self.assert_refusal(root, message="unexpected result document structure")

    def test_duplicate_output_and_nonsemantic_output_text_only(self):
        root = fixture()
        row = root.find(N + "Results")[0]
        ET.SubElement(row, N + "Output")
        self.assert_refusal(root, message="unexpected result document structure")
        root = fixture()
        row = root.find(N + "Results")[0]
        ET.SubElement(row.find(N + "Output"), N + "StdErr").text = SECRET_TEXT
        result = receipt.summarize(raw(root), coords(), coords())
        self.assertNotIn(SECRET_TEXT, json.dumps(result))
        row.text = SECRET_TEXT
        self.assert_refusal(root, message="unexpected result document structure")

    def test_malformed_document_and_non_utf8_grammar_fail_fixed(self):
        for xml in (b"not XML " + SECRET_TEXT.encode(),
                    b'<!DOCTYPE TestRun [<!ENTITY example "fictional">]><TestRun/>',
                    b'<?xml version="1.0" encoding="ISO-8859-1"?><TestRun/>',
                    b"\xff", b"\x00<xml/>"):
            self.assert_refusal(xml)

    def test_size_depth_and_node_bounds_fail(self):
        with patch.object(receipt, "MAX_BYTES", 10):
            self.assert_refusal(raw(fixture()), message="invalid result document size")
        with patch.object(receipt, "MAX_DEPTH", 2):
            self.assert_refusal(raw(fixture()), message="result document structure exceeds limit")
        with patch.object(receipt, "MAX_NODES", 10):
            self.assert_refusal(raw(fixture()), message="result document structure exceeds limit")

    def test_required_actual_count_not_claimed_by_matching_subset(self):
        root = fixture(REQUIRED)
        self.assert_refusal(root, message="incomplete or unsuccessful result summary")

    def test_corroborated_flat_grammar_without_output_and_case_normalized_guids(self):
        root = fixture()
        summary = root.find(N + "ResultSummary")
        summary.remove(summary.find(N + "Output"))
        for row in root.find(N + "Results"):
            row.remove(row.find(N + "Output"))
            row.set("testListId", row.get("testListId").upper())
            row.set("testType", row.get("testType").upper())
            row.set("relativeResultsDirectory", row.get("relativeResultsDirectory").upper())
        for node in root.find(N + "TestLists"):
            node.set("id", node.get("id").upper())
        for node in root.find(N + "TestEntries"):
            node.set("testListId", node.get("testListId").upper())
        # Row/entry/definition ordering is not identity or provenance.
        entries = root.find(N + "TestEntries")
        entries[:] = reversed(list(entries))
        self.assertEqual(4, receipt.summarize(raw(root), coords(), coords())["passed"])

    def test_all_four_metadata_blocks_are_required_exactly_once(self):
        for name in ("Times", "TestSettings", "TestLists", "TestEntries"):
            for variant in ("missing", "duplicate", "foreign"):
                with self.subTest(name=name, variant=variant):
                    root = fixture()
                    node = root.find(N + name)
                    if variant == "missing":
                        root.remove(node)
                    elif variant == "duplicate":
                        ET.SubElement(root, N + name)
                    else:
                        node.tag = "{urn:fictional}" + name
                    self.assert_refusal(root, message="unexpected result document structure")

    def test_nested_unknown_and_foreign_metadata_refused(self):
        for path in ("Times", "TestSettings", "TestSettings/Deployment",
                     "TestLists", "TestLists/TestList", "TestEntries",
                     "TestEntries/TestEntry"):
            for tag in (N + "Unknown", "{urn:fictional}TestEntry", N + "UnitTestResult"):
                root = fixture()
                node = root.find("/".join(N + part for part in path.split("/")))
                ET.SubElement(node, tag)
                self.assert_refusal(root)

    def test_metadata_non_whitespace_text_and_tails_refused(self):
        for path in ("Times", "TestSettings", "TestSettings/Deployment",
                     "TestLists", "TestLists/TestList", "TestEntries",
                     "TestEntries/TestEntry"):
            for field in ("text", "tail"):
                root = fixture()
                node = root.find("/".join(N + part for part in path.split("/")))
                setattr(node, field, SECRET_TEXT)
                self.assert_refusal(root, message="unexpected result document structure")

    def test_metadata_attribute_sets_reject_missing_and_foreign_values(self):
        for path, attribute in (("Times", "creation"), ("TestSettings", "name"),
                                ("TestSettings/Deployment", "runDeploymentRoot"),
                                ("TestLists", None), ("TestLists/TestList", "name"),
                                ("TestEntries", None), ("TestEntries/TestEntry", "testId")):
            for mode in ("extra", "foreign", "missing"):
                if mode == "missing" and attribute is None:
                    continue
                root = fixture()
                node = root.find("/".join(N + part for part in path.split("/")))
                if mode == "missing":
                    del node.attrib[attribute]
                else:
                    node.set(("{urn:fictional}" if mode == "foreign" else "") + "unknown", SECRET_TEXT)
                self.assert_refusal(root, message="unexpected result document structure")

    def test_metadata_text_bound_and_fixed_default_setting(self):
        for path, attr, value in (
            ("Times", "start", ""), ("Times", "finish", SECRET_TEXT * 10),
            ("Times", "creation", "line\nfeed"),
            ("TestSettings", "name", "other"),
            ("TestSettings/Deployment", "runDeploymentRoot", ""),
            ("TestSettings/Deployment", "runDeploymentRoot", SECRET_TEXT * 100),
        ):
            root = fixture()
            root.find("/".join(N + part for part in path.split("/"))).set(attr, value)
            self.assert_refusal(root, message="unexpected result document structure")
        for value in (SECRET_TEXT, guid(0)):
            root = fixture()
            root.find(N + "TestSettings").set("id", value)
            self.assert_refusal(root, message="invalid result identifier")

    def test_fixed_two_known_lists_and_unique_normalized_ids(self):
        for mode in ("missing", "extra", "duplicate", "wrong_label", "unknown_id",
                     "malformed_id", "zero_id", "incorrect_tag"):
            root = fixture()
            lists = root.find(N + "TestLists")
            if mode == "missing":
                lists.remove(lists[0])
            elif mode == "extra":
                ET.SubElement(lists, N + "TestList", dict(lists[0].attrib))
            elif mode == "duplicate":
                lists[1].attrib = dict(lists[0].attrib)
                lists[1].set("id", lists[0].get("id").upper())
            elif mode == "wrong_label":
                lists[0].set("name", lists[1].get("name"))
            elif mode in ("unknown_id", "malformed_id", "zero_id"):
                lists[0].set("id", {"unknown_id": guid(99), "malformed_id": SECRET_TEXT,
                                    "zero_id": guid(0)}[mode])
            else:
                lists[0].tag = N + "Unknown"
            self.assert_refusal(root, message=(
                "invalid result identifier" if mode in ("malformed_id", "zero_id")
                else "unexpected result document structure"))

    def test_entry_count_and_type_are_exact(self):
        for mode in ("missing", "extra", "unknown", "foreign"):
            root = fixture()
            entries = root.find(N + "TestEntries")
            if mode == "missing":
                entries.remove(entries[0])
            elif mode == "extra":
                ET.SubElement(entries, N + "TestEntry", dict(entries[0].attrib))
            else:
                entries[0].tag = N + "Other" if mode == "unknown" else "{urn:fictional}TestEntry"
            self.assert_refusal(root, message="unexpected result document structure")

    def test_entry_ids_match_each_result_and_definition_and_fixed_list(self):
        other_list = next(value for value in receipt.TEST_LISTS if value != receipt.UNCATEGORIZED)
        for attr, value in (("testId", guid(99)), ("testId", guid(2)),
                            ("executionId", guid(1002)), ("executionId", guid(999)),
                            ("testListId", str(other_list)), ("testListId", guid(99))):
            root = fixture()
            root.find(N + "TestEntries")[0].set(attr, value)
            self.assert_refusal(root, message="missing, duplicate or mismatched test entry")
        root = fixture()
        entries = root.find(N + "TestEntries")
        entries[0].attrib = dict(entries[1].attrib)
        self.assert_refusal(root, message="missing, duplicate or mismatched test entry")

    def test_entry_guid_and_result_list_id_validation(self):
        for attr in ("testId", "executionId", "testListId"):
            for bad in (guid(0), SECRET_TEXT):
                root = fixture()
                root.find(N + "TestEntries")[0].set(attr, bad)
                self.assert_refusal(root, message="invalid result identifier")
        for value in (None, SECRET_TEXT, guid(0)):
            root = fixture()
            row = root.find(N + "Results")[0]
            if value is None:
                del row.attrib["testListId"]
            else:
                row.set("testListId", value)
            self.assert_refusal(root, message=(
                "unexpected result document structure" if value is None else "invalid result identifier"))
        for value in receipt.TEST_LISTS:
            if value != receipt.UNCATEGORIZED:
                root = fixture()
                root.find(N + "Results")[0].set("testListId", str(value))
                self.assert_refusal(root, message="missing, duplicate or mismatched test result")

    def test_full_profile_rejects_unknown_foreign_and_unsupported_attributes(self):
        # Exact emitted attributes at every previously accepted element, not
        # just the four new blocks. A future semantic extension fails closed.
        for path in ("", "TestDefinitions", "Results", "ResultSummary",
                     "ResultSummary/Counters", "ResultSummary/Output",
                     "ResultSummary/Output/StdOut", "TestDefinitions/UnitTest",
                     "TestDefinitions/UnitTest/Execution", "TestDefinitions/UnitTest/TestMethod",
                     "Results/UnitTestResult", "Results/UnitTestResult/Output",
                     "Results/UnitTestResult/Output/StdOut"):
            for attr in ("unknown", "{urn:fictional}unknown", "parentExecutionId", "priority"):
                with self.subTest(path=path, attr=attr):
                    root = fixture()
                    node = root if not path else root.find("/".join(N + p for p in path.split("/")))
                    node.set(attr, SECRET_TEXT)
                    self.assert_refusal(root)

    def test_full_profile_requires_every_defined_attribute(self):
        for path in ("", "ResultSummary", "TestDefinitions/UnitTest",
                     "TestDefinitions/UnitTest/Execution", "TestDefinitions/UnitTest/TestMethod",
                     "Results/UnitTestResult", "ResultSummary/Counters"):
            original = fixture()
            attrs = tuple((original if not path else
                           original.find("/".join(N + p for p in path.split("/")))).attrib)
            for attr in attrs:
                root = fixture()
                node = root if not path else root.find("/".join(N + p for p in path.split("/")))
                del node.attrib[attr]
                self.assert_refusal(root)

    def test_root_id_is_guid_not_provenance_and_rejects_invalid_values(self):
        for value in (SECRET_TEXT, guid(0)):
            root = fixture()
            root.set("id", value)
            self.assert_refusal(root, message="invalid result identifier")
        root = fixture()
        root.set("id", guid(8111))
        self.assertEqual(4, receipt.summarize(raw(root), coords(), coords())["passed"])

    def test_fixed_unit_test_type_and_relative_execution_directory(self):
        for attr, invalid in (("testType", guid(1)), ("relativeResultsDirectory", guid(1002))):
            root = fixture()
            root.find(N + "Results")[0].set(attr, invalid)
            self.assert_refusal(root, message="missing, duplicate or mismatched test result")
        for attr in ("testType", "relativeResultsDirectory"):
            for value in (SECRET_TEXT, guid(0)):
                root = fixture()
                root.find(N + "Results")[0].set(attr, value)
                self.assert_refusal(root, message="invalid result identifier")

    def test_all_opaque_profile_values_are_bounded_and_never_interpreted(self):
        for path, attr, max_len in (
            ("", "name", 2048), ("TestDefinitions/UnitTest", "name", 2048),
            ("TestDefinitions/UnitTest", "storage", 4096),
            ("TestDefinitions/UnitTest/TestMethod", "codeBase", 4096),
            ("TestDefinitions/UnitTest/TestMethod", "adapterTypeName", 512),
            ("Results/UnitTestResult", "testName", 2048),
            ("Results/UnitTestResult", "computerName", 512),
            ("Results/UnitTestResult", "duration", 128),
            ("Results/UnitTestResult", "startTime", 128),
            ("Results/UnitTestResult", "endTime", 128),
        ):
            for value in ("", "line\nfeed", "x" * (max_len + 1)):
                root = fixture()
                node = root if not path else root.find("/".join(N + p for p in path.split("/")))
                node.set(attr, value)
                self.assert_refusal(root, message="unexpected result document structure")

    def test_oversized_method_names_refuse_without_echo(self):
        root = fixture()
        root.find(N + "TestDefinitions")[0].find(N + "TestMethod").set("name", SECRET_TEXT * 100)
        self.assert_refusal(root, message="invalid test definition")


if __name__ == "__main__":
    unittest.main()
