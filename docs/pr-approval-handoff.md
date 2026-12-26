# PR review and approval handoff

The owner restored the normal reviewed PR process on 26 December 2026
(Pacific/Auckland), superseding temporary direct-main or no-review allowances
and any temporary review-quota alternative. A resumed task or older checkout
cannot reinstate an exception.

## Responsibilities

| Role | Responsibility |
| --- | --- |
| Implementation agent (normally `niobium-nz`) | Implement, test, create/reuse the PR, request `5he11`, monitor findings, fix issues, merge after actual approval, verify production/package results |
| Native Codex background review on behalf of `5he11` | Review the exact PR head with the configured code/security review, report findings and provide the formal review decision |
| Supplemental independent source reviewer, when useful | Read the actual source and evidence; report findings without submitting or substituting a formal approval |

## Required handoff

1. Follow the repository delivery guide: validate the exact feature commit,
   including actual TEST deployment and the independently pinned-main deployed
   integration suite, then create or reuse a ready PR to `main`. Make changes
   on feature branches, including docs and configuration; never push to main.
   The author is normally `niobium-nz`; request `5he11` and verify GitHub
   records that assignment.
2. Monitor native automatic code/security review for the actual current head.
   Read every review submission, inline thread and actionable conversation
   comment. Address findings and push corrections; repeat the required tests
   and native review for a changed head. A review request, check-in, successful
   run, comment or reaction alone is not formal approval.
3. Wait for and verify the actual clean current-head formal GitHub approval
   from the restored native review process on behalf of `5he11`. Check the
   recorded review identity, state, commit and unresolved concerns. A private
   reviewer task or approval submitted by the implementation agent is not a
   substitute. If the native reviewer only comments, the quota fails, or the
   formal approval is missing after the documented recovery path, report the
   concrete external limitation rather than silently reviving an exception.
4. With actual approval and every required check recorded, verify resolved
   threads, current main ancestry, tested merge content and exact active TEST
   deployment. Merge the expected head through the normal protected PR
   workflow without requesting another routine approval. Verify the merged
   tree, production deployment, read-only tests and package results through
   terminal success. Investigate failures through the same reviewed feature
   process.

GitHub's platform requirement remains one valid formal review and the
existing protected checks. The owner's operating process designates native
review on behalf of `5he11`; do not manufacture a second approval, impersonate
the reviewer or bypass protection.

## Continuation and actual blockers

Pending review, fixes or deployment are work in progress, not a reason to
stop the goal. Keep the PR/head, native receipts, test evidence and next
action recorded. Continue independent authorized work when possible. Explain
an actual external blocker with evidence (for example missing collaboration
permission, explicit native review failure, absent formal review after the
documented recovery path, or an unresolved reviewer concern). Do not change
review settings, use a temporary alternative, or ask for repeated routine
authorization merely to end the wait. Production data mutations, historical
migrations and unrelated notifications remain outside ordinary review authority.
