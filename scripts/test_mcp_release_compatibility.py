import copy
import importlib.util
from pathlib import Path
import unittest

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

    def test_existing_grant_requiring_new_permission_is_breaking(self):
        old, new = contract(), contract()
        new["tools"][0]["grantOptions"] = [[READ, DIRECTORY]]
        self.assertTrue(any("consent" in change["reason"] for change in self.compare(old, new, module.BREAKING)))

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

    def test_boolean_constraint_directions(self):
        old, new = contract(), contract()
        old["tools"][0]["inputSchema"]["properties"]["filter"] = True
        new["tools"][0]["inputSchema"]["properties"]["filter"] = False
        self.compare(old, new, module.BREAKING)
        self.compare(new, old, module.COMPATIBLE)


if __name__ == "__main__":
    unittest.main()
