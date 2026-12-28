"""Compare two synthetic MCP discovery contracts without mutating any OAuth grant."""

import argparse
from decimal import Decimal, InvalidOperation
import json
import math
import re
from pathlib import Path

COMPATIBLE = "compatible"
REVIEW = "review_required"
BREAKING = "breaking"
DESCRIPTIVE = {"title", "description", "$comment", "examples", "externalDocs"}
SCHEMA_MAPS = {"properties", "patternProperties", "$defs", "definitions", "dependentSchemas"}
SCHEMA_SINGLE = {"items", "additionalProperties", "additionalItems", "contains", "propertyNames",
                 "not", "if", "then", "else", "unevaluatedProperties", "unevaluatedItems"}
SCHEMA_ARRAYS = {"allOf", "anyOf", "oneOf", "prefixItems"}
LOWER = {"minimum", "exclusiveMinimum", "minLength", "minItems", "minProperties"}
UPPER = {"maximum", "exclusiveMaximum", "maxLength", "maxItems", "maxProperties"}
NUMERIC_BOUNDS = LOWER | UPPER | {"minContains", "maxContains"}
ALL_TYPES = {"object", "array", "string", "integer", "noninteger-number", "boolean", "null"}


def exact_number(value):
    """Return the JSON numeric value without a binary-float comparison."""
    if type(value) is Decimal:
        result = value
    elif type(value) is int:
        result = Decimal(value)
    elif type(value) is float and math.isfinite(value):
        # Python-only callers/tests may supply a float; use the JSON numeric
        # spelling it would serialize, not the underlying binary approximation.
        result = Decimal(str(value))
    else:
        raise ValueError("Invalid JSON number.")
    if not result.is_finite():
        raise ValueError("Invalid JSON number.")
    return result


def parse_decimal(value):
    try:
        return exact_number(Decimal(value))
    except (InvalidOperation, ValueError, OverflowError):
        raise ValueError("Invalid JSON number.") from None


def bound_number(key, value):
    number = exact_number(value)
    if key not in {"minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum"}:
        # Collection/string counts are nonnegative mathematical integers.
        # Inspect coefficient/exponent without context rounding or expansion.
        _, digits, exponent = number.as_tuple()
        if number < 0 or (not number.is_zero() and exponent < 0
                          and (-exponent > len(digits) or any(digits[exponent:]))):
            raise ValueError("Invalid JSON Schema count bound.")
    return number


def ordered_json(value):
    # Canonical comparison key for JSON Schema values. Equal mathematical
    # numbers (including 1, 1.0, 1e0 and signed zero) share a key, whereas
    # booleans, strings and numbers remain distinct. Do not normalize using
    # Decimal's ambient precision context or expand an extreme exponent.
    if type(value) in (int, float, Decimal):
        number = exact_number(value)
        if number.is_zero():
            return "0"
        sign, digits, exponent = number.as_tuple()
        coefficient = "".join(str(digit) for digit in digits)
        shortened = coefficient.rstrip("0")
        exponent += len(coefficient) - len(shortened)
        return ("-" if sign else "") + shortened + ("e" + str(exponent) if exponent else "")
    if isinstance(value, list):
        return "[" + ",".join(ordered_json(item) for item in value) + "]"
    if isinstance(value, dict):
        if not all(type(key) is str for key in value):
            raise ValueError("Invalid JSON object key.")
        return "{" + ",".join(ordered_json(key) + ":" + ordered_json(value[key])
                              for key in sorted(value)) + "}"
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False, allow_nan=False)


def canonical_schema(value):
    if isinstance(value, bool) or value is None:
        return value
    if not isinstance(value, dict):
        raise ValueError("Schema must be an object or boolean.")
    result = {}
    for key, item in value.items():
        if key in DESCRIPTIVE:
            continue
        if key in SCHEMA_MAPS and isinstance(item, dict):
            result[key] = {name: canonical_schema(schema) for name, schema in item.items()}
        elif key in SCHEMA_SINGLE and isinstance(item, (dict, bool)):
            result[key] = canonical_schema(item)
        elif key in SCHEMA_ARRAYS and isinstance(item, list):
            schemas = [canonical_schema(schema) for schema in item]
            result[key] = schemas if key == "prefixItems" else sorted(schemas, key=ordered_json)
        elif key in {"required", "enum", "type"} and isinstance(item, list):
            result[key] = sorted(item, key=ordered_json)
        else:
            result[key] = item
    return result


