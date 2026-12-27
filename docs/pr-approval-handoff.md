# PR review and approval handoff

<a id="rule-review"></a>

<!-- rule:review -->
Start independent exhaustive code and security reviews on each candidate push and changed merge context while CI runs. After exact TEST deployment and both suites pass, create or reuse the ready PR and request `5he11`. Require genuine separate formal approval of the current head after required checks. Never self-approve. Monitor merge, production verification and applicable package results to completion.
<!-- /rule -->

The owner restored PR-only delivery on 26 December 2026 (Pacific/Auckland)
and selected independent agent-driven review on behalf of `5he11` rather than
native automatic Codex as its required executor. This supersedes temporary
direct-main/no-review allowances and the prior native-only wording. The protected
GitHub review, TEST and CI requirements are unchanged. Release controllers
also require the recorded designated `5he11` user identity, distinct from the
PR author; another collaborator's positive approval never substitutes for it.
The controller cannot prove a reviewer's runtime model or review coverage from
the username, so the independent handoff and actual evidence remain required.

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
2. On every push of a proposed PR head (including corrections, docs, configuration
   and rebases), explicitly start or reuse a genuinely separate review agent.
   Begin exact source review while tests run; if the ready PR does not yet exist,
   retain the exact revision review and associate it with the PR when opened.
   Send the exact repository/PR, current head and base, available test/deployment
   receipts, source location, and open concerns. Supplement pending test receipts
   as they complete. A GitHub reviewer request does not invoke that
   independent agent. Do not give it a predetermined verdict. Use GPT-6.2 Astra
   with Ultra reasoning as the normal reviewer configuration; record the actual
   model and reasoning effort in the formal review, and report if the designated
   model or genuine reviewer connection is unavailable. Do not silently label a
   different model as the requested one.
3. Perform both exhaustive code review and exhaustive security review of the
   exact base/head. Inspect every changed file and relevant unchanged callers,
   contracts, dependencies, configuration and tests; consider correctness,
   edge cases, regressions, maintainability and operational effects. Separately
   consider applicable identity/authorization, tenant ownership, sensitive-data
   boundaries, secrets and logs, dependency trust, test isolation, workflow
   permissions and deployment/recovery behavior. Check repository instructions
   and relevant trust assumptions, confirm findings from evidence, distinguish
   uncertainty and limitations, and report all material findings rather than
   using only a severe-priority threshold. Record the coverage and both review
   outcomes in the formal decision. Do not approve before exact required checks
   complete. Verify the authenticated authorized connection actually
   belongs to `5he11` and is distinct from the author. Submit formal
   `APPROVE` only if independently warranted, or `REQUEST_CHANGES` with
   concrete issues. Record actual model/effort and reviewed head, then verify
   the review author, state, exact commit and any open concerns in GitHub.
4. The implementation agent addresses findings and repeats required
   tests and both exhaustive reviews after each push or changed merge context.
   Supplementary native or human findings must be considered when present, but native review is not a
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

For reference, [OpenAI's GitHub review guide](https://learn.chatgpt.com/docs/third-party/github)
distinguishes code and deeper security review, and [security review in the SDLC](https://developers.openai.com/blog/building-security-review-into-your-sdlc-with-codex-security)
describes repository-context-informed review. The owner-selected independent
executor applies these disciplines to every push. Native automatic findings
can supplement them, but native reporting priority filters or clean comments
are not evidence of exhaustive review.

## Continuation and actual blockers

Pending review, fixes or deployment are work in progress. Keep exact
PR/head, relevant review receipt, test evidence and next action recorded.
Continue independent authorized work where possible. Report a real blocker
with evidence: unavailable genuine reviewer permission/connection/model,
failed required checks or unresolved business decision. Do not ask the
owner to repeat standing routine authority. Production business-data
mutations, historical migrations and unrelated notifications still require
their applicable distinct authorization.

## Standing delivery scope

On 27 December 2026 NZDT the owner renewed standing permission for routine isolated TEST configuration/deployment/restart, synthetic creation and cleanup, reviewed TEST rollback/return and promotion rehearsal, and needed TEST-only key/reference reconciliation. On 28 December he confirmed ordinary reviewed Invoicing source/PROD publication during this phase needs no separate routine approval. This applies to the documented feature, independent exact code/security review, candidate and pinned-main TEST, current approval/checks, protected merge, applicable ordinary package and read-only PROD verification sequence. It is not approval to intentionally ship a broken change, bypass native checks, deploy stale code, mutate production business data, migrate/delete records, expand permissions, publish unrelated external artifacts, contact real people, disclose credentials, or repeat a separately stopped/denied action. Preserve exact tier isolation, existing authorized TEST recipients, and supported custody; independently verify the exact scope of any storage writer transition.
