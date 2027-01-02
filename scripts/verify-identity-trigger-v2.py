"""Pure bounded MSTest result/inventory validation; never grants release authority."""
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
from uuid import UUID
import xml.etree.ElementTree as ET

CONTRACT = "identity-trigger-only-v2"
NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
MAX_MANIFEST = 512 * 1024
MAX_TRX = 32 * 1024 * 1024
MAX_CASES = 10000
ASSEMBLIES = {"deployment": "Niobium.Invoicing.Deployment.Tests", "integration": "Niobium.Invoicing.Integration.Tests", "core": "Niobium.Invoicing.Core.Tests"}
COUNTERS = frozenset({"total", "executed", "passed", "failed", "error", "timeout", "aborted", "inconclusive", "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning", "completed", "inProgress", "pending"})
MESSAGE = "Identity trigger-only v2 test evidence refused."


def require(condition):
    if not condition:
        raise ValueError(MESSAGE)


def read_regular(path, maximum):
    before = path.lstat()
    require(stat.S_ISREG(before.st_mode) and 0 < before.st_size <= maximum)
    epoch = lambda row: (row.st_dev, row.st_ino, row.st_mode, row.st_size, row.st_mtime_ns, row.st_ctime_ns)
    flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    with os.fdopen(os.open(path, flags), "rb") as f:
        require(epoch(os.fstat(f.fileno())) == epoch(before))
        raw = f.read(maximum + 1)
        require(len(raw) == before.st_size and epoch(os.fstat(f.fileno())) == epoch(before)
                and epoch(path.lstat()) == epoch(before))
    return raw


def unique(pairs):
    result = {}
    for k, v in pairs:
        require(k not in result)
        result[k] = v
    return result


def invalid(_):
    raise ValueError(MESSAGE)


def names_valid(names):
    return (type(names) is list and 0 < len(names) <= MAX_CASES
            and all(type(n) is str and 0 < len(n) <= 512 and all(c in "\t\n\r" or " " <= c <= "~" for c in n) for n in names)
            and names == sorted(set(names)))


def load_manifest(raw, expected):
    require(type(expected) is str and re.fullmatch(r"[0-9a-f]{64}", expected) is not None
            and hashlib.sha256(raw).hexdigest() == expected)
    value = json.loads(raw, object_pairs_hook=unique, parse_constant=invalid)
    require(type(value) is dict and set(value) == {"schema", "contract", "phases", "retiredIdentityJourneys", "separateHandoff"}
            and type(value["schema"]) is int and value["schema"] == 2 and value["contract"] == CONTRACT
            and type(value["phases"]) is dict and set(value["phases"]) == set(ASSEMBLIES))
    for phase, assembly in ASSEMBLIES.items():
        record = value["phases"][phase]
        require(type(record) is dict and set(record) == {"assembly", "cases"} and record["assembly"] == assembly
                and names_valid(record["cases"]))
    mappings = value["retiredIdentityJourneys"]
    require(type(mappings) is dict and len(mappings) == 5 and type(value["separateHandoff"]) is str
            and 0 < len(value["separateHandoff"]) <= 512)
    methods = {n.split(" (", 1)[0] for n in value["phases"]["integration"]["cases"]}
    for name, cases in mappings.items():
        require(type(name) is str and 0 < len(name) <= 256 and name.isidentifier() and type(cases) is list
                and 0 < len(cases) <= 64 and all(type(m) is str and m in methods for m in cases)
                and len(set(cases)) == len(cases))
    return value


def one(parent, name):
    values = parent.findall(NS + name)
    require(len(values) == 1)
    return values[0]


def guid(value):
    require(type(value) is str and str(UUID(value)) == value.lower() and UUID(value).int != 0)
    return value.lower()


