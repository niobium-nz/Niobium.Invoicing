# WIP custody: shared exchange consumer migration (#109)

This checkpoint is **not a deployable candidate or release**. Its purpose is to
preserve the tested implementation while the shared Framework PR and trusted
main verifier complete. Do not deploy or merge this checkpoint.

- Original feature baseline: `cd1c1cf452339a8ab470c0af544301ae4c9053cd`,
  test-only compatibility preparation (independent main verifier initially checks
  only historical marker/aliases). Hosted run: <https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51438033833>.
- Framework dependency: [PR #22](https://github.com/niobium-nz/Niobium/pull/22),
  reviewed package implementation; actual published version and feed evidence
  are pending. `5.0.999-auth109test` in the Server project is a local-only
  prerelease used to compile and exercise the unchanged server implementation,
  never a public dependency or an authorization to publish it.
- Consumer change: remove duplicated access middleware and Role projection;
  use shared exchange, existing registration lookup, existing descriptors,
  signed application marker (also reject historical marker at MCP). Preserve
  external resource vs internal audience and registered application selector.
- Verified locally: exact candidate Integration.Tests Release build (0 warnings,
  0 errors); 77 targeted tests/DataRows invoked directly against actual compiled
  MSTest methods (0 failures). Standard runner fails cloud named-pipe IPC before
  executing tests; **not** normal hosted test coverage. Deployment harness
  Release build succeeded with the same three unchanged nullable warnings as
  original package baseline. Subsequent added real resource signature checks
  need final build/host proof. Full real Azurite role-row and all deployed tests
  remain required. No production or customer data touched by this checkpoint.

Resume: obtain exact published, reviewed package release and metadata; update
only actual affected compatible direct package references, then replay this
consumer diff on main after the compatibility verifier's protected merge.
Replace this local-only pin, remove this WIP note from the final change (record
verified versions and evidence in canonical docs), build/test full candidate,
run both deployed suites, independently review and merge normally, verify
production read-only deployment and Contracts publication if selected. Do not
bypass trusted publisher or protect-main requirements. The new resource claim
must be exact and legacy aliases absent; the trusted verifier supports both
reviewed formats during the transition. No production MCP permission changes.
