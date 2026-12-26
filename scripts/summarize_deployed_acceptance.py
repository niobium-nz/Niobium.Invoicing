"""Pure proposal for future trusted deployed-suite receipts (#156).

No file access, network call, CLI, environment read, workflow integration or
deployment action. The only input document is supplied by a later trusted
runner integration; this WIP is exercised using wholly fictional TRX.
The narrow flat MSTest v4.4.0 metadata profile was corroborated with a
separate fictional hosted runner; the full deployed roster is not qualified.
Coordinates identify already-verified workflow evidence, not proof that a
caller-supplied TRX originated from that workflow.
"""
from dataclasses import dataclass
import io
import re
from uuid import UUID
from types import MappingProxyType
import xml.etree.ElementTree as ET

SCHEMA = 1
PROFILE = "deployed-owned-acceptance-v1"
NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
MAX_BYTES = 8 * 1024 * 1024
MAX_RESULTS = 5000
MAX_NODES = 100_000
MAX_DEPTH = 64
SHA = re.compile(r"[0-9a-f]{40}")
DECIMAL = re.compile(r"0|[1-9][0-9]{0,5}")
GUID = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
CLASS = "Niobium.Invoicing.Deployment.Tests.DeployedInvoiceTests"
UNIT_TEST_TYPE = UUID("13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b")
UNCATEGORIZED = UUID("8c84fa94-04c1-424b-9868-57a2d4851a1d")
TEST_LISTS = MappingProxyType({
    UNCATEGORIZED: "Results Not in a List",
    UUID("19431567-8539-422a-85d7-44ee4e166bda"): "All Loaded Results",
})

# Exact non-data-row method names in the approved application suite. The
# output contains ONLY these fixed labels, never input names or TRX stdout.
METHODS = MappingProxyType({
    (CLASS, "Deployed_operations_page_uses_actual_Test_Identity_and_temporary_synthetic_operator_role"): "operations-owned-directory",
    (CLASS, "Deployed_test_issuance_writes_the_first_line_in_the_scoped_layout"): "ordinary-first-scoped-write",
    (CLASS, "Deployed_scoped_checkpoint_selects_the_owned_line_for_edits_history_rendering_and_grants"): "scoped-owned-lifecycle",
})
COUNTERS = frozenset({
    "failed", "error", "timeout", "aborted", "inconclusive",
    "passedButRunAborted", "notRunnable", "notExecuted", "disconnected",
    "warning", "completed", "inProgress", "pending",
})


class ReceiptError(ValueError):
    """Fixed, non-sensitive diagnostic; do not attach input or parse errors."""


def require(condition, category):
    if not condition:
        raise ReceiptError(category)


@dataclass(frozen=True)
class Coordinates:
    source: str
    test_source: str
    publisher: str
    run: int
    attempt: int
    suite: str
    expected_total: int

    def validate(self):
        require(all(type(value) is str and SHA.fullmatch(value)
                    for value in (self.source, self.test_source, self.publisher)),
                "invalid release coordinates")
        require(type(self.run) is int and 0 < self.run < 2**53 and
                type(self.attempt) is int and 0 < self.attempt < 10**4 and
                type(self.expected_total) is int and len(METHODS) <= self.expected_total <= MAX_RESULTS,
                "invalid release coordinates")
        require(type(self.suite) is str and self.suite in ("candidate", "pinned-main"),
                "invalid release coordinates")
        require(self.test_source == (self.source if self.suite == "candidate" else self.publisher),
                "invalid release coordinates")
        return self


def exactly_one(parent, local_name):
    nodes = [node for node in parent if node.tag.rsplit("}", 1)[-1] == local_name]
    require(len(nodes) == 1 and nodes[0].tag == NS + local_name,
            "unexpected result document structure")
    return nodes[0]


def structural_children(parent, allowed, required=()):
    """Strict flat receipt grammar, not an extensible XML schema parser."""
    names = [node.tag for node in parent]
    allowed_names = {NS + value for value in allowed}
    require(not (parent.text or "").strip() and
            all(not (node.tail or "").strip() for node in parent) and
            all(name in allowed_names for name in names) and
            len(set(names)) == len(names) and
            all(NS + name in names for name in required),
            "unexpected result document structure")


def leaf(parent, opaque_text=False):
    require(len(parent) == 0 and (opaque_text or not (parent.text or "").strip()),
            "unexpected result document structure")


def optional_output(parent):
    for output in parent.findall(NS + "Output"):
        exact_attributes(output, ())
        structural_children(output, ("StdOut", "StdErr"))
        for item in output:
            exact_attributes(item, ())
            # Bounded document text is opaque. No embedded XML or output
            # body is interpreted, copied or returned.
            leaf(item, opaque_text=True)


