import copy
from decimal import localcontext
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location(
    "mcp_release_compatibility", Path(__file__).with_name("mcp-release-compatibility.py"))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

READ = "invoicing.mcp.read"
DRAFT = "invoicing.mcp.draft"
DIRECTORY = "invoicing.mcp.directory"


def tool(name="get_invoice", grants=None):
    return {
        "name": name, "grantOptions": grants or [[READ]],
        "inputSchema": {"type": "object", "properties": {
            "id": {"type": "integer", "minimum": 1},
            "filter": {"type": "string", "enum": ["all", "paid"], "description": "Old help"},
            "description": {"type": "string"},
        }, "required": ["id"], "additionalProperties": False},
        "outputSchema": {"type": "object", "properties": {"id": {"type": "integer"}},
                         "required": ["id"], "additionalProperties": True},
        "annotations": {"readOnlyHint": True},
    }


def contract():
    return {
        "formatVersion": 1, "scopes": [READ, DRAFT, DIRECTORY], "resourcePath": "/mcp",
        "authorization": {
            "authorizationEndpoint": "/oauth/authorize", "tokenEndpoint": "/oauth/token",
            "revocationEndpoint": "/oauth/revoke", "grantTypes": ["authorization_code", "refresh_token"],
            "tokenAuthenticationMethods": ["client_secret_post"], "authorizationResponseIssuer": True,
        },
        "tools": [tool()],
    }