def pointer(path, name):
    return path + "/" + str(name).replace("~", "~0").replace("/", "~1")


def invalid_numeric_bound_paths(schema, path):
    """Inspect actual schema positions, independently of equality and direction.

    Instance data under enum, const, default, and descriptive annotations are
    not schema positions. Legacy tuple items and schema-valued dependencies
    are inspected for malformed bounds without otherwise classifying them.
    """
    if not isinstance(schema, dict):
        return
    for key in sorted(schema.keys() & NUMERIC_BOUNDS):
        try:
            bound_number(key, schema[key])
        except ValueError:
            yield pointer(path, key)
    for key in sorted(schema.keys() & (SCHEMA_MAPS | {"dependencies"})):
        children = schema[key]
        if isinstance(children, dict):
            for name, child in children.items():
                yield from invalid_numeric_bound_paths(child, pointer(pointer(path, key), name))
    for key in sorted(schema.keys() & SCHEMA_SINGLE):
        child = schema[key]
        if key == "items" and isinstance(child, list):
            for index, member in enumerate(child):
                yield from invalid_numeric_bound_paths(member, pointer(pointer(path, key), index))
        else:
            yield from invalid_numeric_bound_paths(child, pointer(path, key))
    for key in sorted(schema.keys() & SCHEMA_ARRAYS):
        children = schema[key]
        if isinstance(children, list):
            for index, child in enumerate(children):
                yield from invalid_numeric_bound_paths(child, pointer(pointer(path, key), index))


def strings(value, name):
    if not isinstance(value, list) or not all(isinstance(item, str) and item for item in value):
        raise ValueError(f"Invalid {name}.")
    if len(set(value)) != len(value):
        raise ValueError(f"Duplicate {name}.")
    return set(value)


def tool_index(contract):
    if not isinstance(contract, dict) or type(contract.get("formatVersion")) is not int or contract.get("formatVersion") != 1:
        raise ValueError("Unsupported MCP release contract format.")
    scopes = strings(contract.get("scopes"), "permission scopes")
    if not scopes or not isinstance(contract.get("authorization"), dict):
        raise ValueError("Missing OAuth release contract.")
    if not isinstance(contract.get("tools"), list) or not contract["tools"]:
        raise ValueError("Missing discovered tools.")
    tools = {}
    for tool in contract["tools"]:
        name = tool.get("name") if isinstance(tool, dict) else None
        if not isinstance(name, str) or not name or name in tools:
            raise ValueError("Missing or duplicate tool name.")
        if not isinstance(tool.get("inputSchema"), dict):
            raise ValueError(f"Missing input schema for {name}.")
        choices = tool.get("grantOptions")
        if not isinstance(choices, list) or not choices:
            raise ValueError(f"Missing grants for {name}.")
        options = [strings(choice, f"{name} grants") for choice in choices]
        if any(not option or not option <= scopes for option in options):
            raise ValueError(f"Unknown/empty grants for {name}.")
        if len({frozenset(option) for option in options}) != len(options):
            raise ValueError(f"Duplicate grants for {name}.")
        tools[name] = (tool, options)
    return scopes, tools


