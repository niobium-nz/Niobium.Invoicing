# Verified release restoration

<a id="rule-release"></a>

<!-- rule:release -->
Represent HTTP and queue contract changes in the compiled application descriptor, including actor, serializer, bindings, outbound messages and explicit semantic revisions. Preserve MCP, storage, configuration and OAuth compatibility checks. Restore only a verified, compatible, accepted same-tier package through the reviewed rollback workflow with explicit authorization. Never execute an old package to infer compatibility or rerun a historical deployment.
<!-- /rule -->

Use a current reviewed release to fix or apply configuration; the normal **Azure Deployment**
workflow remains the release path. Its manual current-main redeploy is the supported way to
apply target-environment settings (see [#134](https://github.com/niobium-nz/Niobium.Invoicing/issues/134)).
Do not rerun an old workflow to roll back code: that rerun may provision historical infrastructure
and overwrite current configuration.

For a source change, inspect the [compiled contract](../src/Niobium.Invoicing.Integration.Tests/ApplicationReleaseContractTests.cs),
[active custody checks](../scripts/release_custody.py) and
[protected activation process](reviewed-release-activation.md).
For an operational decision, use the [rollback workflow](#one-operator-workflow)
and check the [actual TEST drill result](#actual-test-drill-and-hosted-federated-subprocess)
before claiming a recovery capability.

## Release identity and private custody

The reviewed publisher builds the single Functions ZIP once with the ordinary package hook,
records its exact SHA-256, byte length, source, build, environment, publisher baseline,
GitHub run/attempt and explicit compatibility contracts. It retains both ZIP and manifest in the
existing tier's private `release-custody` container in its package storage account, independently
checks actual net10.0 Linux x64 ReadyToRun isolated worker manifests, exact health entrypoint, ZIP CRC and exact assembly source/run/attempt/publisher using PEReader without running the application, then checks the account, login and container, and proves it is separate from the active Flex app-package
container. Retention uses login-only, create-only conditional block-blob writes, exact ETag/length/digest readback. This is application-level write-once custody, not a guarantee against deletion by an existing broadly privileged storage administrator.
The same verified ZIP is then deployed, not rebuilt. The running health endpoint must report its
immutable build source, publisher SHA and run/attempt; it is not enough that a host reports the
same source commit. Configuration and application data are not embedded in this archive. The package/prepackage process receives an allowlist of public toolchain/provenance variables and isolated CLI homes; the normal secret-bearing provision/deploy settings do not enter it. This is prevention of accidental inheritance, not an OS sandbox against intentionally hostile checkout code. Actual reviewed activation subsequently retained the package privately in both [TEST](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51892547126) and [standard PROD](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51897975489), with bounded public digest receipts and successful application acceptance. No actual release restoration acceptance is inferred from retention or local proof.

This repository is public. The actual ZIP and manifest **never** become GitHub artifacts. The
workflow uploads only a bounded digest receipt identifying the exact run/attempt and private
manifest digest. A receipt can exist for a package retained before a failed deployment; receipt
existence is not acceptance. The previous restore target must be a successful original deployment
with required independently pinned TEST evidence, or exact reviewed merged PROD deployment and
read-only acceptance. The current running package may belong to a failed later acceptance run;
its independently verified immutable marker, reviewed publisher admission and exact custody
receipt identify it without calling it an accepted target.

The initial public digest receipts expire after 90 days under GitHub retention. After expiry,
choose a newer verified release or reviewed roll-forward; do not trust orphaned private package
metadata on its own. Private custody is not automatically deleted or made public.

### Credential-free package proof

The **Credential-free release package contract** GitHub workflow runs on every
push to a `feature/reviewed-release-*` candidate branch, including documentation-only
amendments, or by manual workflow dispatch after the workflow is installed on
main. It has public source
read access only, no environment assignment, OIDC token, Azure login, resource
provisioning or deployment. It replaces the disposable checkout's tracked dev
metadata with explicitly fictional values before calling the staged publisher's
same clean environment helper and actual `azd package niobiuminvoicing` command.
The ordinary prepackage and package-producing dotnet children must both run.
An instrumented dotnet wrapper records only command classes and booleans
proving that prohibited settings, fictional dev coordinates and fictional
secret sentinels did not reach those children. The real ZIP must pass the
same structural/PE metadata and digest verification as custody, using the
publisher's exact source wire manifest and recording actual SDK/Azd versions. Reusing that
ZIP with a different attempt must fail. Upload only the bounded synthetic
proof metadata, not any ZIP or credentials. The successful proof must identify the
exact candidate source and publisher path. The authenticated release-controller
activation admission requires that exact hosted package/provenance job and its
current successful attempt before starting any Azure work, and rechecks it on
subsequent protected publisher steps. Before initial activation, keep preparation and activation candidate branches
under that prefix so each exact head has its own automatically triggered proof,
without a missing-path-filter gap. [GitHub manual dispatch requires the workflow
file on the default branch](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/manually-run-a-workflow),
so it is not an installation bootstrap fallback. After installation, manual
exact branch dispatch also works without an operator script or development environment. Subsequent active
publishes verify the actual release ZIP on every release. The package-only
workflow selects the staged publisher while it exists and the installed
publisher after activation.

During initial installation, local isolation proved the archive validator against an actual .NET publish
ZIP and observed Azd 1.41.0 select the fictional `test` environment without
inheriting tracked dev settings. The actual Azd package was not completed
in the small isolated cloud (build/capacity constraints); the hosted exact
candidate proof is therefore required before activating the new publisher.
Neither local nor hosted package-only proof is evidence of actual Azure
custody, same-tier compatible accepted history or the TEST restore drill.

## One operator workflow

Run **Verified invoice release rollback** from current reviewed main and select:

- Existing environment, TEST or PROD.
- Previous accepted Azure Deployment run ID (the numeric identifier in its `/actions/runs/<id>` URL, latest accepted exact attempt, not a
  source branch, arbitrary ZIP, package feed or hand-built artifact).
- `check` (default, read-only) or explicitly `rollback`.

The workflow acquires the same environment lock as deployment. It automatically identifies the
current running package from immutable health provenance, authenticates its and the selected
release's original workflow/job/review evidence, including exact immutable historical publisher/controller files, successful publisher recheck, exact attempt and separate pinned harness, downloads the two digest receipts, compares
their authenticated private manifests and reopens exact package bytes. A missing/expired receipt,
wrong environment, unreviewed code, changed main or running deployment, or incompatible contract
stops before Azure deployment.

A compatible target needs equal public MCP wire version, private persisted ABI, logical
item/receipt/history storage contract, OAuth contract, configuration contract and item write
layout. The tool verifies the actual current writer flag and supported authentication metadata
and that the current cutover fence is not closed. It checks actual registered static/signed TEST client settings, exact tier issuer/resource and versioned signing reference, and matching authorization/protected-resource metadata (including signed-algorithm fields iff enabled). It rechecks the current complete applicable snapshot immediately after package download and again after restoration. The shared deployment lock serializes reviewed workflows. An external administrator can still change settings independently. The v2 OAuth/configuration ABI includes the optional typed signed TEST client, stable signed refresh binding and version-4 assertion replay rows. Its activation required the signed-client source merge. Earlier packages lacking that capability are not eligible rollback targets of this publisher. Changing these ABI identifiers is required
when a release changes the corresponding contract incompatibly. Equal source SHA or successful
health alone is not evidence of schema or session compatibility.

The 28 December 2026 invoice-layout restoration requires storage contract 2, bound to the actual
compiled worker metadata and exact running health identity rather than the old
layout flag. Authenticated historical packages lacking the marker are ABI1;
marker absence alone is not proof of ABI. The prepared controller is historical
predecessor-only and refuses operational ABI2 publication/rollback, even
same-ABI2 selection, until independently verified current native receipt and
immutable PE custody and an exact stop/drain transition are approved. After
restored writes, an older writer bypassing admission is ineligible for rollback.
Keep both existing tier placements unchanged during the prerequisite. Never
turn healthy marker or package-only proof into operational admission.

Application and queue compatibility are required alongside MCP, storage,
OAuth and configuration compatibility. The active publisher writes schema-2
custody with a compiled application descriptor. It can read historical
schema-1 custody, but an older release without verified descriptor evidence
is ineligible for restoration. A previous package-only pass cannot qualify
a changed publisher. Require actual package proof for its exact activation.
The actual package's generated Functions metadata (route/verb/host-auth, bindings and
queue/timer declarations), packaged host configuration (including binding/settlement settings) and the typed JSON schemas, serializer options and
explicit actor/authority and semantic classifications from the normal compiled integration test
are canonicalized and bound together. This requires each actual generated named trigger to match its exact single
compiled parameter, route placeholders to match the declared bound parameters,
and FromBody/inbound/outbound models to match their actual serializer identity.
It includes actual bound parameter names/types, request/query/form/header policy and manual version markers, known actual serializer
assembly identities/versions and the downstream published NotifyCommand shape,
shared broker type/queue/content-envelope contract and a fixed fictional serialization
fingerprint (no send). Manual/non-JSON/MCP/OAuth/document
semantics retain their existing separately reviewed contracts and explicit
semantic classification. Update that classification/revision for a changed
manual, converter-specific or business wire meaning; a JSON schema alone does
not prove all semantics. The descriptor contains schema/provenance only,
never real example records or credential content.

The private manifest and bounded authenticated public digest carry the
application contract schema and SHA-256; package readback recomputes the
binding from exact ZIP bytes without executing old application code.
Missing, unknown, incomplete or different application/queue/serializer
contracts cause check-only and restoration to refuse before deployment.
Initial equivalence is intentionally conservative: equal verified canonical
contract, plus all existing configuration, storage, OAuth, MCP and exact
deployment/receipt checks. The rollback helper also inventories effective non-sensitive
Functions host overrides, exact supported per-function disabled flag spellings, and existing managed Service Bus
namespace/identity/options, compares exact supported configuration before/after and refuses
unknown or ambiguous relevant settings before deployment. The reviewed Bicep intentionally
projects exactly the dotted and underscored InvoiceMcpOAuthCleanup disabled settings from the
same cleanup-enable expression. Both must be present, valid booleans and agree with the
inverse of the explicit OAuth transaction-cleanup flag; both raw values remain in the exact
before/after snapshot. Conflicting, missing or unclassified spellings, duplicates for other
functions and disabling the active OAuth cleanup remain refusals. No setting is removed or changed
merely to make the rollback check pass. The helper does not read connection strings
or key values, print selected setting values or change settings. Broader compatibility needs independently reviewed
consumer evidence, not runtime health alone or a manual bypass. No previously
retained package is retroactively given descriptor evidence. The
[accepted current-pair TEST drill](#accepted-compatible-test-recovery)
establishes recovery for its exact two compatible schema-2 historical ABI1
packages. It does not qualify incompatible contracts, a mixed writer transition,
future ABI2 packages, or actual PROD restoration.
The ordinary one-click operator path should still select the accepted release,
not require a separate script, digest paste or client inventory. This change to
the protected release compatibility contract follows its own exact reviewed
publisher/helper installation and real TEST acceptance, preserving existing
custody, data and settings.

The explicitly selected rollback deploys only the exact retained package with azd's
[`deploy --from-package`](https://learn.microsoft.com/en-us/azure/developer/azure-developer-cli/reference#azd-deploy).
It neither provisions infrastructure nor rebuilds, publishes NuGet, rotates credentials, restores
or reverses business data, changes environment settings, or revokes current users' sessions.
It verifies the restored exact package marker and relevant current configuration. A retry when
the same authenticated source/run/attempt/publisher and exact package bytes are
already running leaves the package in place and performs post-checks. The
[synthetic native source-selection test](../scripts/rollback-source.test.cjs) and
[synthetic no-deploy helper test](../scripts/test_rollback_release.py) require that
same-package selection, verified bytes, unchanged configuration and
`already_running` outcome without invoking deployment. These are deterministic
idempotence regressions, not a second live restore or a retry of a failed operation.

In TEST, the dedicated static confidential synthetic continuity drill establishes a read-scope grant and exact
owned test invoice status *before* restore, retains only that synthetic refresh credential
in the test process across the deployment, renews it on the restored binary without another
sign-in, verifies the original biller/group scope and the same invoice status, and revokes just
the synthetic family afterward. Normal fixture cleanup remains scoped. The drill must have
interactive TEST OAuth configured; otherwise use check-only until that proof is possible.
It does not use the persistent notification-fixture setup, post an invoice, notify a real recipient, or use production data. Signed-client TEST metadata is verified if enabled using the actual selected configuration, and malformed signed assertions must fail; the retained successful bearer and refresh family are the static confidential synthetic client's. This is not a claim that a genuine ChatGPT-signed refresh family has passed a deployed rollback. The signed-binding offline harness remains separate.

PROD verification remains the existing five read-only HTTP checks, using the chosen exact
release and designated fixture credential obtained without an operator manually copying it. Its coordinates must be provisioned as the existing environment's masked secret inputs `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID`, not raw public Actions variables; the optional existing token stays secret, or the exact known row is resolved with prior scoped login access. The same five read-only checks prove this fixture before any PROD restore; absent or invalid setup stops before deployment.
A PROD rollback is a separately explicitly selected protected operation; implementing or
testing this workflow does not authorize executing it. If compatibility cannot be established
or a restore proof fails, report the exact stage and use the current-main reviewed roll-forward
path rather than automatically trying further packages.

This is a separate mechanism from backup/restore of persisted invoice records. See
[invoice recovery](invoice-recovery.md) for domain-level conditional recovery and [#136](https://github.com/niobium-nz/Niobium.Invoicing/issues/136).

The initial actual hosted credential-free Azd package rehearsal identified a real prepackage toolchain constraint: the deliberately isolated nested build home's Microsoft.Testing.Platform Unix socket path reached 107 bytes (native maximum 103), so tests could not start. The shared staged publisher now creates a separately short private per-build pipe directory through `TESTINGPLATFORM_PIPE_DIRECTORY`, scoped to the package command and removed even on failure. It continues to isolate all CLI homes and temporary paths, does not inherit a developer's pipe directory or credentials, and does not skip/disable any prepackage tests. The actual child-process proof asserts that both test and publish commands inherited the short private pipe directory; the final real package proof is required again after this fix.


## Actual TEST drill and hosted federated subprocess

The actual [same-tier compatibility check 51936200963](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51936200963)
proved both retained packages and current configuration compatible. The separately
authorized [TEST restoration drill 51936712998](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51936712998#summary-160578081878)
repeated that proof, then stopped with `phase=deployment`, `status=unverified`.
Fresh public TEST readiness still identified the original accepted revision and
run; neither a successful restore nor refresh continuity was established. At
that point no retry, return operation or settings change followed. The stopped
operation and target were not reused for the later compatible pair.

The original subprocess excluded the existing GitHub OIDC request context from
its explicit environment boundary. The official
[AZD 1.41.0 persisted credential loader](https://github.com/Azure/azure-dev/blob/azure-dev-cli_1.41.0/cli/azd/pkg/auth/manager.go#L400-L402)
reconstructs the saved federated provider, whose
[GitHub implementation requires the request context](https://github.com/Azure/azure-dev/blob/azure-dev-cli_1.41.0/cli/azd/pkg/auth/manager.go#L608-L641)
in each new process. Prior successful login therefore does not remove those
requirements. This is a concrete source defect; the failed job intentionally
discarded raw CLI diagnostics and cannot prove it was the only failure.

The narrow correction keeps only the two existing ephemeral GitHub OIDC
request variables along with the already-reviewed Azure/AZD context, in the
exact hosted child process. It does not persist, expose or print their values,
add another credential or identity, broaden permissions, or pass through
synthetic/business/MCP/client secrets. If either input is absent, stop before
any AZD command. Fixed stage-level outcomes distinguish environment creation,
resource-group binding, package deployment and post-deploy identity verification
without raw CLI output or exception arguments. The credential-free contract
workflow exercises the actual C# environment filter and Python exact-command
boundary with fictional inputs. A passing source test does not constitute an
actual TEST restoration. Routine reviewed isolated TEST operations within the
owner's documented standing authorization need no repeated approval; an actual
restore still requires an intentionally selected current pair, the normal
reviewed source gates and exact current readiness. A previously stopped or
separately denied operation is not authorized by that standing scope or a
passing check; assess a distinct new operation rather than retrying it.

<a id="accepted-compatible-test-recovery"></a>

### Accepted compatible TEST recovery and return-current (28 December 2026)

A separately selected, newly compatible pair established actual recovery and
return-current without repeating the historical stopped operation. Both original
feature TEST releases were independently reviewed, passed candidate and
pinned-main deployed suites (143/143 each), and were merged normally:

| Original accepted TEST release | Immutable source | Publisher | Original run/attempt |
| --- | --- | --- | --- |
| Previous target [PR #190](https://github.com/niobium-nz/Niobium.Invoicing/pull/190) | `236555a0b2a21c242ed0e85352a66a41d5c0c1fd` | `eb3e025f71d4294b8ff21638da6bffb1e315df47` | [52220185014](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52220185014), 1 |
| Current before drill [PR #191](https://github.com/niobium-nz/Niobium.Invoicing/pull/191) | `6b38be14536eba435950e40a91b64889166da3f3` | `9ddad322b1d90d0335d5a256c2bc6f5cd1af72fa` | [52233264247](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52233264247), 1 |

The reviewed main for the three distinct operations was
`d42054ed94f1d165b620158b2a09b621c4e55c76`. All three ran once through
their documented native workflows, without repeating either historical run.

| Actual native operation | Result |
| --- | --- |
| [TEST check-only 52243938351](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52243938351) | Exact selected pair, `compatible_verified_check`, bytes verified, phase complete. All restoration and PROD steps skipped. Independent public health confirmed the original current package unchanged. |
| [Controlled TEST restore and continuity 52246491244](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52246491244) | Original pair reverified, actual dedicated hosted continuity test 1/1 passed, zero failed or skipped. The same pre-restore synthetic read-scope family renewed without sign-in, same owner/group and same invoice status, exact synthetic family cleanup and acknowledged invoice cleanup. Independent public health confirmed the previous target's exact original source/publisher/run/attempt. All PROD steps skipped. |
| [Normal current-main TEST return 52247765537](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52247765537) | Reviewed current-main source validated; full corresponding interactive deployed suite 143/143 passed, zero failed or skipped. Optional session invalidation and PROD steps skipped. Independent final public health verified ready on `d42054ed`, new run 52247765537 attempt 1, publisher `d42054ed`, wire2/private1/challenge1. |

The accepted check and restore contract jobs passed 8 Node, 29 rollback
Python, 9 custody Python and 25 fictional child-environment .NET tests on
the reviewed main used for the actual drill. The bounded check, restore and
return evidence artifacts were 18029172955, 18030906405, and 18032212298
respectively; the returned package custody digest receipt was 18030637976.
Use current native evidence and unexpired exact receipts for future selections,
not these historical IDs as a standing operation authorization.

The restore path used only the existing reviewed isolated TEST harness and
omitted persistent notification-fixture setup. Its actual continuity and
cleanup assertions passed; the synthetic registration may remain in TEST.
The normal return-current path was the documented **Azure Deployment**
current-main TEST redeploy with optional incompatible-session invalidation
disabled, not reuse of the old feature artifact. It reapplied current reviewed
TEST settings and used the ordinary full synthetic integration suite. No
production restoration, real customer action, broad grant invalidation,
data migration or public package publication occurred. The accepted result does
not establish a genuine ChatGPT-signed refresh family's continuity, arbitrary
future release or mixed-ABI compatibility, or any broader account/data
recovery capability.

The prepared restoration verifier's operational rollback remains restricted to
historical ABI1 packages. Even equal ABI2 manifests are not operationally
eligible until a separately reviewed writer transition independently verifies
the actual active native custody receipt and retained immutable PE; missing
health metadata is never general ABI1 evidence. The operational readiness
classifier independently refuses any present admission marker, including null,
unknown and numeric values, even when the selected historical source/run/attempt
/publisher tuple otherwise matches or the active delivery helper is older. The
read-only native selector likewise rejects duplicate/marked health before receipt
selection. The reviewed actual deploy boundary rereads the exact historical
predecessor and captured relevant configuration after local preparation and
before package deployment.
Offline receipt/PE inspection
supports both formats and does not authorize restored-writer publication.
