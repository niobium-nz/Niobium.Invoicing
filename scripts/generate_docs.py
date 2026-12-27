"""Generate the agent entry points and, on request, the compiled interface reference."""
import argparse
import json
import os
import subprocess
import tempfile
from pathlib import Path
from xml.etree import ElementTree

from doc_context import ROOT, catalog, fingerprint

INDEX = ROOT / "docs/README.md"
HOOKS = ROOT / ".codex/hooks.json"
REFERENCE = ROOT / "docs/interfaces/release-contracts.md"
PROJECT = "Niobium.Invoicing."


def rule_link(rule, prefix=""):
    return f"[{rule['title']}]({prefix}{rule['guide']}#rule-{rule['id']})"


def root_instructions(routes):
    path = ROOT / "AGENTS.md"
    before, rest = path.read_text(encoding="utf-8").split("<!-- fallback -->")
    _, after = rest.split("<!-- /fallback -->")
    by_id = {r["id"]: r for r in routes}
    links = [rule_link(by_id[key], "docs/") for key in ("issue", "cancellation", "placement", "review")]
    return path, before + "<!-- fallback -->\n" + " · ".join(links) + "\n<!-- /fallback -->" + after


def task_index(routes):
    before, rest = INDEX.read_text(encoding="utf-8").split("<!-- tasks -->")
    _, after = rest.split("<!-- /tasks -->")
    rows = ["| Task | Rule | Related decisions | First regression check |", "| --- | --- | --- | --- |"]
    for rule in routes:
        first = rule["tests"][0]
        refs = []
        for key in rule.get("decisions", []):
            owner = "product" if key.startswith("R") else "decisions-and-risks"
            refs.append(f"[{key}]({owner}.md#{key.lower()})")
        rows.append(f"| {rule_link(rule)} | `{rule['id']}` | {', '.join(refs)} | "
                    f"[{Path(first).name}](../{first}) |")
    return before + "<!-- tasks -->\n" + "\n".join(rows) + "\n<!-- /tasks -->" + after


def hook_config(routes):
    # Trust must be renewed when either the executable or injected text changes.
    blob = subprocess.check_output(["git", "hash-object", "--no-filters", "scripts/doc_context.py"],
                                   cwd=ROOT, text=True).strip()
    command = ('root=$(git rev-parse --show-toplevel) && runner="$root/scripts/doc_context.py" && '
               f'test "$(git hash-object --no-filters "$runner")" = {blob} && '
               f'python3 -I -S -B "$runner" --hook {fingerprint(routes)}')
    handlers = [{"type": "command", "command": command, "timeout": 5}]
    config = {"description": "Local Invoicing design reminders. Review scripts/doc_context.py and the routed rules.",
              "hooks": {"UserPromptSubmit": [{"hooks": handlers}],
                        "PreToolUse": [{"matcher": "^apply_patch$", "hooks": handlers}]}}
    return json.dumps(config, indent=2) + "\n"


def project(name):
    return ROOT / "src" / (PROJECT + name)


def export_contracts():
    # Use the same compiled descriptors as the release pipeline, in fresh private files.
    tests = project("Integration.Tests")
    with tempfile.TemporaryDirectory() as folder:
        mcp, app = (Path(folder).resolve() / f for f in ("mcp.json", "app.json"))
        env = dict(os.environ, TEST_MCP_RELEASE_CONTRACT=str(mcp), APPLICATION_RELEASE_CONTRACT_OUTPUT=str(app))
        subprocess.run(["dotnet", "test", "--project", str(tests / (tests.name + ".csproj")),
                        "--configuration", "Release", "--no-build", "--no-restore", "--filter",
                        "FullyQualifiedName~McpReleaseContractTests.Export_actual_MCP_release_contract|"
                        "FullyQualifiedName~ApplicationReleaseContractTests.Export_actual_application_release_contract"],
                       cwd=ROOT, env=env, check=True, timeout=120)
        return json.loads(mcp.read_bytes()), json.loads(app.read_bytes())


