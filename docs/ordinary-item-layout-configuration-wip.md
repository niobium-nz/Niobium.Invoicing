# Ordinary invoice item placement: source-only change and rollout dependency

This work-in-progress checkpoint for #164 is **not a deployment, activation
manifest, migration or readiness receipt**. It deliberately has no publisher
or protected workflow changes. Do not open it for normal deployment until the
separate publisher/configuration prerequisite below is accepted. It preserves
the existing rollout (TEST configured scoped, PROD configured legacy) and
the absent application-setting default (legacy).

## Current source and observed scope

At reviewed main `f6b4fa09f864f38ea4ab8d524b76edc78a8018e4`:

- [Server composition](../src/Niobium.Invoicing.Server/DependencyModule.cs)
  independently requires the Boolean and a TEST host label before selecting
  ordinary scoped placement. [Core policy](../src/Niobium.Invoicing.Core/Items/InvoiceItemPlacementPolicy.cs)
  already accepts the explicit Boolean and separately selects reviewed operations.
- [Bicep](../infra/main.bicep) currently projects the Boolean from a hard-coded
  deployment tier, even if the caller supplies a differently named variant.
  The existing reserved-setting filter prevents duplicate app-setting aliases.
- [Custody](../scripts/release_custody.py) derives `itemLayout` from the release
  tier. [Publisher](../scripts/deployment_identity.py) checks the actual
  projected application setting before and after publication, against that
  manifest. [Rollback](../scripts/rollback-release.py) requires the exact
  running setting and manifest layout/ABI/application contract to agree.
- The existing successfully certified publishers demonstrate the expected
  TEST scoped / PROD legacy setting via their required pre/post checks,
  not necessarily the presence of any new GitHub environment variable.
- The integration test helper currently sets the Boolean true and manipulates
  the TEST/PROD label to simulate two modes. This masks the composition defect.

## One meaning, one declared input

Use an explicitly configured, nonsecret GitHub environment variable
`USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES` to select the layout for ordinary
new invoices. Set the anticipated values only after the existing same-tier
configuration is independently verified and the relevant change is authorized:
TEST `true`, PROD `false`. The values are not implemented as tier defaults.

The hosted publisher must reject absence, an empty value or anything other
than the exact lower-case strings `true` and `false` before the Azure-bearing
steps; a missing hosted setting must never be silently interpreted as a
change to the previously certified placement. The independent Bicep template parameter and the application's absent Boolean
may default to false (legacy) when addressed independently. The ordinary
`.bicepparam` file deliberately requires the declared environment variable,
including explicit `false`; it cannot substitute the template default if
Azd loses the input. The publisher rejects absent, empty or noncanonical
values before any Azure-bearing step. Explicit invalid input fails. There is one projection: Bicep
parameter `useBillerScopedItemsForNewInvoices` becomes
`BillingOptions__UseBillerScopedItemsForNewInvoices`; the server reads that
same bound option. The existing reserved-setting filter continues to prevent
competing APPSETTING or Key Vault aliases.

The flag controls ordinary **new** placements only; retained rows are read
from their persisted checkpoint layout, existing prepared/issued invoices
are not rewritten by configuration, and reviewed MCP issue operations
continue to select scoped placement at their existing intent boundary. No
change to invoice or Billee authorization, service endpoints, notification
behavior, queues, storage grants, data conversion, or shared package graph.

## Publisher prerequisite and protected sequencing

The runtime/infrastructure patch in this WIP cannot safely be admitted
until the ordinary reviewed publisher uses the declared setting. Do not
deploy it now, dispatch manually around a failed gate, or create a
suite-specific host override. The protected changes are separately captured in the inert publisher
source handoff at `4fe71c9fc6307e97e28ed8bc560db6e1e44031c8` (19 pure
in-memory test cases; actual CLI/Azd and hosted qualification pending).
They require a **separate** reviewed preparation and activation after the current #136 one-use
activation work is settled; two competing activation manifests are invalid.

1. Inventory the two environment variable names/approved existing values
   with appropriate access, then separately approve provisioning of only
   the new nonsecret equivalent values. Existing publisher/runtime ignores
   the added variable; do not change any effective app setting, storage
   permission, live data, or begin migration.
2. Prepare inert replacements for precisely the existing workflow and
   publisher pair, custody helper and the credential-free package verifier.
   After refreshed immutable-main pin and exact 16-path registry review,
   record the deterministic staged replacements and one-use activation
   manifest. Preparation's active protected bytes remain identical. The
   reviewer inspects all new source including inert replacements. The
   activation itself must contain just the approved protected replacements
   and their consumed staging records per the existing classifier.
3. The future **workflow** must explicitly read the environment variable
   before Azure login in automatic TEST preparation, automatic TEST
   publisher, ordinary PROD publisher, manual reviewed TEST redeploy and
   manual reviewed PROD redeploy. Capture the validated nonsecret Boolean
   as the TEST preparation output; before publishing require its exact
   same value in the publishing job. Pass the captured canonical value to
   the publisher and Bicep; after prepare do not substitute a tier default.
   No workflow input can override it. Apply equivalent strict preflight
   in manual paths. Leave unrelated workflow permissions and admission
   intact. Required acceptance jobs still need exact current source and
   pinned-main proof; changing only a branch or workflow event never
   permits Azure work. An existing cloud environment is the only scope
   of this no-cutover rollout: after the existing authorized Azure login,
   but **before any preparation, key/role or provisioning action**, observe
   only the applicable existing app-setting evidence and require the exact
   same canonical Boolean as requested. Missing/ambiguous or opposite
   existing settings stop before any such action. For automatic TEST,
   capture and verify this at preparation, then repeat in the publish job
   immediately before the actual provision; do not rely solely on an
   earlier workflow value or a post-provision check. Manual TEST/PROD and
   ordinary PROD follow the same invariant. Fresh initial setup and any
   actual effective layout change require a separate, explicitly
   authorized reviewed procedure, not a convenient default here.
