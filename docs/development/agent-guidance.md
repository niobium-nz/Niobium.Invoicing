# How agents find and enforce design decisions

Use these three mechanisms together for design, coding and review. [Root instructions](../../AGENTS.md) apply throughout the repository.

<a id="rule-documentation"></a>

<!-- rule:documentation -->
Keep one current rule in its owning guide. Route task phrases, symbols, code and test paths to that rule. Identify the decision, invariant and regression check before editing. Reconcile superseded instructions and XML comments when behavior changes. Regenerate the task table and hook configuration, then run the documentation checks.
<!-- /rule -->

## 1. Bring the relevant rules into the task

Start Codex in this checkout. At startup and on resume, verify the target branch, revision and local changes. Include the applicable rule IDs, test paths and unresolved discrepancies in delegated work. The receiving agent should repeat the lookup against its own checkout. Do not assume the parent session's files or permissions followed it.

Run these from the repository root. Use task wording without credentials or business data.

```sh
python3 scripts/doc_context.py --task "Retry an MCP invoice after a timeout"
python3 scripts/doc_context.py src/Niobium.Invoicing.Contracts/IssueInvoiceRequest.cs
python3 scripts/doc_context.py --task "Reverse a payment" src/Niobium.Invoicing.Core/Domains/InvoiceLifecycle.cs
git diff --name-only --relative HEAD
```

Before the first edit, state the rule you will preserve, the symbols it affects and the regression check. Repeat for newly affected areas, including tests. For example, a full payment reversal must leave cancellation blocked. Inspect [the payment regression](../../src/Niobium.Invoicing.Core.Tests/Payments/InvoicePaymentDomainTests.cs) before proposing a balance-based eligibility change.

### Automatic local context

On supported [Codex clients](https://developers.openai.com/codex/hooks/), review [the project hooks](../../.codex/hooks.json), [the lookup](../../scripts/doc_context.py) and [the catalog](../routes.json) before trusting this project and the hooks through the client's normal controls. In the CLI use `/hooks`. The commands require Git, a POSIX shell and Python 3.10 or newer. Recheck trust when definitions change. No automatic trust, user configuration or external service is required by the lookup.

- `UserPromptSubmit` matches task words before planning. `PreToolUse` reads only the file headers of `apply_patch` edits, including moves. It can remind the agent about newly affected rules. It does not block edits or intercept shell writes.
- The lookup matches whole normalized phrases, guide and test paths, and case-insensitive repository globs. In these globs `*` spans directories. Results combine across projects. The hook limits output and names any remaining matches. The CLI prints the full set.
- Input stays local. No prompt, path supplied by the user or patch body is echoed into the guidance. Only catalog entries and marked guide paragraphs contribute rule text. The hook checks the approved script and guidance fingerprints. A mismatch requires review and regeneration.
- [Codex project guidance](https://developers.openai.com/codex/guides/agents-md/) loads along the launch path. Opening a file elsewhere is insufficient. On cloud, Windows, other clients or sessions without trusted hooks, use the CLI explicitly or pass its output in the task launcher. If the lookup fails, gives no match or misses a topic, use the [task index](../README.md) and inspect the owning source and tests directly.

## 2. Keep one current authority for each rule

The [decision register](../decisions-and-risks.md) records intent and supersession. R numbers are product requirements, Q numbers are owner decisions, B numbers track delivery and U numbers track uncertainties. Cite the individual item for a multi-part decision such as Q28. Code and regression tests establish behavior for this checkout. A receipt describes only the named revision, tier and check. A proposal, past permission or historical result cannot authorize a new operation.

If intent and implementation disagree, identify both sources. Preserve unrelated work and resolve the affected decision before changing behavior. Keep the historical record intact and mark the superseded clause with its replacement. Update the owning guide, relevant XML summaries and examples together. Keep old links valid and check readers that parse filenames or headings. Preserve the original research plan and evidence as historical material outside default retrieval.

<a id="rule-fixtures"></a>

<!-- rule:fixtures -->
The Legacy, LegacyLifecycleV1 and LegacyLifecycleV2 test directories preserve prior writers and their provenance. Use the fixture README for its exact revision. Do not copy obsolete behavior into current code or modernize the control when changing the new writer. Verify both rejection and backward compatibility with the mixed-version tests.
<!-- /rule -->

For a new rule, add one short paragraph in its current guide between a standalone opening marker such as `<!-- rule:example -->` and a standalone `<!-- /rule -->`. Use a unique lowercase ID. Place an explicit matching anchor such as `<a id="rule-example"></a>` on its own line above the block. Include the governing decision and the boundary the agent must preserve. Review the paragraph as instruction text. Add an entry to [routes.json](../routes.json) with the guide relative to docs, task terms, any related decision IDs (for example `Q28-3` for Q28 item 3), source globs and explicit repository-relative regression test paths. Add an ordinary-language and a path example to the routing tests. Keep the generated table free of duplicate policy text.

## 3. Check the rules in CI

[The normal build](../../.github/workflows/azure-deploy.yml) discovers [documentation checks](../../scripts/test_documentation.py) after the Release builds. These validate the catalog, instruction fingerprints, task index, relative links, active guidance, representative matches and compiled contract tables. Every C# source, project, Python or CommonJS script, PowerShell file, Bicep file and YAML workflow covered by the routing test must match at least one current guide. For new files, choose a meaningful owner and confirm the rule in the lookup before widening a glob. A reader must still review business semantics. Add an executable behavior test for every costly regression. Never substitute a lookup test for a business test.

```sh
python3 scripts/generate_docs.py
dotnet build Niobium.Invoicing.slnx --configuration Release --no-restore --nologo
python3 scripts/generate_docs.py --contracts
python3 -m unittest discover -s scripts -p test_documentation.py
git diff --check
```

The build requires [restored dependencies](../configuration-and-development.md). Regenerate compiled facts when public interfaces, grants or dependencies change. Inspect the diff, including generated hooks, before trusting or submitting it. A missing Release build prevents the compiled check. Both exporters run locally with synthetic data. Never insert private deployment receipts, credentials or runtime customer data.

Test new routes from a clean root session, a nested working directory, after resume and through delegation. Check that the rule and a real regression test appear before an edit. Include unrelated tasks as negative controls. When an agent misses a decision, fix its routing or authority and add the failing scenario to the suite. In a [protected activation](../reviewed-release-activation.md), land related documentation in the preparation change so the exact activation diff remains valid.