def verify_trx(raw, expected_names, assembly):
    # No external entities, DTD, XML source paths or raw result output.
    require(0 < len(raw) <= MAX_TRX)
    text = raw.decode("utf-8-sig", errors="strict")
    require("\0" not in text and "<!DOCTYPE" not in text.upper() and "<!ENTITY" not in text.upper())
    root = ET.fromstring(text)
    require(root.tag == NS + "TestRun" and names_valid(expected_names) and assembly in ASSEMBLIES.values())
    expected = set(expected_names)
    results = one(root, "Results")
    definitions = one(root, "TestDefinitions")
    entries = one(root, "TestEntries")
    summary = one(root, "ResultSummary")
    require(summary.get("outcome") == "Completed")
    counter_node = one(summary, "Counters")
    # Recognized receipt structure is closed by identity/location, not only
    # by direct-child counts. A nested result, group, definition or counter
    # must not coexist with an otherwise valid direct inventory. Keep actual
    # benign Output/metadata uninterpreted; no raw content is emitted.
    locations = {"TestRun": {root}, "Results": {results}, "TestDefinitions": {definitions},
                 "TestEntries": {entries}, "ResultSummary": {summary}, "Counters": {counter_node},
                 "UnitTestResult": set(results), "UnitTest": set(definitions), "TestEntry": set(entries),
                 "Execution": {one(row, "Execution") for row in definitions},
                 "TestMethod": {one(row, "TestMethod") for row in definitions}}
    canonical = {name.casefold(): name for name in locations}
    for node in root.iter():
        local = node.tag.rsplit("}", 1)[-1]
        recognized = canonical.get(local.casefold())
        if recognized is not None:
            require(node.tag == NS + recognized and node in locations[recognized])
    counters = counter_node.attrib
    require(set(counters) == COUNTERS and all(v == str(len(expected) if k in {"total", "executed", "passed"} else 0) for k, v in counters.items()))
    require(len(results) == len(definitions) == len(entries) == len(expected))
    identities = {}
    execution_ids = set()
    observed_names = set()
    for row in results:
        require(row.tag == NS + "UnitTestResult" and row.get("outcome") == "Passed")
        name = row.get("testName")
        tid, eid = guid(row.get("testId")), guid(row.get("executionId"))
        require(name in expected and name not in observed_names and tid not in identities and eid not in execution_ids)
        identities[tid] = (eid, name)
        execution_ids.add(eid)
        observed_names.add(name)
    require(observed_names == expected)
    defined = set()
    for row in definitions:
        require(row.tag == NS + "UnitTest")
        tid = guid(row.get("id"))
        eid = guid(one(row, "Execution").get("id"))
        require(tid in identities and tid not in defined and identities[tid] == (eid, row.get("name")))
        method = one(row, "TestMethod")
        class_name, code_base = method.get("className"), method.get("codeBase")
        require(type(class_name) is str and class_name.startswith(assembly + ".")
                and type(code_base) is str and code_base.replace("\\", "/").split("/")[-1] == assembly + ".dll"
                and method.get("name") == identities[tid][1].split(" (", 1)[0])
        defined.add(tid)
    admitted = set()
    for row in entries:
        require(row.tag == NS + "TestEntry")
        tid, eid = guid(row.get("testId")), guid(row.get("executionId"))
        require(tid in identities and tid not in admitted and identities[tid][0] == eid)
        admitted.add(tid)
    require(defined == admitted == set(identities))
    return len(expected)


def main():
    try:
        require(len(sys.argv) == 5 and sys.argv[1] in ASSEMBLIES)
        phase, manifest_path, expected, trx_path = sys.argv[1:]
        manifest = load_manifest(read_regular(Path(manifest_path), MAX_MANIFEST), expected)
        raw = read_regular(Path(trx_path), MAX_TRX)
        count = verify_trx(raw, manifest["phases"][phase]["cases"], ASSEMBLIES[phase])
    except (ValueError, TypeError, KeyError, AttributeError, OSError, ET.ParseError, UnicodeError, RecursionError, OverflowError):
        sys.exit(MESSAGE)
    print(f"Exact {CONTRACT} {phase} inventory: {count} passed; manifest SHA256 {expected}; TRX SHA256 {hashlib.sha256(raw).hexdigest()}. Result shape only, not release or notification evidence.")


if __name__ == "__main__":
    main()
