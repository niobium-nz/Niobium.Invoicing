"""Disposable fictional producer-shape check, never a release acceptance gate.

Only this run's one newly produced fictional TRX is read in private scratch.
The exact pure candidate parser is unchanged. No raw XML, output, names,
paths or test/execution identifiers escape this fixed diagnostic.
"""
from collections import Counter
import importlib.util
import json
from pathlib import Path
import sys
from types import MappingProxyType

ROOT_TAGS = ("Times", "TestSettings", "Results", "TestDefinitions",
             "TestEntries", "TestLists", "ResultSummary")
DEF_TAGS = ("Execution", "TestMethod", "Owners", "Description",
            "TestCategory", "Properties", "Workitems")
ROW_TAGS = ("Output", "ResultFiles", "ErrorInfo", "InnerResults")
SUMMARY_TAGS = ("Counters", "Output", "RunInfos", "CollectorDataEntries", "ResultFiles")
CLASS = "FictionalRowToy.ToyTests"
METHOD_LABEL = {(CLASS, "First"): "toy-first",
                (CLASS, "Second"): "toy-second",
                (CLASS, "Row"): "toy-row"}
REQUIRED = {key: label for key, label in METHOD_LABEL.items() if label != "toy-row"}
EXPECTED = {"toy-first": 1, "toy-second": 1, "toy-row": 2}
TOTAL = 4


def emit(record):
    print(json.dumps(record, sort_keys=True, separators=(",", ":")))


def shape(elements, allowed, namespace):
    known = {namespace + label for label in allowed}
    count = Counter(node.tag for node in elements)
    return {label: count[namespace + label] for label in allowed} | {
        "unknown": sum(number for key, number in count.items() if key not in known)}


def qualify(raw, parser):
    try:
        root = parser.parse_document(raw)
    except parser.ReceiptError:
        emit({"category": "fictional_document_syntax", "parserAccepted": False})
        return 1

    namespace = parser.NS
    blocks = {name: root.findall(namespace + name) for name in ROOT_TAGS}
    defs = list(blocks["TestDefinitions"][0]) if len(blocks["TestDefinitions"]) == 1 else []
    rows = list(blocks["Results"][0]) if len(blocks["Results"]) == 1 else []
    entries = list(blocks["TestEntries"][0]) if len(blocks["TestEntries"]) == 1 else []
    summary = list(blocks["ResultSummary"][0]) if len(blocks["ResultSummary"]) == 1 else []
    counters = [node for node in summary if node.tag == namespace + "Counters"]
    attrs = counters[0].attrib if len(counters) == 1 else {}
    known = {"total", "executed", "passed"} | parser.COUNTERS
    numbers = {key: int(value) for key, value in attrs.items()
               if key in known and value.isascii() and value.isdigit() and len(value) <= 6}

    fixed_methods = Counter()
    row_test_ids = set()
    unknown_method_count = 0
    for definition in defs:
        methods = definition.findall(namespace + "TestMethod")
        label = (METHOD_LABEL.get((methods[0].get("className"), methods[0].get("name")))
                 if len(methods) == 1 else None)
        if label is None:
            unknown_method_count += 1
            continue
        fixed_methods[label] += 1
        if label == "toy-row":
            try:
                row_test_ids.add(parser.identifier(definition.get("id")))
            except parser.ReceiptError:
                # The strict candidate will refuse the invalid input below.
                pass

    counts = {label: fixed_methods[label] for label in EXPECTED}
    exact_shape = (
        len(defs) == len(rows) == len(entries) == TOTAL
        and counts == EXPECTED and unknown_method_count == 0
        and len(row_test_ids) == EXPECTED["toy-row"]
        and all(row.get("outcome") == "Passed" for row in rows))
    emit({"rootShape": shape(root, ROOT_TAGS, namespace),
          "definitionCount": len(defs),
          "definitionChildShape": shape([x for n in defs for x in n], DEF_TAGS, namespace),
          "resultCount": len(rows), "resultChildShape": shape([x for n in rows for x in n], ROW_TAGS, namespace),
          "entryCount": len(entries), "summaryShape": shape(summary, SUMMARY_TAGS, namespace),
          "fixedCounters": numbers, "unknownCounterFields": sum(key not in known for key in attrs),
          "fixedMethodCounts": counts, "unknownMethodCount": unknown_method_count,
          "distinctFictionalRowIds": len(row_test_ids),
          "allPassed": len(rows) == TOTAL and all(row.get("outcome") == "Passed" for row in rows)})
    if not exact_shape:
        emit({"category": "unexpected_fictional_row_roster", "parserAccepted": False})
        return 1

    # Only substitute the two plain required names in this wholly fictional
    # process. Row grouping is checked above; every row also passes the pure
    # parser's full definition/result/entry/outcome correspondence. Fabricated
    # coordinates intentionally make no provenance or deployment claim.
    parser.METHODS = MappingProxyType(REQUIRED)
    coords = parser.Coordinates("a" * 40, "a" * 40, "b" * 40, 1, 1, "candidate", TOTAL)
    try:
        result = parser.summarize(raw, coords, coords)
    except parser.ReceiptError as exc:
        categories = {
            "unexpected result document structure": "document_structure",
            "unexpected result counter fields": "counter_fields",
            "unexpected result invocation structure": "invocation_structure",
            "incomplete or unsuccessful result summary": "counter_values",
            "invalid test definition": "definition",
            "invalid result identifier": "identifier",
            "required test missing or duplicated": "required_roster",
            "missing, duplicate or mismatched test result": "result_correspondence",
            "missing, duplicate or mismatched test entry": "entry_correspondence",
            "duplicate test definition": "duplicate_definition",
            "unsuccessful result summary": "summary",
            "unsuccessful test result": "result_outcome",
        }
        emit({"category": categories.get(str(exc), "other_fixed_parser_refusal"),
              "parserAccepted": False})
        return 1
    accepted = (result.get("total") == result.get("passed") == TOTAL
                and result.get("required") == {"toy-first": 1, "toy-second": 1})
    emit({"category": "fictional_parser_acceptance" if accepted else "fictional_receipt_mismatch",
          "parserAccepted": accepted, "total": TOTAL if accepted else 0,
          "passed": TOTAL if accepted else 0})
    return 0 if accepted else 1


def main():
    if len(sys.argv) != 2:
        emit({"category": "invalid_fictional_invocation"})
        return 1
    files = list(Path(sys.argv[1]).glob("*.trx"))
    if (len(files) != 1 or files[0].is_symlink() or not files[0].is_file()
            or not 0 < files[0].stat().st_size <= 8 * 1024 * 1024):
        emit({"category": "missing_or_invalid_single_fictional_result"})
        return 1
    parser_path = Path(__file__).resolve().parents[2] / "scripts/summarize_deployed_acceptance.py"
    spec = importlib.util.spec_from_file_location("fictional_candidate_parser", parser_path)
    parser = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = parser
    spec.loader.exec_module(parser)
    return qualify(files[0].read_bytes(), parser)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception:
        emit({"category": "fictional_proof_unavailable"})
        sys.exit(1)