def parse_document(raw):
    require(type(raw) is bytes and 0 < len(raw) <= MAX_BYTES,
            "invalid result document size")
    # This narrow UTF-8 TRX profile never needs a DTD, declared entity or
    # alternate encoding. Refuse those before feeding the XML parser.
    uppercase = raw.upper()
    require(b"\x00" not in raw and b"<!DOCTYPE" not in uppercase
            and b"<!ENTITY" not in uppercase, "unsupported result document grammar")
    try:
        decoded = raw.decode("utf-8-sig")
        if decoded.startswith("<?xml"):
            end = decoded.find("?>", 0, 256)
            require(end >= 0, "unsupported result document grammar")
            declared = re.search(r"""\bencoding\s*=\s*(['"])([^'"]+)\1""", decoded[:end], re.IGNORECASE)
            require(declared is None or declared.group(2).lower() == "utf-8",
                    "unsupported result document grammar")
        parser = ET.iterparse(io.BytesIO(raw), events=("start", "end"))
        depth = count = 0
        for event, _element in parser:
            if event == "start":
                count += 1
                depth += 1
                require(count <= MAX_NODES and depth <= MAX_DEPTH,
                        "result document structure exceeds limit")
            else:
                depth -= 1
        root = parser.root
    except (ET.ParseError, UnicodeError, ValueError, OverflowError, LookupError) as exc:
        if isinstance(exc, ReceiptError):
            raise
        raise ReceiptError("malformed result document") from None
    require(root is not None and root.tag == NS + "TestRun",
            "unexpected result document structure")
    return root


def numeric(value):
    require(isinstance(value, str) and DECIMAL.fullmatch(value),
            "invalid result counter")
    return int(value)


def identifier(value):
    require(isinstance(value, str) and GUID.fullmatch(value),
            "invalid result identifier")
    result = UUID(value)
    require(result.int != 0, "invalid result identifier")
    return result


def method_name(value):
    require(isinstance(value, str) and 0 < len(value) <= 512 and
            all(ord(char) >= 32 and ord(char) != 127 for char in value),
            "invalid test definition")
    return value


def exact_attributes(node, names):
    require(set(node.attrib) == set(names), "unexpected result document structure")


def opaque_metadata(value, maximum):
    # Metadata is never projected or used to establish release provenance.
    require(type(value) is str and 0 < len(value) <= maximum and
            all(char.isprintable() for char in value),
            "unexpected result document structure")


def validate_run_metadata(root):
    times = exactly_one(root, "Times")
    leaf(times)
    exact_attributes(times, ("creation", "queuing", "start", "finish"))
    for value in times.attrib.values():
        opaque_metadata(value, 128)

    settings = exactly_one(root, "TestSettings")
    exact_attributes(settings, ("name", "id"))
    require(settings.get("name") == "default", "unexpected result document structure")
    identifier(settings.get("id"))
    structural_children(settings, ("Deployment",), ("Deployment",))
    deployment = exactly_one(settings, "Deployment")
    leaf(deployment)
    exact_attributes(deployment, ("runDeploymentRoot",))
    opaque_metadata(deployment.get("runDeploymentRoot"), 2048)

    lists = exactly_one(root, "TestLists")
    exact_attributes(lists, ())
    known = {}
    require(len(lists) == len(TEST_LISTS) and not (lists.text or "").strip() and
            all(node.tag == NS + "TestList" and not (node.tail or "").strip()
                for node in lists),
            "unexpected result document structure")
    for node in lists:
        leaf(node)
        exact_attributes(node, ("name", "id"))
        list_id = identifier(node.get("id"))
        require(list_id in TEST_LISTS and list_id not in known and
                node.get("name") == TEST_LISTS[list_id],
                "unexpected result document structure")
        known[list_id] = node.get("name")
    require(known == TEST_LISTS, "unexpected result document structure")


def validate_test_entries(root, test_defs, expected_total):
    entries = exactly_one(root, "TestEntries")
    exact_attributes(entries, ())
    require(len(entries) == expected_total and not (entries.text or "").strip() and
            all(node.tag == NS + "TestEntry" and not (node.tail or "").strip()
                for node in entries),
            "unexpected result document structure")

    seen_tests, seen_executions = set(), set()
    for entry in entries:
        leaf(entry)
        exact_attributes(entry, ("testId", "executionId", "testListId"))
        test = identifier(entry.get("testId"))
        execution = identifier(entry.get("executionId"))
        list_id = identifier(entry.get("testListId"))
        # Rows are independently checked against the same exact definitions
        # and fixed list, so these entries must identify those same results.
        require(test in test_defs and execution == test_defs[test][0] and
                list_id == UNCATEGORIZED and test not in seen_tests and
                execution not in seen_executions,
                "missing, duplicate or mismatched test entry")
        seen_tests.add(test)
        seen_executions.add(execution)
    require(seen_tests == set(test_defs), "missing, duplicate or mismatched test entry")


