# Invoicing #109 checkpoint — 24 December 2026 NZDT

This non-release WIP tag preserves exact development source. It is not a TEST
deployment, production release, or acceptance claim. The mainline migration
branch is feature/shared-identity-exchange-109 from this commit's parent.

- Framework #21 / #22 merge 0faf0b83fa3bdb4c96c41d90143189fc93875cd3:
  5.0.120 published by run 51443227425. Seven consumer-selected signed
  packages downloaded and matched source/metadata; full closure of 18 verified
  by framework worker. Public restore of all six Invoicing projects completed.
- Solution Release zero warnings/errors, deployment-test build passed with the
  three baseline nullable warnings; all 77 targeted MSTest method/DataRow
  invocations passed in local harness. Hosted suites still mandatory.
- Staged test-only branch cd1c1cf452339a8ab470c0af544301ae4c9053cd
  (run 51438033833): candidate TEST 86/86, immutable-main trusted suite still
  in progress at checkpoint. It leaves current server exchange unchanged
  and accepts only the two explicit verified signed-marker formats, matching
  standard identity and internal audience. This staging commit must be reviewed
  and merged to main before rebasing the consumer onto its merged tree.
- Consumer removes local exchange middleware and local Role projection,
  registers shared options + narrow existing biller registration fact, checks
  both legacy and shared token purpose at MCP, verifies shared claims and
  actual personalized Table SAS in new candidate tests. No scope expansion,
  production data mutations, live business transactions or UI hosting.
- Portal local Release against existing TEST passed synthetic genuine email
  signup, registration, returning and remembered renewal, and nonremembered
  session with public signed 5.0.120. Portal #2 is separate. Repeat actual Portal
  browser against shared-server candidate TEST after deployment; do not infer
  success from read-only production smoke.
- Resume from parent application branch (without this handoff file), fetch
  reviewed main, rebase the three consumer commits onto merged staging tree,
  verify public packages only, push normal feature branch and run exact
  candidate + immutable-main trusted deployed tests. After both pass create PR,
  request 5he11, independently review, merge on current-head approval and verify
  normal production read-only workflow/Contracts publication. No actor bypass.