def package_rows():
    direct = {}
    for name in ("Contracts", "Core", "Server"):
        folder = project(name)
        tree = ElementTree.parse(folder / (folder.name + ".csproj"))
        for item in tree.findall(".//PackageReference"):
            package = item.get("Include", "")
            if package.startswith("Niobium."):
                direct.setdefault(package, []).append(f"{name} {item.attrib['Version']}")
    assets = json.loads((project("Server") / "obj/project.assets.json").read_bytes())
    resolved = dict(key.split("/") for key, value in assets["libraries"].items()
                    if key.startswith("Niobium.") and value["type"] == "package")
    for name in sorted(direct.keys() | resolved.keys()):
        yield f"| {name} | {', '.join(direct.get(name, [])) or 'Transitive'} | {resolved.get(name, 'Absent')} |"


def reference(app):
    metadata = project("Server") / "bin/Release/net10.0/functions.metadata"
    triggers = {f["name"]: next(b for b in f["bindings"] if b["type"].endswith("Trigger"))
                for f in json.loads(metadata.read_bytes())}
    if set(triggers) != {f["name"] for f in app["functions"]}:
        raise ValueError("Rebuild the solution. Worker metadata and application capabilities disagree.")
    lines = ["# Compiled interface inventory", "",
             "Generated by [generate_docs.py](../../scripts/generate_docs.py) from the Release build. "
             "These are source contracts. Use [API semantics](../api-and-messaging.md), "
             "[MCP grants](../mcp-workflow-authorization.md) and the relevant deployment evidence "
             "to assess access and availability.", "",
             "## Functions", "", "Host access and application authorization are separate checks.", "",
             "| Function | Trigger | Host access | Application authority | Semantic revision |",
             "| --- | --- | --- | --- | --- |"]
    for f in sorted(app["functions"], key=lambda x: x["name"]):
        binding = triggers[f["name"]]
        if binding["type"] == "httpTrigger":
            trigger = ", ".join(m.upper() for m in sorted(binding["methods"])) + " /" + binding["route"]
        elif binding["type"] == "serviceBusTrigger":
            trigger = "Queue " + binding["queueName"]
        elif binding["type"] == "timerTrigger":
            trigger = "Timer " + binding["schedule"]
        else:
            raise ValueError("Unclassified binding")
        lines.append(f"| `{f['name']}` | `{trigger}` | {binding.get('authLevel', 'Internal')} | "
                     f"`{f['authority']}` | {f['semanticsVersion']} |")
    lines.extend(["", "## Outbound messages", ""])
    for msg in sorted(app["outbound"], key=lambda x: x["name"]):
        lines.append(f"- `{msg['name']}` to `{msg['queue']}` as `{msg['authority']}`, revision {msg['semanticsVersion']}")
    lines.extend(["", "## Niobium packages", "", "For source pins see [Niobium integration](../niobium-integration.md).",
                  "", "| Package | Direct references | Server resolution |", "| --- | --- | --- |", *package_rows()])
    return "\n".join(lines) + "\n"


def permission_table(mcp):
    groups = {}
    base = "invoicing.mcp.read"
    for tool in mcp["tools"]:
        for grant in tool["grantOptions"]:
            if base not in grant:
                raise ValueError("New MCP permission model requires review")
            groups.setdefault(tuple(sorted(set(grant) - {base})), []).append(tool["name"])
    rows = [f"| Scope requested in addition to `{base}` | Tools enabled |", "| --- | --- |"]
    for grants, tools in sorted(groups.items()):
        scopes = " + ".join(f"`{name}`" for name in grants) or "None"
        names = ", ".join(f"`{tool}`" for tool in sorted(tools))
        rows.append(f"| {scopes} | {names} |")
    return "\n".join(rows)


def grants_page(mcp):
    path = ROOT / "docs/mcp-workflow-authorization.md"
    before, rest = path.read_text(encoding="utf-8").split("<!-- grants -->")
    _, after = rest.split("<!-- /grants -->")
    return path, before + "<!-- grants -->\n" + permission_table(mcp) + "\n<!-- /grants -->" + after


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--contracts", action="store_true", help="Refresh grants and interfaces from a restored Release build")
    args = parser.parse_args()
    routes = catalog()
    outputs = [root_instructions(routes), (INDEX, task_index(routes)), (HOOKS, hook_config(routes))]
    if args.contracts:
        mcp, app = export_contracts()
        outputs.extend([(REFERENCE, reference(app)), grants_page(mcp)])
    for path, content in outputs:
        path.write_text(content, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
