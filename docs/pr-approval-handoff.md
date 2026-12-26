# PR review and approval handoff

The owner restored PR-only delivery on 26 December 2026 (Pacific/Auckland)
and selected independent agent-driven review on behalf of `5he11` rather than
native automatic Codex as its required executor. This supersedes temporary
direct-main/no-review allowances and the prior native-only wording. The protected
GitHub review, TEST and CI requirements are unchanged.

## Responsibilities

| Role | Responsibility |
| --- | --- |
| Implementation agent (normally `niobium-nz`) | Implement, test, create/reuse the PR, request `5he11`, hand off to an independent reviewer, monitor findings, fix issues, merge after approval, verify production/package results |
| Separate review agent, acting through authorized `5he11` connection | Independently review the exact PR/source/evidence and make a genuine formal GitHub decision; record actual model and reasoning effort |
| Native Codex automatic review, if present | Supplementary code/security findings; not the required review executor and never a substitute for independent formal approval |

## Required handoff

1. Follow the delivery guide: verify the exact feature commit, including actual
   TEST deployment, candidate integration and the independently pinned-main
   deployed integration suite, then create or reuse a ready PR to `main`.
   Make changes on a feature branch, including docs and configuration; never
   push directly to main. Request `5he11` using the normal authorized author
   `niobium-nz` and verify the assignment.
2. Explicitly start or reuse a genuinely separate review agent. Send the exact
   repository/PR, current head and base, actual test/deployment receipts, source
   location, and open concerns. A GitHub reviewer request does not invoke that
   independent agent. Do not give it a predetermined verdict. Use GPT-6.2 Astra
   with Ultra reasoning as the normal reviewer configuration; record the actual
   model and reasoning effort in the formal review, and report if the designated
   model or genuine reviewer connection is unavailable. Do not silently label a
   different model as the requested one.
3. The independent reviewer inspects the actual change, relevant source,
   correctness/security, test evidence, and unresolved findings. It may begin
   inspection while CI runs, but must not approve before the exact required
   checks complete. Verify the authenticated authorized connection actually
   belongs to `5he11` and is distinct from the author. Submit formal
   `APPROVE` only if independently warranted, or `REQUEST_CHANGES` with
   concrete issues. Record actual model/effort and reviewed head, then verify
   the review author, state, exact commit and any open concerns in GitHub.
4. The implementation agent addresses findings and repeats required
   tests/review after each changed head. Supplementary native or human
   findings must be considered when present, but native review is not a
   required separate executor. A private source review, reviewer request,
   clean comment, reaction, passing run or previous-head approval is not
   formal approval.
5. With genuinely independent exact-head approval and every required check
   recorded, verify resolved threads, current main ancestry, tested merge
   content and exact active TEST deployment. Use normal protected expected-head
   merge without another routine owner approval. Verify the resulting merged
   tree, production deployment, read-only tests and package results through
   terminal success; investigate failures through the same reviewed process.

The implementation agent must never submit its own verdict through the
reviewer account or tell the reviewer to rubber-stamp the change. GitHub's
existing protection and required one formal review remain intact. Do not
change protection rules, fabricate status/approval or authorize unrelated
production actions as a consequence of this process.

## Continuation and actual blockers

Pending review, fixes or deployment are work in progress. Keep exact
PR/head, relevant review receipt, test evidence and next action recorded.
Continue independent authorized work where possible. Report a real blocker
with evidence: unavailable genuine reviewer permission/connection/model,
failed required checks or unresolved business decision. Do not ask the
owner to repeat standing routine authority. Production business-data
mutations, historical migrations and unrelated notifications still require
their applicable distinct authorization.