4. The future **publisher/custody** must use one pure strict parser of
   that exact input (no tier parameter in layout selection). Validate it
   at the start of publish before any provision or preparation making
   changes, pass the same canonical value to Azd provisioning, and
   derive the manifest's existing `itemLayout` from that value. Before
   admitting the later runtime/infrastructure source, prove the actual hosted
   Azd parameter transport resolves the exact declared value for both
   current intended choices before provision. The `.bicepparam` required
   environment-variable read refuses absence even when the desired value
   would have been false; a source default or child-environment assertion is
   insufficient. Missing or invalid resolution stops before provision; no
   fallback or effective setting change is allowed.
   A staged preparation entry point imports the *current main* custody
   module; do not introduce an unconditional import of a
   successor-only helper into that path. The actual publish checkout
   has both promoted files. Require exactly one applicable projected
   app setting matching the requested existing selection and manifest
   before preparation/provision, immediately before actual provision, after
   provision, after immutable custody retention and immediately before
   package deployment, after deployment and before/after any existing wire
   fence reopening and its wait, and after final exact package health;
   this is repeated observation under the existing publisher lock, not an
   atomic exclusion claim;
   reject duplicate normalized aliases/null/malformed values or disagreement,
   and do not print settings or credentials. Never infer selected mode
   from `AZURE_ENV_NAME`. Preserve current compatibility checks and
   custody source/attempt/digest/application contract validation.
5. Update the **credential-free package verifier and synthetic tests**
   at the same protected activation so the synthetic manifest receives
   a deliberately explicit fictional layout; wrong attempt/ZIP,
   configuration/ABI and digest proofs remain unchanged. During prep
   and activation, old tests must remain green while dedicated tests
   cover exact staged bytes (not a duplicate implementation), strict
   parser false/true for both tier labels, default/malformed refusal,
   no package/prepare on invalid publisher input, prepared/publish value
   drift, current matching read-only preflight for both tiers and opposite
   current-vs-requested refusal before any action, mismatched readback or
   normalized duplicate, and consistent
   receipt/rollback old and new layout semantics. The hosted proof must
   be genuinely credential-free, not a new Azure invocation.
6. Qualify the publisher activation normally, with the still-existing
   Bicep continuing to project the already-equal TEST=true / PROD=false
   values; the strict app-setting readbacks attest actual agreement.
   Only after protected reviewed delivery succeeds, rebase the
   runtime/infrastructure WIP as an ordinary independent source PR.
   No activation manifest, publisher changes, or unrelated revisions
   accompany that PR. Qualify its exact source and current pinned-main
   baseline with unchanged effective settings and normal delivery.
   Stop on any mismatch; no rollback or second attempt authorized by
   this design. A future effective layout cutover needs separate
   migration/producer/grant review.

## Acceptance and deliberate limits

- Execute the actual normal loopback storage suite with the matrix
  TEST/PROD/Development/unset crossed with explicit false/true. Verify
  parent checkpoint, actual selected raw item table, no alternate row
  and expected content. Existing legacy/scoped same-ID, collision,
  retained-copy and reviewed operation cases remain required. The
  shared fixture initially binds no layout setting, and must default
  to legacy. The matrix changes the environmental label only to show
  it has no influence on actual composed service behavior.
- Verify Bicep parameterization for both labels and explicit values, and
  the independent template's false default with synthetic inputs. The
  actual ordinary parameter file must fail closed on an omitted value,
  including in a synthetic false configuration. Demonstrate actual Azd
  resolution into the ordinary provision input before mutation, not just
  a local compilation or environment variable in a child process. The
  app-settings alias reservation still applies.
- Verify the actual TEST service still has the same selected ordinary
  layout; the normal candidate and independent pinned-main suites
  must both pass, including existing first scoped write and legacy
  read isolation. The current deployed first-write fixture specifically
  expects scoped placement; this is correct for the preserved TEST=true
  setting. Any later deliberate TEST=false change must also bring the
  corresponding reviewed acceptance expectation derived from the same
  effective input, not a label check or a blind variable override.
  The subsequent normal PROD checks are read-only;
  never create a real invoice or alter actual storage/role grants.
- Existing custody manifests are inspectable without rewriting history.
  A historical manifest that agrees with the actual intended layout and
  full compatible contract is not automatically an authorized rollback
  target. A different layout remains incompatible; #136 requires its
  own current actual compatibility and separately approved TEST drill.
  The meaning/field of `itemLayout` is unchanged here and there is no
  automatic schema or ABI bump; any other real compatibility change
  must be assessed from the exact future reviewed artifacts.
- The Portal synthetic Billee setup and remaining client/producer/grant
  inventory are separate #164 phases. Do not claim grant retirement,
  data migration, compatibility with later layouts, or acceptance
  from this non-deploy source checkpoint.