class Comparison:
    def __init__(self):
        self.changes = []
        self.invalid_bounds = set()

    def validate_numeric_bounds(self, before, after, path):
        # Validate both original schema trees, including unchanged and newly
        # introduced/removed subtrees. A report must not claim compatibility
        # merely because both contracts contain the same malformed bound.
        invalid = set(invalid_numeric_bound_paths(before, path)) | set(invalid_numeric_bound_paths(after, path))
        for field in sorted(invalid - self.invalid_bounds):
            self.note(REVIEW, field, "Malformed numeric schema bound; prove compatibility")
        self.invalid_bounds.update(invalid)

    def note(self, level, path, reason):
        self.changes.append({"classification": level, "path": path, "reason": reason})

    def relation(self, old_subset_new, new_subset_old, path, direction, label):
        if old_subset_new and new_subset_old:
            return
        allowed = old_subset_new if direction == "input" else new_subset_old
        self.note(COMPATIBLE if allowed else BREAKING, path,
                  label + (" remains compatible" if allowed else " changes the accepted/emitted value set incompatibly"))

    def schema(self, before, after, path, direction):
        self.validate_numeric_bounds(before, after, path)
        self.compare_schema(before, after, path, direction)

    def compare_schema(self, before, after, path, direction):
        before, after = canonical_schema(before), canonical_schema(after)
        if ordered_json(before) == ordered_json(after):
            return
        if before is None or after is None:
            self.note(REVIEW if before is None else BREAKING, path,
                      "Structured schema introduced" if before is None else "Structured schema removed")
            return
        if isinstance(before, bool) or isinstance(after, bool):
            # Only the unconstrained and impossible Boolean forms have a simple relation.
            def form(value):
                return {} if value is True else value
            before, after = form(before), form(after)
            if before is False or after is False:
                self.relation(before is False or after is not False,
                              after is False or before is not False, path, direction, "Boolean schema")
                return
        # Keyword interactions can invalidate a locally monotonic change even
        # when the complex keyword itself is byte-identical. Examples: a new
        # explicit property is evaluated together with patternProperties;
        # contains defaults minContains to 1, not an unconstrained lower
        # bound. Do not claim automatic subsumption in a changed complex
        # context (including unknown future dialect keywords). Unchanged
        # schemas and purely descriptive edits returned above.
        simple = {"type", "enum", "const", "required", "properties", "items", "additionalProperties"} | LOWER | UPPER
        complex_context = (before.keys() | after.keys()) - simple
        if complex_context:
            for key in sorted(complex_context):
                field = pointer(path, key)
                if field not in self.invalid_bounds:
                    self.note(REVIEW, field,
                              "Complex constraint or semantic metadata in a changed schema; prove directional compatibility")
            return

        def types(value):
            raw = value.get("type")
            if raw is None:
                return set(ALL_TYPES)
            values = {raw} if isinstance(raw, str) else set(raw)
            if "number" in values:
                values.remove("number")
                values.update({"integer", "noninteger-number"})
            if not values <= ALL_TYPES:
                raise ValueError("Unknown JSON Schema type.")
            return values
        a, b = types(before), types(after)
        self.relation(a <= b, b <= a, pointer(path, "type"), direction, "Type")
        for key in ("enum", "const"):
            if ordered_json(before.get(key)) == ordered_json(after.get(key)) and (key in before) == (key in after):
                continue
            def values(obj):
                if key not in obj:
                    return None
                return {ordered_json(obj[key])} if key == "const" else {ordered_json(item) for item in obj[key]}
            a, b = values(before), values(after)
            self.relation(b is None or a is not None and a <= b,
                          a is None or b is not None and b <= a, pointer(path, key), direction, key)
        req_a, req_b = set(before.get("required", [])), set(after.get("required", []))
        for name in sorted(req_b - req_a):
            self.note(BREAKING if direction == "input" else COMPATIBLE, pointer(pointer(path, "required"), name),
                      "Property newly required")
        for name in sorted(req_a - req_b):
            self.note(COMPATIBLE if direction == "input" else BREAKING, pointer(pointer(path, "required"), name),
                      "Property no longer required")
        prop_a, prop_b = before.get("properties", {}), after.get("properties", {})
        for name in sorted(prop_a.keys() - prop_b.keys()):
            self.note(BREAKING, pointer(pointer(path, "properties"), name), "Declared property removed")
        for name in sorted(prop_b.keys() - prop_a.keys()):
            old_extra = before.get("additionalProperties", True)
            incompatible = (direction == "input" and name in req_b
                            or direction == "output" and old_extra is not True)
            # If old clients could already submit an undeclared key, a newly
            # described optional field may constrain those previous values.
            inspect = direction == "input" and not incompatible and old_extra is not False
            field = pointer(pointer(path, "properties"), name)
            self.note(BREAKING if incompatible else REVIEW if inspect else COMPATIBLE, field,
                      "Declared property added" + ("; conflicts with previous client contract" if incompatible
                      else "; previously unconstrained/extra input may now be interpreted differently" if inspect else ""))
        for name in sorted(prop_a.keys() & prop_b.keys()):
            self.compare_schema(prop_a[name], prop_b[name], pointer(pointer(path, "properties"), name), direction)

        # The absent additionalProperties and items keywords have unconstrained defaults.
        for key in ("items", "additionalProperties"):
            a, b = before.get(key, True), after.get(key, True)
            if ordered_json(a) == ordered_json(b):
                continue
            if isinstance(a, (dict, bool)) and isinstance(b, (dict, bool)):
                self.compare_schema(a, b, pointer(path, key), direction)
            else:
                self.note(REVIEW, pointer(path, key), "Tuple or complex shape changed; prove compatibility")
        for key in sorted(LOWER | UPPER):
            try:
                # Missing is the unconstrained default. Explicit null or
                # booleans are not numeric bounds, even where Python equality
                # would coerce them to an integer or confuse null with absence.
                a = bound_number(key, before[key]) if key in before else None
                b = bound_number(key, after[key]) if key in after else None
            except ValueError:
                # Already recorded once by the original-tree validation pass.
                # Do not assert a directional relation for malformed bounds.
                continue
            if a == b:
                continue
            if key in LOWER:
                self.relation(b is None or a is not None and a >= b,
                              a is None or b is not None and b >= a, pointer(path, key), direction, key)
            else:
                self.relation(b is None or a is not None and a <= b,
                              a is None or b is not None and b <= a, pointer(path, key), direction, key)

    def authorization(self, before, after, root):
        if not isinstance(before, dict) or not isinstance(after, dict):
            raise ValueError("Invalid OAuth metadata profile.")
        for name in sorted(before.keys() | after.keys()):
            a, b = before.get(name), after.get(name)
            if a == b:
                continue
            path = pointer(root, name)
            if isinstance(a, list) and isinstance(b, list):
                for value in sorted(set(a) - set(b)):
                    self.note(BREAKING, pointer(path, value), "Previously supported OAuth capability removed")
                for value in sorted(set(b) - set(a)):
                    self.note(COMPATIBLE, pointer(path, value), "OAuth capability added")
            elif a is None and b is not None or a is False and b is True:
                registration_change = name in {"registrationEndpoint", "clientIdMetadataDocumentSupported"}
                self.note(REVIEW if registration_change else COMPATIBLE, path,
                          "New OAuth client-registration mode; verify existing installation and first-time connection"
                          if registration_change else "OAuth capability introduced")
            else:
                self.note(BREAKING, path, "Existing OAuth endpoint or metadata capability changed")

    def compare(self, old, new):
        old_scopes, old_tools = tool_index(old)
        new_scopes, new_tools = tool_index(new)
        for name in sorted(old_scopes - new_scopes):
            self.note(BREAKING, pointer("/scopes", name), "Previously supported OAuth permission removed")
        for name in sorted(new_scopes - old_scopes):
            self.note(COMPATIBLE, pointer("/scopes", name), "New optional permission; existing grants are not expanded")
        if old.get("resourcePath") != new.get("resourcePath"):
            self.note(BREAKING, "/resourcePath", "MCP resource path changed")
        if old.get("declaredMcpRoute") != new.get("declaredMcpRoute"):
            self.note(BREAKING, "/declaredMcpRoute", "Declared Functions MCP route changed")
        before_methods = old.get("declaredMcpMethods", [])
        after_methods = new.get("declaredMcpMethods", [])
        for method in sorted(strings(before_methods, "MCP trigger methods") - strings(after_methods, "MCP trigger methods")):
            self.note(BREAKING, pointer("/declaredMcpMethods", method), "Previously declared transport method removed")
        for method in sorted(strings(after_methods, "MCP trigger methods") - strings(before_methods, "MCP trigger methods")):
            self.note(REVIEW, pointer("/declaredMcpMethods", method), "Transport method added; verify behavior and client compatibility")
        self.authorization(old["authorization"], new["authorization"], "/authorization")
        before_profiles, after_profiles = old.get("registrationProfiles", {}), new.get("registrationProfiles", {})
        if not isinstance(before_profiles, dict) or not isinstance(after_profiles, dict):
            raise ValueError("Invalid additional client registration profiles.")
        for name in sorted(before_profiles.keys() - after_profiles.keys()):
            self.note(BREAKING, pointer("/registrationProfiles", name), "Previously supported client registration profile removed")
        for name in sorted(after_profiles.keys() - before_profiles.keys()):
            self.note(REVIEW, pointer("/registrationProfiles", name),
                      "New supported client registration profile; prove first-time connection and existing installation compatibility")
        for name in sorted(before_profiles.keys() & after_profiles.keys()):
            self.authorization(before_profiles[name], after_profiles[name], pointer("/registrationProfiles", name))
        for name in sorted(old_tools.keys() - new_tools.keys()):
            tool, _ = old_tools[name]
            path = pointer("/tools", name)
            self.validate_numeric_bounds(tool["inputSchema"], None, pointer(path, "inputSchema"))
            self.validate_numeric_bounds(tool.get("outputSchema"), None, pointer(path, "outputSchema"))
            self.note(BREAKING, path, "Previously discoverable tool removed")
        for name in sorted(new_tools.keys() - old_tools.keys()):
            tool, options = new_tools[name]
            path = pointer("/tools", name)
            self.validate_numeric_bounds(None, tool["inputSchema"], pointer(path, "inputSchema"))
            self.validate_numeric_bounds(None, tool.get("outputSchema"), pointer(path, "outputSchema"))
            self.note(COMPATIBLE, path, "New tool added")
            if any(option <= old_scopes for option in options):
                self.note(REVIEW, pointer(path, "grantOptions"),
                          "New operation is available to pre-existing consent; confirm unchanged permission meaning and data/side-effect boundary")
        for name in sorted(old_tools.keys() & new_tools.keys()):
            old_tool, old_options = old_tools[name]
            new_tool, new_options = new_tools[name]
            path = pointer("/tools", name)
            for choice in old_options:
                if not any(option <= choice for option in new_options):
                    self.note(BREAKING, pointer(path, "grantOptions"),
                              "Previously sufficient consent no longer permits the tool: " + " ".join(sorted(choice)))
            for choice in new_options:
                if choice <= old_scopes and not any(option <= choice for option in old_options):
                    self.note(REVIEW, pointer(path, "grantOptions"),
                              "Existing consent now permits a previously unavailable operation: " + " ".join(sorted(choice)))
            self.schema(old_tool["inputSchema"], new_tool["inputSchema"], pointer(path, "inputSchema"), "input")
            self.schema(old_tool.get("outputSchema"), new_tool.get("outputSchema"), pointer(path, "outputSchema"), "output")
            old_annotations = {key: value for key, value in (old_tool.get("annotations") or {}).items() if key != "title"}
            new_annotations = {key: value for key, value in (new_tool.get("annotations") or {}).items() if key != "title"}
            if old_annotations != new_annotations:
                self.note(REVIEW, pointer(path, "annotations"), "Tool behavior, side effects or idempotence hints changed")
        levels = {change["classification"] for change in self.changes}
        return BREAKING if BREAKING in levels else REVIEW if REVIEW in levels else COMPATIBLE