class ReleaseCompatibilityTests(unittest.TestCase):
    def compare(self, base, candidate, expected):
        comparison = module.Comparison()
        self.assertEqual(expected, comparison.compare(base, candidate))
        return comparison.changes

    def test_no_change_or_documentation_and_set_order_is_compatible(self):
        old, new = contract(), contract()
        new["scopes"].reverse()
        new["tools"][0]["inputSchema"]["properties"]["filter"]["enum"].reverse()
        new["tools"][0]["inputSchema"]["properties"]["filter"]["description"] = "New help"
        self.assertEqual([], self.compare(old, new, module.COMPATIBLE))

    def test_additive_optional_field_tool_and_permission_are_compatible(self):
        old, new = contract(), contract()
        new["scopes"].append("invoicing.mcp.export")
        new["tools"].append(tool("export", [[READ, "invoicing.mcp.export"]]))
        new["tools"][0]["inputSchema"]["properties"]["limit"] = {"type": "integer"}
        new["tools"][0]["outputSchema"]["properties"]["summary"] = {"type": "string"}
        self.assertEqual(4, len(self.compare(old, new, module.COMPATIBLE)))

    def test_scope_removal_and_tool_rename_are_breaking(self):
        old, new = contract(), contract()
        new["scopes"].remove(DRAFT)
        new["tools"][0]["name"] = "invoice"
        result = self.compare(old, new, module.BREAKING)
        self.assertTrue(any(x["path"] == "/scopes/" + DRAFT for x in result))
        self.assertTrue(any(x["path"] == "/tools/get_invoice" for x in result))

    def test_optional_to_required_and_property_removed_are_breaking(self):
        old, new = contract(), contract()
        schema = new["tools"][0]["inputSchema"]
        schema["required"].append("filter")
        schema["properties"].pop("description")
        result = self.compare(old, new, module.BREAKING)
        self.assertTrue(any(x["path"].endswith("/required/filter") for x in result))
        self.assertTrue(any(x["path"].endswith("/properties/description") for x in result))

    def test_same_scope_new_mutation_and_broader_existing_operation_need_review(self):
        old, new = contract(), contract()
        old["tools"][0]["grantOptions"] = [[READ, DIRECTORY]]
        new["tools"][0]["grantOptions"] = [[READ]]
        new["tools"].append(tool("mutate", [[READ, DRAFT]]))
        new["tools"][-1]["annotations"]["readOnlyHint"] = False
        self.assertEqual(2, sum(change["classification"] == module.REVIEW
                                for change in self.compare(old, new, module.REVIEW)))

    def test_new_read_only_tool_available_to_existing_scope_requires_review(self):
        old, new = contract(), contract()
        new["tools"].append(tool("broader_read", [[READ]]))
        result = self.compare(old, new, module.REVIEW)
        self.assertTrue(any(change["path"] == "/tools/broader_read/grantOptions" for change in result))

    def test_existing_grant_requiring_new_permission_is_breaking(self):
        old, new = contract(), contract()
        new["tools"][0]["grantOptions"] = [[READ, DIRECTORY]]
        self.assertTrue(any("consent" in change["reason"] for change in self.compare(old, new, module.BREAKING)))

    def test_exact_json_number_bounds_are_not_collapsed_by_float_parsing(self):
        def read_schema(raw, direction):
            template = contract()
            template["tools"][0][direction + "Schema"] = "schema-placeholder"
            with tempfile.TemporaryDirectory() as scratch:
                path = Path(scratch) / "contract.json"
                path.write_text(json.dumps(template).replace('"schema-placeholder"', raw), encoding="utf-8")
                return module.read_contract(path)

        for larger, smaller in (
            ("9007199254740993.0", "9007199254740992.0"),
            ("1e310", "1e309"),
            ("1e23", "99999999999999999999999"),
            ("1e-400", "1e-401"),
            ("0.1000000000000000000000000000000001", "0.1000000000000000000000000000000000"),
        ):
            for direction in ("input", "output"):
                with self.subTest(larger=larger, smaller=smaller, direction=direction):
                    old = read_schema('{"type":"number","maximum":' + larger + '}', direction)
                    new = read_schema('{"type":"number","maximum":' + smaller + '}', direction)
                    narrowing = module.BREAKING if direction == "input" else module.COMPATIBLE
                    widening = module.COMPATIBLE if direction == "input" else module.BREAKING
                    changes = self.compare(old, new, narrowing)
                    self.assertEqual(["/tools/get_invoice/" + direction + "Schema/maximum"], [c["path"] for c in changes])
                    self.compare(new, old, widening)

        old = read_schema('{"type":"number","minimum":-1e23}', "input")
        new = read_schema('{"type":"number","minimum":-99999999999999999999999}', "input")
        self.compare(old, new, module.BREAKING)
        self.compare(new, old, module.COMPATIBLE)

    def test_numeric_schema_keys_are_exact_type_distinct_and_scale_independent(self):
        with tempfile.TemporaryDirectory() as scratch:
            path = Path(scratch) / "schema.json"
            def read(raw):
                path.write_text(raw, encoding="utf-8")
                return module.read_contract(path)

            def classify(a, b, expected):
                old, new = contract(), contract()
                old["tools"][0]["inputSchema"] = read(a)
                new["tools"][0]["inputSchema"] = read(b)
                return self.compare(old, new, expected)

            # Integer vs decimal vs exponent, including signed zero. Nested
            # object/array values retain their usual key and array semantics.
            self.assertEqual([], classify(
                '{"maximum":1e3,"enum":[-0.0,1.00,9007199254740993.000,{"x":[1.20,0e50]}]}',
                '{"enum":[{"x":[1.2,-0]},9007199254740993,1,0],"maximum":1000}',
                module.COMPATIBLE))
            classify('{"enum":[9007199254740993.0]}',
                     '{"enum":[9007199254740992.0]}', module.BREAKING)
            classify('{"const":true}', '{"const":1}', module.BREAKING)
            classify('{"const":"1"}', '{"const":1}', module.BREAKING)
            classify('{"const":{"v":[1,2]}}', '{"const":{"v":[2,1]}}', module.BREAKING)
            classify('{"minimum":true}', '{"minimum":1}', module.REVIEW)
            classify('{"maximum":null}', '{"maximum":1}', module.REVIEW)
            classify('{}', '{"maximum":null}', module.REVIEW)
            classify('{"minimum":true}', '{}', module.REVIEW)
            classify('{"minLength":1.5}', '{"minLength":2}', module.REVIEW)
            classify('{"maxItems":-1}', '{"maxItems":0}', module.REVIEW)
            classify('{"maxProperties":1e-400}', '{}', module.REVIEW)
            self.assertEqual([], classify('{"minimum":1}', '{"minimum":1.0}', module.COMPATIBLE))
            self.assertEqual([], classify('{"minItems":1e1}', '{"minItems":10.00}', module.COMPATIBLE))
            self.assertEqual([], classify('{"maxProperties":-0.00}', '{"maxProperties":0}', module.COMPATIBLE))
            classify('{"maxItems":1e2}', '{"maxItems":99}', module.BREAKING)
            self.assertEqual("1e310", module.ordered_json(read('{"n":1e310}')["n"]))
            with localcontext() as context:
                context.prec = 2
                classify('{"maximum":0.100000000000000000000000000001}',
                         '{"maximum":0.100000000000000000000000000000}', module.BREAKING)

    def test_identical_invalid_numeric_bounds_require_review_without_reflection(self):
        for direction in ("input", "output"):
            for key, malformed in (("minimum", True), ("maximum", None), ("exclusiveMinimum", "private-value"),
                                   ("maxItems", -1), ("minLength", 1.5), ("minContains", False),
                                   ("maxContains", -1001), ("maxProperties", [])):
                with self.subTest(direction=direction, key=key):
                    old = contract()
                    old["tools"][0][direction + "Schema"] = {key: malformed}
                    changes = self.compare(old, copy.deepcopy(old), module.REVIEW)
                    self.assertEqual([{
                        "classification": module.REVIEW,
                        "path": "/tools/get_invoice/" + direction + "Schema/" + key,
                        "reason": "Malformed numeric schema bound; prove compatibility",
                    }], changes)

    def test_invalid_bounds_in_known_schema_positions_not_instance_data(self):
        old = contract()
        old["tools"][0]["inputSchema"] = {
            "properties": {"a/b~c": {"minimum": None}},
            "patternProperties": {"^x$": {"maxLength": -1}},
            "$defs": {"Def": {"maxItems": False}},
            "definitions": {"Old": {"minProperties": -1}},
            "dependentSchemas": {"id": {"exclusiveMaximum": True}},
            "dependencies": {"id": {"maximum": None}, "name": ["id"]},
            "additionalProperties": {"maxItems": -1},
            "items": [{"allOf": [{"maximum": "private-value"}, {"maximum": 1}]}],
            "additionalItems": {"minItems": 1.5},
            "contains": {"minimum": None},
            "propertyNames": {"minLength": True},
            "not": {"maxProperties": -1},
            "if": {"maximum": None},
            "then": {"minItems": -1},
            "else": {"maxLength": -1},
            "unevaluatedItems": {"maximum": None},
            "unevaluatedProperties": {"minimum": None},
            "anyOf": [{"maxItems": -1}],
            "oneOf": [{"minItems": -1}],
            "prefixItems": [{"minContains": -1}],
            "allOf": [{"maximum": 1}, {"maximum": None}],
            "enum": [{"maximum": None}], "const": {"maxItems": -1},
            "default": {"maxLength": False}, "examples": [{"minimum": None}],
            "futureKeyword": {"minLength": -1},
        }
        changes = self.compare(old, copy.deepcopy(old), module.REVIEW)
        root = "/tools/get_invoice/inputSchema"
        suffixes = [
            "/properties/a~1b~0c/minimum", "/patternProperties/^x$/maxLength", "/$defs/Def/maxItems",
            "/definitions/Old/minProperties", "/dependentSchemas/id/exclusiveMaximum",
            "/dependencies/id/maximum", "/additionalProperties/maxItems", "/items/0/allOf/0/maximum",
            "/additionalItems/minItems", "/contains/minimum", "/propertyNames/minLength", "/not/maxProperties",
            "/if/maximum", "/then/minItems", "/else/maxLength", "/unevaluatedItems/maximum",
            "/unevaluatedProperties/minimum", "/anyOf/0/maxItems", "/oneOf/0/minItems",
            "/prefixItems/0/minContains", "/allOf/1/maximum",
        ]
        self.assertEqual(sorted(root + suffix for suffix in suffixes), [change["path"] for change in changes])
        self.assertTrue(all(change["classification"] == module.REVIEW for change in changes))
        self.assertNotIn("private-value", json.dumps(changes))

    def test_new_or_removed_schema_paths_are_inspected_for_malformed_bounds(self):
        old, new = contract(), contract()
        new["tools"][0]["inputSchema"]["properties"]["optional"] = {"maxLength": -1}
        new["tools"][0]["outputSchema"]["properties"]["optional"] = {"minItems": 1.5}
        self.assertEqual({
            "/tools/get_invoice/inputSchema/properties/optional/maxLength",
            "/tools/get_invoice/outputSchema/properties/optional/minItems",
        }, {change["path"] for change in self.compare(old, new, module.REVIEW)
             if change["classification"] == module.REVIEW})
        self.assertEqual(2, sum(change["classification"] == module.REVIEW
                                for change in self.compare(new, old, module.BREAKING)))

        old, new = contract(), contract()
        new["scopes"].append("invoicing.mcp.new")
        added = tool("new", [["invoicing.mcp.new"]])
        added["inputSchema"] = {"maximum": None}
        added["outputSchema"] = {"items": {"minimum": False}}
        new["tools"].append(added)
        expected = ["/tools/new/inputSchema/maximum", "/tools/new/outputSchema/items/minimum"]
        for base, candidate, level in ((old, new, module.REVIEW), (new, old, module.BREAKING)):
            self.assertEqual(expected, [change["path"] for change in self.compare(base, candidate, level)
                                        if change["classification"] == module.REVIEW])

    def test_malformed_bound_and_valid_directional_change_are_both_reported_once(self):
        old = contract()
        root = "/tools/get_invoice/inputSchema"
        old["tools"][0]["inputSchema"] = {"minimum": True, "maximum": 10,
                                          "properties": {"x": {"maxItems": -1}}}
        new = copy.deepcopy(old)
        new_schema = new["tools"][0]["inputSchema"]
        new_schema["minimum"] = None
        new_schema["maximum"] = 9
        changes = self.compare(old, new, module.BREAKING)
        self.assertEqual({root + "/minimum": module.REVIEW,
                          root + "/properties/x/maxItems": module.REVIEW,
                          root + "/maximum": module.BREAKING},
                         {change["path"]: change["classification"] for change in changes})
        self.assertEqual(3, len(changes))
        # A changed complex count bound is reviewed once, not also duplicated
        # by the general complex-keyword review path.
        old["tools"][0]["outputSchema"] = {"maxContains": None}
        new["tools"][0]["outputSchema"] = {"maxContains": -1}
        changes = self.compare(old, new, module.BREAKING)
        self.assertEqual(1, sum(change["path"].endswith("/maxContains") for change in changes))
        self.assertEqual(4, len(changes))

    def test_valid_numeric_schema_and_matching_instance_data_still_compatible(self):
        old, new = contract(), contract()
        for value, bound in ((old, 1), (new, 1.0)):
            value["tools"][0]["inputSchema"] = {
                "maximum": bound, "minItems": 0, "maxContains": bound,
                "properties": {"id": {"minimum": bound}, "data": {"enum": [{"minimum": None}]}},
                "items": {"const": {"maxItems": -1}},
                "default": {"minProperties": -1},
            }
        self.assertEqual([], self.compare(old, new, module.COMPATIBLE))

    def test_unrepresentable_and_nonfinite_metadata_refuse_without_report(self):
        with tempfile.TemporaryDirectory() as scratch:
            path = Path(scratch) / "contract.json"
            for literal in ("NaN", "Infinity", "-Infinity", "1e99999999999999999999999"):
                path.write_text('{"maximum":' + literal + '}', encoding="utf-8")
                with self.subTest(literal=literal), self.assertRaisesRegex(ValueError, "Invalid JSON number"):
                    module.read_contract(path)

            before, after = Path(scratch) / "old.json", Path(scratch) / "new.json"
            report, summary = Path(scratch) / "report.json", Path(scratch) / "summary.md"
            before.write_text(json.dumps(contract()), encoding="utf-8")
            value = contract()
            value["tools"][0]["inputSchema"] = {"maximum": "invalid-number"}
            after.write_text(json.dumps(value).replace('"invalid-number"', "1e99999999999999999999999"), encoding="utf-8")
            with patch("sys.argv", ["comparison", str(before), str(after), "--old-revision", "a" * 40,
                                    "--new-revision", "b" * 40, "--report", str(report), "--summary", str(summary)]):
                with self.assertRaisesRegex(ValueError, "Invalid JSON number"):
                    module.main()
            self.assertFalse(report.exists())
            self.assertFalse(summary.exists())

    def test_exact_numeric_comparison_preserves_standard_report_output(self):
        with tempfile.TemporaryDirectory() as scratch:
            directory = Path(scratch)
            before, after = directory / "old.json", directory / "new.json"
            report, summary = directory / "report.json", directory / "summary.md"
            template = contract()
            template["tools"][0]["inputSchema"] = {"type": "number", "maximum": "numeric-placeholder"}
            shape = json.dumps(template)
            before.write_text(shape.replace('"numeric-placeholder"', "9007199254740993.0"), encoding="utf-8")
            after.write_text(shape.replace('"numeric-placeholder"', "9007199254740992.0"), encoding="utf-8")
            args = ["mcp-release-compatibility.py", str(before), str(after),
                    "--old-revision", "a" * 40, "--new-revision", "b" * 40,
                    "--report", str(report), "--summary", str(summary)]
            with patch("sys.argv", args):
                module.main()
            value = json.loads(report.read_text(encoding="utf-8"))
            self.assertEqual(1, value["formatVersion"])
            self.assertEqual(module.BREAKING, value["classification"])
            self.assertEqual("a" * 40, value["oldRevision"])
            self.assertEqual("b" * 40, value["newRevision"])
            self.assertEqual("/tools/get_invoice/inputSchema/maximum", value["changes"][0]["path"])
            self.assertIn("**breaking**", summary.read_text(encoding="utf-8"))
            self.assertTrue(all(isinstance(v, str) for v in value["changes"][0].values()))

    def test_input_widening_and_output_narrowing_are_compatible(self):
        old, new = contract(), contract()
        new["tools"][0]["inputSchema"]["properties"]["id"]["type"] = "number"
        new["tools"][0]["inputSchema"]["properties"]["id"]["minimum"] = 0
        new["tools"][0]["inputSchema"]["properties"]["filter"]["enum"].append("unpaid")
        new["tools"][0]["outputSchema"]["properties"]["id"]["minimum"] = 1
        self.compare(old, new, module.COMPATIBLE)

    def test_input_narrowing_and_output_widening_are_breaking(self):
        old, new = contract(), contract()
        new["tools"][0]["inputSchema"]["properties"]["filter"]["enum"] = ["paid"]
        new["tools"][0]["outputSchema"]["properties"]["id"]["type"] = "number"
        self.compare(old, new, module.BREAKING)

    def test_removed_output_field_and_new_closed_output_field_are_breaking(self):
        old = contract()
        old["tools"][0]["outputSchema"]["additionalProperties"] = False
        new = copy.deepcopy(old)
        new["tools"][0]["outputSchema"]["properties"]["extra"] = {"type": "string"}
        self.compare(old, new, module.BREAKING)
        new = copy.deepcopy(old)
        new["tools"][0]["outputSchema"]["properties"] = {}
        new["tools"][0]["outputSchema"]["required"] = []
        self.compare(old, new, module.BREAKING)

    def test_complex_reference_changed_needs_review(self):
        old, new = contract(), contract()
        old["tools"][0]["inputSchema"]["properties"]["nested"] = {"$ref": "#/$defs/Record"}
        new["tools"][0]["inputSchema"]["properties"]["nested"] = {"$ref": "#/$defs/Record2"}
        self.compare(old, new, module.REVIEW)

    def test_new_explicit_property_may_overlap_unchanged_pattern_properties(self):
        old, new = contract(), contract()
        before = {"type": "object", "additionalProperties": False,
                  "patternProperties": {"^x$": {"type": "string"}}}
        old["tools"][0]["inputSchema"] = before
        new["tools"][0]["inputSchema"] = copy.deepcopy(before)
        new["tools"][0]["inputSchema"]["properties"] = {"x": {"type": "integer"}}
        changes = self.compare(old, new, module.REVIEW)
        self.assertTrue(any(change["path"].endswith("/patternProperties") for change in changes))

    def test_unchanged_contains_does_not_make_min_contains_default_zero(self):
        old, new = contract(), contract()
        before = {"type": "array", "contains": {"type": "string"}}
        old["tools"][0]["outputSchema"] = before
        new["tools"][0]["outputSchema"] = copy.deepcopy(before) | {"minContains": 0}
        changes = self.compare(old, new, module.REVIEW)
        self.assertTrue(any(change["path"].endswith("/contains") for change in changes))
        self.compare(new, old, module.REVIEW)

    def test_unchanged_condition_or_unknown_keyword_requires_review_on_other_change(self):
        for context in ({"dependentRequired": {"filter": ["id"]}},
                        {"unevaluatedProperties": False},
                        {"if": {"required": ["filter"]}, "then": {"required": ["id"]}},
                        {"futureDialectKeyword": "unknown"}):
            old, new = contract(), contract()
            old["tools"][0]["inputSchema"].update(context)
            new["tools"][0]["inputSchema"].update(context)
            new["tools"][0]["inputSchema"]["properties"]["extra"] = {"type": "integer"}
            self.compare(old, new, module.REVIEW)
            self.assertEqual([], self.compare(old, copy.deepcopy(old), module.COMPATIBLE))

    def test_unevaluated_keyword_interacts_with_explicit_default_and_added_output_fields(self):
        old, new = contract(), contract()
        before = {"type": "object", "properties": {"id": {"type": "integer"}}, "unevaluatedProperties": False}
        old["tools"][0]["outputSchema"] = before
        new["tools"][0]["outputSchema"] = copy.deepcopy(before)
        new["tools"][0]["outputSchema"]["properties"]["summary"] = {"type": "string"}
        self.compare(old, new, module.REVIEW)
        new["tools"][0]["outputSchema"] = copy.deepcopy(before) | {"additionalProperties": True}
        self.compare(old, new, module.REVIEW)
        old["tools"][0]["outputSchema"] = {"type": "array", "unevaluatedItems": False}
        new["tools"][0]["outputSchema"] = copy.deepcopy(old["tools"][0]["outputSchema"]) | {"items": True}
        self.compare(old, new, module.REVIEW)

    def test_new_registration_mode_requires_review_without_inferred_revocation(self):
        old, new = contract(), contract()
        old["authorization"]["clientIdMetadataDocumentSupported"] = False
        new["authorization"]["clientIdMetadataDocumentSupported"] = True
        new["authorization"]["registrationEndpoint"] = "https://oauth.example.invalid/register"
        self.assertEqual(2, len(self.compare(old, new, module.REVIEW)))

    def test_additional_registration_profile_needs_interoperability_review(self):
        old, new = contract(), contract()
        new["registrationProfiles"] = {"chatgpt-cimd": {"tokenAuthenticationMethods": ["private_key_jwt"]}}
        self.compare(old, new, module.REVIEW)
        self.compare(new, old, module.BREAKING)
        changed = copy.deepcopy(new)
        changed["registrationProfiles"]["chatgpt-cimd"]["tokenAuthenticationMethods"] = []
        self.compare(new, changed, module.BREAKING)

    def test_added_optional_property_on_previously_open_input_requires_review(self):
        old, new = contract(), contract()
        old["tools"][0]["inputSchema"]["additionalProperties"] = True
        new["tools"][0]["inputSchema"]["additionalProperties"] = True
        new["tools"][0]["inputSchema"]["properties"]["extra"] = {"type": "integer"}
        self.compare(old, new, module.REVIEW)

    def test_declared_transport_route_and_methods_are_compared(self):
        old, new = contract(), contract()
        old.update(declaredMcpRoute="/mcp", declaredMcpMethods=["post"])
        new.update(declaredMcpRoute="/mcp-v2", declaredMcpMethods=["get"])
        result = self.compare(old, new, module.BREAKING)
        self.assertTrue(any(x["path"] == "/declaredMcpRoute" for x in result))
        self.assertTrue(any(x["path"] == "/declaredMcpMethods/post" for x in result))
        new.update(declaredMcpRoute="/mcp", declaredMcpMethods=["get","post"])
        self.compare(old, new, module.REVIEW)

    def test_endpoint_and_refresh_capability_change_breaks(self):
        old, new = contract(), contract()
        new["authorization"]["tokenEndpoint"] = "/oauth/new-token"
        new["authorization"]["grantTypes"].remove("refresh_token")
        self.assertEqual(2, len(self.compare(old, new, module.BREAKING)))

    def test_duplicate_and_unknown_scope_grants_refuse_to_classify(self):
        old, new = contract(), contract()
        new["tools"][0]["grantOptions"] = [[READ, "unexpected"]]
        with self.assertRaises(ValueError):
            module.Comparison().compare(old, new)
        new = contract()
        new["tools"].append(copy.deepcopy(new["tools"][0]))
        with self.assertRaises(ValueError):
            module.Comparison().compare(old, new)

    def test_reusable_workflow_exports_exact_report_provenance(self):
        workflow=(Path(__file__).resolve().parents[1]/".github/workflows/mcp-release-compatibility.yml").read_text()
        self.assertIn("workflow_call:",workflow)
        self.assertIn("candidate_revision:",workflow)
        self.assertIn("baseline_revision:",workflow)
        self.assertIn("git merge-base --is-ancestor",workflow)
        self.assertIn("report.get('oldRevision')",workflow)
        self.assertIn("report.get('newRevision')",workflow)
        self.assertIn("hashlib.sha256(raw).hexdigest()",workflow)
        self.assertIn("jobs.compare.outputs.classification",workflow)
        self.assertIn("jobs.compare.outputs.report_sha256",workflow)
        self.assertNotIn("secrets.",workflow)
        self.assertNotIn("id-token:",workflow)

    def test_boolean_constraint_directions(self):
        old, new = contract(), contract()
        old["tools"][0]["inputSchema"]["properties"]["filter"] = True
        new["tools"][0]["inputSchema"]["properties"]["filter"] = False
        self.compare(old, new, module.BREAKING)
        self.compare(new, old, module.COMPATIBLE)


if __name__ == "__main__":
    unittest.main()
