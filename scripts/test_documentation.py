"""Navigation and actual guidance checks. Run after the normal solution Release build."""
import fnmatch
import json
import os
import re
import subprocess
import unittest
from collections import Counter
from urllib.parse import unquote

import doc_context as context
import generate_docs as generated
from doc_context import ROOT


def tracked():
    paths = subprocess.check_output(
        ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], cwd=ROOT)
    return {p for p in paths.decode().split("\0") if p and (ROOT / p).is_file()}


def anchors(text):
    # Repository guides use ATX headings and explicit IDs for compatibility.
    ids = set(re.findall(r'<a (?:id|name)="([^"]+)"', text))
    for title in re.findall(r"^#{1,6} (.+)$", text, re.M):
        slug = re.sub(r"[^\w -]", "", title.lower().strip()).replace(" ", "-")
        ids.add(slug)
    return ids


class DocumentationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.routes = context.catalog()
        cls.files = tracked()
        cls.docs = {p: (ROOT / p).read_text(encoding="utf-8-sig") for p in cls.files if p.endswith(".md")}

    def test_one_current_source_per_rule_and_real_targets(self):
        blocks = Counter()
        for path, text in self.docs.items():
            entries = context.BLOCK.findall(text)
            self.assertEqual(len(entries), len(re.findall(r"^<!-- rule:", text, re.M)), path)
            self.assertEqual(len(entries), len(re.findall(r"^<!-- /rule -->", text, re.M)), path)
            blocks.update(i for i, _ in entries)
        self.assertEqual(blocks, Counter(rule["id"] for rule in self.routes))
        files = {p.casefold() for p in self.files}
        for rule in self.routes:
            with self.subTest(rule=rule["id"]):
                self.assertEqual(blocks[rule["id"]], 1)
                self.assertTrue(rule["terms"] and rule["paths"] and rule["tests"])
                self.assertIn("docs/" + rule["guide"], self.docs)
                self.assertNotRegex(rule["guide"], r"^(evidence/|discovery/|invoicing-plan|implementation-progress)|-wip\.md$")
                self.assertTrue(10 <= len(rule["rule"].split()) <= 90)
                self.assertNotIn("<!--", rule["rule"])
                for pat in rule["paths"]:
                    self.assertTrue(fnmatch.filter(files, pat.casefold()), pat)
                for path in rule["tests"]:
                    self.assertIn(path, self.files)
                    self.assertRegex(path, r"(Tests\.cs|test_[^/]+\.py|\.test\.cjs)$")

    def test_code_and_workflows_have_a_route(self):
        sources = (".cs", ".csproj", ".py", ".cjs", ".ps1", ".bicep", ".bicepparam", ".yml")
        missing = sorted(p for p in self.files if p.startswith(("src/", "scripts/", "infra/", ".github/workflows/"))
                         and p.endswith(sources) and not context.lookup(self.routes, paths=[p]))
        self.assertEqual([], missing, "Connect new code to a current guide and a real regression check")

    def test_catalog_hooks_and_instruction_budget(self):
        self.assertLessEqual((ROOT / "AGENTS.md").stat().st_size, 8192)
        root, expected = generated.root_instructions(self.routes)
        self.assertEqual(root.read_text(encoding="utf-8"), expected)
        self.assertEqual(generated.INDEX.read_text(encoding="utf-8"), generated.task_index(self.routes),
                         "Run python3 scripts/generate_docs.py")
        self.assertEqual(generated.HOOKS.read_text(encoding="utf-8"), generated.hook_config(self.routes),
                         "Review guidance and regenerate the hook definitions")

    def test_relative_links_and_index_coverage(self):
        headings = {p: anchors(text) for p, text in self.docs.items()}
        index = set()
        for path, text in self.docs.items():
            text = re.sub(r"^```.*?^```", "", text, flags=re.M | re.S)
            for ref in re.findall(r"\]\(([^\s)]+)\)", text):
                if re.match(r"(?:[a-zA-Z]+:|//)", ref):
                    continue
                file, _, fragment = unquote(ref).partition("#")
                target = os.path.normpath(os.path.join(os.path.dirname(path), file)).replace("\\", "/") if file else path
                with self.subTest(path=path, link=ref):
                    self.assertTrue(target in self.files or any(f.startswith(target + "/") for f in self.files),
                                    f"Missing {target}")
                    if fragment and target in headings:
                        self.assertIn(fragment, headings[target])
                if path == "docs/README.md":
                    index.add(target)
        self.assertFalse({p for p in self.docs if p.startswith("docs/")} - index - {"docs/README.md"},
                         "List every guide, plan and archive in docs/README.md")

    def test_compiled_interfaces(self):
        # Both Azure Deployment definitions build the Release solution before unittest discovery.
        mcp, application = generated.export_contracts()
        guide, expected = generated.grants_page(mcp)
        self.assertEqual(guide.read_text(encoding="utf-8"), expected, "Regenerate the MCP grants")
        self.assertEqual(generated.REFERENCE.read_text(encoding="utf-8"), generated.reference(application),
                         "Run python3 scripts/generate_docs.py --contracts")

    def matching(self, task="", *paths):
        return {r["id"] for r in context.lookup(self.routes, task, paths)}

    def test_before_design(self):
        cases = {
            "Save an invoice draft": {"drafts", "mcp"},
            "Modify Invoice.Token on public HTML": {"links", "rendering"},
            "Apply Q28 #3": {"payment", "cancellation"},
            "MCP invoice issuance": {"issue", "mcp", "placement"},
            "Retry an MCP invoice after a timeout": {"issue", "mcp", "placement"},
            "Restore original invoice keys and reject conflicting invoice IDs": {"placement"},
            "Handle an invoice ID collision before creating invoice items": {"placement"},
            "Allow cancellation after a full reversal": {"cancellation", "payment"},
            "Null PaymentInstructions after an edit": {"defaults"},
            "Use a TEST-only SAS setting in the Function App": {"infrastructure", "grants"},
            "Copy invoice fixtures into Notification": {"notification"},
            "Resume the PR approval handoff": {"review"},
            "Change the production fixture": {"production"},
            "Change InvoiceMcpTools.Issue.cs": {"mcp", "issue", "placement"},
            "The queue backlog triggered an alert": {"incidents"},
            "Amend docs/routes.json": {"documentation"},
            "Display verification instructions from explicit verification presentation": {"verification-presentation"},
        }
        for task, expected in cases.items():
            with self.subTest(task=task):
                self.assertLessEqual(expected, self.matching(task))

    def test_related_paths_and_negative_controls(self):
        self.assertIn("verification-presentation", self.matching("", "src/Niobium.Invoicing.Server/InvoiceVerificationPresentation.cs"))
        self.assertIn("verification-presentation", self.matching("", "src/Niobium.Invoicing.Server/OperationsPage/index.html"))
        self.assertIn("owned", self.matching("", "src/Niobium.Invoicing.Core/Flows/InvoiceBrowseFlow.cs"))
        self.assertLessEqual({"links", "replay", "delivery", "notification", "domains"},
                             self.matching("", "src/Niobium.Invoicing.Core/Flows/EmailFlow.cs"))
        self.assertLessEqual({"composition", "placement", "grants"},
                             self.matching("", "src/Niobium.Invoicing.Server/DependencyModule.cs"))
        self.assertLessEqual({"cancellation", "payment"},
                             self.matching("", "src/Niobium.Invoicing.Core.Tests/Payments/InvoicePaymentDomainTests.cs"))
        self.assertEqual(self.matching("", "src/Niobium.Invoicing.Integration.Tests/Legacy/Invoice.cs"), {"fixtures"})
        self.assertNotIn("history", self.matching("OAuthTransactionRetention"))
        self.assertFalse({"issue", "placement"} & self.matching("MCP OAuth issuer"))
        self.assertNotIn("links", self.matching("", "src/Niobium.Invoicing.Server/VisualLinks/InvoiceVisualLinkService.cs"))
        self.assertFalse(self.matching("Edit line endings"))
        self.assertFalse(self.matching("", "docs/evidence/implementation-progress.md"))

    def test_owner_original_item_keys_are_the_current_placement_and_issue_rules(self):
        routes = {rule["id"]: rule for rule in self.routes}
        for key in ("placement", "issue"):
            with self.subTest(rule=key):
                active = routes[key]["rule"].lower()
                self.assertIn("original", active)
                self.assertIn("historical" if key == "placement" else "existing scoped", active)
                self.assertNotRegex(active, r"(?:new mcp invoices always use|reviewed mcp issuance always selects) .*scoped")
        self.assertIn("before header, history or item writes", routes["placement"]["rule"])
        self.assertLessEqual({"placement", "release"}, self.matching("", "scripts/test_restored_storage_contract.py"))
        self.assertIn("testing", self.matching("", "scripts/test_fixture_mutation_admission.py"))
        self.assertLessEqual({"placement", "release", "testing"}, self.matching("", "src/Niobium.Invoicing.Deployment.Tests/RestoredInvoiceAdmissionContract.cs"))
        output = context.hook(self.routes, {"hook_event_name": "UserPromptSubmit", "prompt": "Handle an invoice ID collision"})["hookSpecificOutput"]["additionalContext"]
        self.assertIn("before header, history or item writes", output)
        self.assertNotIn("Reviewed MCP issuance always selects biller-scoped lines", output)

    def test_hook_events_and_privacy(self):
        event = {"hook_event_name": "UserPromptSubmit", "prompt": "issue_invoice sensitive-example"}
        output = context.hook(self.routes, event)["hookSpecificOutput"]
        self.assertEqual(output["hookEventName"], "UserPromptSubmit")
        self.assertIn("same operation UUID", output["additionalContext"])
        self.assertNotIn("sensitive-example", output["additionalContext"])
        patch = "*** Update File: infra/main.bicep\n+payment reversal\n*** Move to: infra/main.bicepparam"
        event = {"hook_event_name": "PreToolUse", "tool_name": "apply_patch", "tool_input": {"command": patch}}
        output = context.hook(self.routes, event)["hookSpecificOutput"]["additionalContext"]
        self.assertIn("[infrastructure]", output)
        self.assertIn("[activation]", output)
        self.assertNotIn("[payment]", output)
        self.assertEqual(context.hook(self.routes, dict(event, tool_name="Bash")), {})
        self.assertEqual(context.hook(self.routes, {"hook_event_name": "UserPromptSubmit", "prompt": "Unrelated"}), {})
        self.assertIn("Also matched", context.render(self.routes, 4800))

    def test_real_command_from_nested_directory(self):
        # Execute the constructed local command only. Never shell out to a command read from the repo config.
        hooks = json.loads(generated.hook_config(self.routes))["hooks"]
        command = hooks["PreToolUse"][0]["hooks"][0]["command"]
        event = {"hook_event_name": "PreToolUse", "tool_name": "apply_patch",
                 "tool_input": {"command": "*** Update File: Niobium.Invoicing.Contracts/IssueInvoiceRequest.cs"}}
        run = subprocess.run(["sh", "-c", command], cwd=ROOT / "src", input=json.dumps(event),
                             text=True, capture_output=True, check=True, timeout=5)
        message = json.loads(run.stdout)["hookSpecificOutput"]["additionalContext"]
        self.assertIn("[defaults]", message)
        self.assertIn("[models]", message)
        self.assertIn("[release]", message)


if __name__ == "__main__":
    unittest.main()