def summarize(raw, expected, observed):
    """Summarize an exact complete flat TRX invocation set.

    A separate later reviewed, trusted integration must establish expected
    and observed source/run/attempt/actual successful test and active
    deployment independently from GitHub. Passing the same fabricated
    Coordinates proves nothing about provenance; this pure function does
    not certify a deployment, review, PR or historical artifact.
    """
    require(type(expected) is Coordinates and type(observed) is Coordinates,
            "invalid release coordinates")
    expected.validate()
    observed.validate()
    require(expected == observed, "release coordinates differ")

    root = parse_document(raw)
    blocks = ("Times", "TestSettings", "TestLists", "TestEntries",
              "TestDefinitions", "Results", "ResultSummary")
    structural_children(root, blocks, blocks)
    exact_attributes(root, ("id", "name"))
    identifier(root.get("id"))
    opaque_metadata(root.get("name"), 2048)
    validate_run_metadata(root)
    definitions = exactly_one(root, "TestDefinitions")
    results = exactly_one(root, "Results")
    summary = exactly_one(root, "ResultSummary")
    exact_attributes(definitions, ())
    exact_attributes(results, ())
    exact_attributes(summary, ("outcome",))
    structural_children(summary, ("Counters", "Output"), ("Counters",))
    optional_output(summary)
    counters = exactly_one(summary, "Counters")
    leaf(counters)
    require(summary.get("outcome") == "Completed", "unsuccessful result summary")
    required = {"total", "executed", "passed"} | COUNTERS
    # Exact counters match the corroborated flat MTP profile. If a runner
    # adds a counter or emits nested results, review the profile rather than
    # guessing that unknown fields mean success.
    require(set(counters.attrib) == required, "unexpected result counter fields")
    values = {name: numeric(counters.get(name)) for name in required}
    require(all(values[name] == expected.expected_total for name in ("total", "executed", "passed"))
            and all(values[name] == 0 for name in COUNTERS),
            "incomplete or unsuccessful result summary")

    defs, rows = list(definitions), list(results)
    require(len(defs) == len(rows) == expected.expected_total and
            all(node.tag == NS + "UnitTest" for node in defs) and
            all(node.tag == NS + "UnitTestResult" for node in rows) and
            len(root.findall(".//" + NS + "UnitTestResult")) == len(rows) and
            not (definitions.text or "").strip() and not (results.text or "").strip() and
            all(not (node.tail or "").strip() for node in defs + rows),
            "unexpected result invocation structure")

    test_defs, exec_defs = {}, set()
    for definition in defs:
        structural_children(definition, ("Execution", "TestMethod"), ("Execution", "TestMethod"))
        exact_attributes(definition, ("id", "name", "storage"))
        opaque_metadata(definition.get("name"), 2048)
        opaque_metadata(definition.get("storage"), 4096)
        test = identifier(definition.get("id"))
        execution_node = exactly_one(definition, "Execution")
        leaf(execution_node)
        exact_attributes(execution_node, ("id",))
        execution = identifier(execution_node.get("id"))
        method = exactly_one(definition, "TestMethod")
        leaf(method)
        exact_attributes(method, ("className", "name", "codeBase", "adapterTypeName"))
        opaque_metadata(method.get("codeBase"), 4096)
        opaque_metadata(method.get("adapterTypeName"), 512)
        names = (method_name(method.get("className")), method_name(method.get("name")))
        require(test not in test_defs and execution not in exec_defs,
                "duplicate test definition")
        test_defs[test] = (execution, names)
        exec_defs.add(execution)

    seen_tests, seen_executions = set(), set()
    named = {label: 0 for label in METHODS.values()}
    for row in rows:
        structural_children(row, ("Output",))
        optional_output(row)
        exact_attributes(row, ("testId", "executionId", "testListId", "testType",
                               "relativeResultsDirectory", "outcome", "testName",
                               "computerName", "duration", "startTime", "endTime"))
        for field, maximum in (("testName", 2048), ("computerName", 512),
                               ("duration", 128), ("startTime", 128), ("endTime", 128)):
            opaque_metadata(row.get(field), maximum)
        test, execution = identifier(row.get("testId")), identifier(row.get("executionId"))
        require(row.get("outcome") == "Passed", "unsuccessful test result")
        require(test in test_defs and execution == test_defs[test][0] and
                test not in seen_tests and execution not in seen_executions,
                "missing, duplicate or mismatched test result")
        require(identifier(row.get("testListId")) == UNCATEGORIZED and
                identifier(row.get("testType")) == UNIT_TEST_TYPE and
                identifier(row.get("relativeResultsDirectory")) == execution,
                "missing, duplicate or mismatched test result")
        seen_tests.add(test)
        seen_executions.add(execution)
        label = METHODS.get(test_defs[test][1])
        if label is not None:
            named[label] += 1
    require(seen_tests == set(test_defs), "incomplete result invocation set")
    validate_test_entries(root, test_defs, expected.expected_total)
    require(all(count == 1 for count in named.values()),
            "required test missing or duplicated")

    return {
        "schema": SCHEMA, "profile": PROFILE,
        "source": expected.source, "testSource": expected.test_source,
        "publisher": expected.publisher, "run": expected.run,
        "attempt": expected.attempt, "suite": expected.suite,
        "total": len(rows), "passed": len(rows),
        "required": named,
    }
