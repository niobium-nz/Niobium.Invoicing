# Verified release restoration

Use a current reviewed release to fix or apply configuration; the normal **Azure Deployment**
workflow remains the release path. Its manual current-main redeploy is the supported way to
apply target-environment settings (see [#134](https://github.com/niobium-nz/Niobium.Invoicing/issues/134)).
Do not rerun an old workflow to roll back code: that rerun may provision historical infrastructure
and overwrite current configuration.

## Release identity and private custody

The reviewed publisher builds the single Functions ZIP once with the ordinary package hook,
records its exact SHA-256, byte length, source, build, environment, publisher baseline,
GitHub run/attempt and explicit compatibility contracts. It retains both ZIP and manifest in the
existing tier's private `release-custody` container in its package storage account, independently
checks the account, login and container, and proves it is separate from the active Flex app-package
container. Retention uses login-only, no-overwrite writes, exact ETag/length/digest readback.
The same verified ZIP is then deployed, not rebuilt. The running health endpoint must report its
immutable build source, publisher SHA and run/attempt; it is not enough that a host reports the
same source commit. Configuration and application data are not embedded in this archive.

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

## One operator workflow

Run **Verified invoice release rollback** from current reviewed main and select:

- Existing environment, TEST or PROD.
- Previous accepted Azure Deployment run number (the latest successful exact attempt, not a
  source branch, arbitrary ZIP, package feed or hand-built artifact).
- `check` (default, read-only) or explicitly `rollback`.

The workflow acquires the same environment lock as deployment. It automatically identifies the
current running package from immutable health provenance, authenticates its and the selected
release's original workflow/job/review evidence, downloads the two digest receipts, compares
their authenticated private manifests and reopens exact package bytes. A missing/expired receipt,
wrong environment, unreviewed code, changed main or running deployment, or incompatible contract
stops before Azure deployment.

A compatible target needs equal public MCP wire version, private persisted ABI, logical
item/receipt/history storage contract, OAuth contract, configuration contract and item write
layout. The tool verifies the actual current writer flag and supported authentication metadata
and that the current cutover fence is not closed. The staged v2 OAuth/configuration ABI includes the optional typed signed TEST client, stable signed refresh binding and version-4 assertion replay rows; activation must follow the signed-client source merge. Earlier packages lacking that capability are not eligible rollback targets of this publisher. Changing these ABI identifiers is required
when a release changes the corresponding contract incompatibly. Equal source SHA or successful
health alone is not evidence of schema or session compatibility.

The explicitly selected rollback deploys only the exact retained package with azd's
[`deploy --from-package`](https://learn.microsoft.com/en-us/azure/developer/azure-developer-cli/reference#azd-deploy).
It neither provisions infrastructure nor rebuilds, publishes NuGet, rotates credentials, restores
or reverses business data, changes environment settings, or revokes current users' sessions.
It verifies the restored exact package marker and relevant current configuration. A retry when
the same verified package is already running leaves it in place and performs post-checks.

In TEST, the dedicated synthetic continuity drill establishes a read-scope grant and exact
owned test invoice status *before* restore, retains only that synthetic refresh credential
in the test process across the deployment, renews it on the restored binary without another
sign-in, verifies the original biller/group scope and the same invoice status, and revokes just
the synthetic family afterward. Normal fixture cleanup remains scoped. The drill must have
interactive TEST OAuth configured; otherwise use check-only until that proof is possible.
It does not post an invoice, notify a real recipient, or use production data.

PROD verification remains the existing five read-only HTTP checks, using the chosen exact
release and designated fixture credential obtained without an operator manually copying it.
A PROD rollback is a separately explicitly selected protected operation; implementing or
testing this workflow does not authorize executing it. If compatibility cannot be established
or a restore proof fails, report the exact stage and use the current-main reviewed roll-forward
path rather than automatically trying further packages.

This is a separate mechanism from backup/restore of persisted invoice records. See
[invoice recovery](invoice-recovery.md) for domain-level conditional recovery and [#136](https://github.com/niobium-nz/Niobium.Invoicing/issues/136).