def strict_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON key in release contract.")
        result[key] = value
    return result


def read_contract(path):
    if path.stat().st_size > 2 * 1024 * 1024:
        raise ValueError("MCP release contract exceeds diagnostic size limit.")
    # Keep integer fields as integers, but never round JSON fractional or
    # exponent spellings through float before compatibility comparison.
    return json.loads(path.read_text(), object_pairs_hook=strict_object, parse_float=parse_decimal,
                      parse_constant=lambda _: (_ for _ in ()).throw(ValueError("Invalid JSON number.")))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("old", type=Path)
    parser.add_argument("new", type=Path)
    parser.add_argument("--old-revision", required=True)
    parser.add_argument("--new-revision", required=True)
    parser.add_argument("--report", required=True, type=Path)
    parser.add_argument("--summary", required=True, type=Path)
    args = parser.parse_args()
    for revision in (args.old_revision, args.new_revision):
        if not re.fullmatch(r"[a-f0-9]{40}", revision):
            parser.error("Exact source revision SHA is required.")
    comparison = Comparison()
    result = comparison.compare(read_contract(args.old), read_contract(args.new))
    report = {
        "formatVersion": 1, "classification": result, "oldRevision": args.old_revision,
        "newRevision": args.new_revision, "changes": comparison.changes,
        "sessionRevocation": "Not inferred from schema comparison; evaluate actual stored grant against the effective target client configuration.",
    }
    args.report.write_text(json.dumps(report, indent=2) + "\n")
    lines = ["### MCP release contract: " + result, "", f"Base: `{args.old_revision}`", f"Candidate: `{args.new_revision}`", ""]
    if not comparison.changes:
        lines += ["No changes to supported scopes, tool schemas or authorization metadata.", ""]
    for change in comparison.changes[:100]:
        lines.append(f"- **{change['classification']}**: `{change['path']}` — {change['reason']}")
    if len(comparison.changes) > 100:
        lines.append("- Remaining changes are in the full JSON report.")
    lines += ["", report["sessionRevocation"], ""]
    with args.summary.open("a", encoding="utf-8") as summary:
        summary.write("\n".join(lines))
    print("MCP release comparison:", result, f"({len(comparison.changes)} differences)")


if __name__ == "__main__":
    main()
