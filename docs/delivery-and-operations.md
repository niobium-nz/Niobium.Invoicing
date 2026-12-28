# Delivery and operations

<a id="rule-infrastructure"></a>

<!-- rule:infrastructure -->
Keep the reusable Function App module application neutral. Compose application resources and derived settings in `infra/main.bicep`, pass generic `appSettings` to `infra/function-app.bicep`, and keep dependencies in the same environment. Send only placeholders for `APPSETTING_KV_` values through Bicep. Write secrets directly to Key Vault and refresh host references after all writes succeed.
<!-- /rule -->

## Choose the operation

| Task | Start here |
| --- | --- |
| Push a change, including documentation | [Required sequence](#required-delivery-sequence), [independent review](pr-approval-handoff.md), [active TEST deployment](reviewed-test-promotion.md) |
| Change a workflow, publisher or protected helper | Check the [protected paths](../scripts/delivery-policy.cjs) and [reviewed activation procedure](reviewed-release-activation.md) before changing any active file |
| Change a route, serializer or queue contract | [Release compatibility](release-rollback.md#one-operator-workflow) and [compiled application contract](../src/Niobium.Invoicing.Integration.Tests/ApplicationReleaseContractTests.cs) |
| Change settings or infrastructure | [Environment inventory](environment-configuration.md), [provisioning flow](#provisioning-and-settings-flow), [same-tier Profile requirements](identity-profile-environments.md) |
| Test registration and Portal access | [Integration suites](integration-tests.md), [ChatGPT setup](authentication-rollout.md), [pinned Portal browser acceptance](operations/portal-live-acceptance.md) |
| Investigate an incident | [Queue measurements](queue-observability.md), [aggregate diagnostics and alerts](incident-diagnostics.md), [private invoice investigation](operations/invoice-incident-page.md) |
| Recover a writer, rehearse data recovery or restore a binary | [Conditional invoice recovery](invoice-recovery.md), [TEST rehearsal](recovery-rehearsal-operations.md), [package rollback](release-rollback.md) |
| Check past evidence | [Hosted receipts for 26 December 2026](operations/verified-hosted-receipts-2026-12-26.md) describe those runs only. Verify the exact current revision separately. |

## Required delivery sequence

The 26 December 2026 [review handoff](pr-approval-handoff.md) governs every
candidate. Q25 assigns PR creation to the branch author. Standing delivery
authority includes normal TEST deployment and fixtures, review follow-up,
protected merge and subsequent production verification. Keep that scope
separate from production data mutations, migrations and optional activations.
Earlier research restrictions and temporary review exceptions are historical.
The owner's 12 November reaffirmation still applies. A resumed historical
goal does not remove standing authority for normal delivery. Do not request
it again or skip CI.

1. Implement on a `feature/**` branch, run applicable local checks, and push directly. Do not push to `main`, create an untested PR, or use skip-CI markers. Slash-containing branches and documentation-only changes also run verification.
2. `Azure Deployment` restores/builds the solution and deployed-test project, runs policy/tooling tests, and runs unit/local integration tests with coverage. Authored Contracts/Core/Server source must reach **90% combined line coverage and 80% per module**. Generated `obj`/`bin` code is excluded; authored application files are not.
3. Deploy the feature commit to **the existing test environment**, then run deployed integration tests against its actual Functions host, Table storage, Service Bus and Notification service. Run the candidate suite and, on a fresh runner, the previously reviewed suite from an immutable main commit. The second runner checks out only main, including all project references, build inputs and the read-only client; it consumes no feature artifacts. Use test data in the real resources, without extra Azure test stacks, substitute queues or notification sinks. A workflow-wide concurrency lock covers build, deployment and both integration runners across feature branches. Both suites must see the exact feature SHA at `/health`.
4. Verify the current commit's terminal CI/CD result, including test deployment and integration. Fix failures; do not substitute a local pass, an older green commit, a skip or a running job for success. Coverage/TRX/read-only results are uploaded as run artifacts.
5. **After success, the branch author creates or reuses a ready PR to `main` and requests `5he11` using authorized `niobium-nz`.** The owner restored PR-only delivery and selected independent agent-driven review on 26 December 2026 (Pacific/Auckland). Verify reviewer assignment and explicitly hand the exact PR/head/base, candidate and independently pinned-main test receipts, and open concerns to a separate independent review agent. The trusted controller only authenticates deployment and publishes `Test deployment verified`. The independent reviewer performs exhaustive code and security reviews of every pushed PR candidate head, as described in [the handoff guide](pr-approval-handoff.md). Start inspection while CI runs; preserve exact source findings if the ready PR is not yet open. Use the genuine authorized `5he11` account and record actual model/effort, head/base, coverage, both outcomes and material findings in a formal decision only if warranted after all required checks. Monitor all submissions, threads and comments including supplementary native findings; fix concerns and repeat testing/review when head changes. Update from main as needed so the eventual merged tree is tested. Once actual current-head independent approval and required checks pass, merge without another routine permission request.
6. **A PR merge into main immediately triggers production deployment, followed by read-only deployed integration tests against production.** There is no independent production approval or verification gate at this stage; one may be added later. Production tests use the configured existing test invoice and real production service, with no data writes, provisioning, fixture creation, queue operations, sending, or cleanup. The merging agent must monitor deployment and production test results until they finish. A failure requires immediate investigation and a fix through the same feature/test/review/merge process; merging does not complete the task.

| Event | Result |
| --- | --- |
| Feature push, including docs-only and branch names containing `/` | Build, coverage, deploy test, candidate and trusted deployed integration, read-only client verification and readiness status; the author then creates/reuses the PR and requests the designated reviewer |
| Every PR candidate push, review/comment/update | Start exhaustive independent code and security review for the exact pushed head; handle feedback; repeat feature deployment/tests and current-head review/approval after each push and relevant updated base |
| PR closed **with `merged: true`** into main | Deploy the merge commit to production, then run read-only production integration; publish changed Contracts packages using the existing release rules |
| PR closed without merging | No production deployment or package publication |
| `Azure Deployment` manual dispatch on reviewed `main`, selected existing TEST/PROD, default unchecked incompatible-session option | Apply current approved environment settings to the eligible current release and run its corresponding integration/read-only proof; no new package publication or ordinary session mutation |
| Direct push to main | Prohibited. It is not a deployment trigger; branch protection must prevent it. |

The owner authorized normal production deployment after reviewed merges
while the service has no live service users. **Revisit the production approval
policy before the first public biller launch.** This decision covers deployment
and read-only verification. It does not authorize changing biller and billee data,
turning on public OAuth or bypassing repository protections. An external
tool may still require explicit authorization for a specific action. A tool
permission check is separate from GitHub's formal PR review.

The production job has no dependency on a second review/verification gate. Its trigger is the merged-PR event and it checks out that event's merge SHA. Production deployment and its tests share the production concurrency lock. Feature pushes never select production. Only repository-owned `feature/**` pushes enter the TEST deployment queue; WIP branches do not. The manual dispatch is for the existing tier and exact eligible reviewed current release, not an arbitrary source or historical run. Its incompatible-session option is reserved and currently unavailable; leave it unchecked. Test, production and package-release concurrency groups all use `cancel-in-progress: false` and `queue: max`, preserving running and pending work instead of replacing an earlier pending run. GitHub supports up to 100 pending entries per group; overflow is a platform cancellation that must be reported, not treated as success. Queue order is entry order, not a guarantee about dispatch timing.

The package workflow fetches the merge commit and its first parent, then compares their Contracts trees with `git diff`. Additions, deletions and renames into or out of Contracts are detected without the PR-files API's 3,000-file response cap. Missing history fails instead of silently skipping publication. Feature prerelease publication remains removed.

After an accepted Contracts upload, a separate credential-free `Verify signed public Contracts package` job waits for official NuGet indexing within a bounded interval, then verifies the public repository signature, exact package ID/version/source commit and dependency floors from the released project, and records a public SHA-256 provenance receipt. An accepted upload with indexing still pending is distinct from a failed publisher or invalid artifact. If readback fails, inspect the fixed verification category and rerun failed jobs only; do not rerun successful publication or create a new version merely because the public index is delayed. This readback has no Azure access or NuGet publication credential.

## Review and repository enforcement

[`scripts/delivery-policy.cjs`](../scripts/delivery-policy.cjs) implements exact-feature-run evidence, readiness status and pre-merge eligibility. It contains no PR-creation path. Its pre-merge check verifies recorded independent `5he11` approval of the current head, successful test deployment and a main ancestor without running as an independent production gate. The branch author owns PR creation and reviewer assignment. The agent must additionally handle review comments, including actionable conversation comments that cannot be classified automatically. It must not submit an approval merely to end its own wait for review.

[`pr-readiness.yml`](../.github/workflows/pr-readiness.yml) owns workflow readiness-status writes. Its token permits contents/actions reads and status writes, with no pull-request permission. Its checkout is pinned to `github.workflow_sha`, the immutable main commit defining that controller. It never executes feature code or downloaded artifacts. Feature deployment jobs have no status/PR write permission. The controller checks the run's repository, SHA, push event and workflow path, then compares the actual Git blob identities of the full canonical `PIPELINE_FILES` registry in the immutable reviewed [delivery policy](../scripts/delivery-policy.cjs) with its trusted main commit. A separately reviewed exact staged replacement is the only one-use transition from that registry; the controller authenticates the complete unchanged predecessor and exact changed paths. Only then does it accept successful build/deployment jobs, candidate integration and the separate trusted integration step pinned to that same main SHA. Green feature tests cannot replace the reviewed harness, and a failed triggering run cannot borrow success from an older run. If main advances between harness selection and certification, repeat verification against current main.

Keep implementation and formal approval in separate sessions. The owner chose independent agent-driven review through the genuine authorized `5he11` connection. Use actual GPT-6.2 Astra / Ultra normally, and record the actual reviewer model and effort in the review. Independent reviewer must cover all changed files and relevant source/configuration context with separate exhaustive code and security reviews, verify exact CI evidence, record limitations and findings across material priorities and decide whether approval is warranted, not rubber-stamp the author. Follow the handoff guide on every candidate push; do not treat a prior review as current. Native automatic code/security review is supplementary, not the required executor or substitute formal approval. Follow [the versioned handoff procedure](pr-approval-handoff.md), continue independent work during pending checks and verify actual review identity/state/current commit before merge.

Native automatic-review scope and trigger settings live in [Code review settings](https://chatgpt.com/settings/code-review), outside the repository workflows. The owner confirmed the following repository settings were saved on 2026-10-31 (Pacific/Auckland):

| Setting | Code review | Security review |
| --- | --- | --- |
| Automatic review | Enabled | Enabled |
| Review | All PRs | All PRs |
| Trigger | On every push | Whenever code review runs |

Native Codex code/security reviews may still appear under existing repository settings; inspect and address actionable findings as supplementary evidence. The owner-selected required executor is a separate identified review agent through `5he11`, regardless of automatic-review quota or settings. A reviewer assignment is different from the agent handoff.

Observe the genuine independent formal review on the exact pushed head before claiming approval. Inspect the recorded `5he11` author, decision, commit, actual model/effort and resolved findings. Native review summaries can supplement this evidence but do not supply the required agent handoff. Do not change native settings or branch protections merely to obtain a passing review status.

The listener becomes active only when installed on the default branch. The initial installation and changes to the protected pipeline definitions therefore require an explicit reviewed activation decision; they cannot certify themselves using branch code. Before main contains the deployed-test project, the candidate suite still runs, but the trusted runner reports the missing baseline and skips its tests. That skipped step cannot produce the required custom status: readiness explicitly requires a successful trusted step at the controller's immutable main SHA. Do not report the initial candidate run as a successful trusted-harness run. An administrator must decide how to install the reviewed controller/harness while retaining actual candidate test evidence and required approval. Do not silently weaken rules, bypass review or post a synthetic success status. This concerns pre-merge verification, not an independent production gate.

### GitHub environment setting names

Use common runtime names with independent values. Prefix inputs used only for
verification with `TEST_` even for production smoke tests. Keep
[runner inputs](environment-configuration.md#required-environment-settings)
out of authorization, Profile permissions and app settings.

<a id="retiring-customer-entra-access"></a>
### Retiring interactive biller Entra access

The interactive biller flow uses Identity assertions and Invoicing-issued MCP access
tokens. Preserve the separate Profile workload grant, Function App managed
identity and Azure deployment credentials. Removing a workflow reference
does not delete stored secrets or app registrations.

The original ChatGPT trial used two Entra registrations. Use purpose and
actual client configuration to identify them, since display names can change.

| Historical item | Role and disposition |
| --- | --- |
| **Niobium Invoicing TEST ChatGPT** | Entra OAuth client with the pilot callback and credentials. The current confidential client is configured in Invoicing and ChatGPT. |
| **Niobium Invoicing TEST MCP API** | Entra resource exposing the pilot delegated read and draft scopes. Invoicing now issues access tokens for the exact `/mcp` resource. |
| **Niobium Invoicing TEST** | Earlier plugin configured for Entra. Disconnect or replace a connection still configured with that issuer. |
| **Niobium Invoicing - TEST** | Name used for the later Invoicing OAuth check. Reuse it if the [current settings](authentication-rollout.md#chatgpt-verification-before-cutover) match, then reconnect. |

The owner required no period of parallel interactive biller access for this pre-launch
change. Neither interactive biller Entra registration is required for the new flow.
Before deleting any Azure registration, check for unrelated dependencies.
Keep the Profile API resource, managed identities and Actions OIDC setup.
The historical `INVOICING-EXCHANGE-TEST-SIGN-INS` vault entry no longer
selects the application or provides a shared test password. The current
[TEST flow](environment-configuration.md#synthetic-login-reader) uses fresh
synthetic accounts. No deletion of external resources is implied here.

### Public registration workflow

The [Azure deployment](../.github/workflows/azure-deploy.yml) uses
[the settings projection](../scripts/deployment_identity.py) in TEST and PROD.
Changes to a protected pipeline must be reviewed before activation. Stage the
new bytes as data in a separate PR. The main controller can then verify the
exact replacement against its immutable predecessor. After activation,
retire the one-time allowance and verify equality with main.

The release custody classifier is also a protected pipeline component. When a
new application descriptor uses a new codec, retain the existing default
refusal until its exact classifier successor has passed this preparation
process. For the typed registered-application-owned Billee command (#164),
credential-free tests compare the old and staged canonical contract on the
existing schema, prove the new request-only descriptor classification, and
reject unsupported methods, authority, model direction and serializer options.
Preparation adds neither the product endpoints nor an active classifier. Only
a later separate reviewed activation may install the exact staged blob and
remove its one-use manifest; only subsequent reviewed product work may publish
the new application descriptor. Never represent a new command as an existing
query merely to pass custody checks. Application config and migration remain
separate from these preparation/activation steps.

#### Review and activate the MCP workflow publisher pair

**Historical transition.** These hashes and steps describe the original
MCP permission rollout only. For any new publisher change, follow the
[current activation procedure](reviewed-release-activation.md) against the
actual protected registry and reviewed manifest. For current access settings
use [workflow permissions](environment-configuration.md#opt-in-to-biller-workflow-permissions).

The reviewed staging PR kept the exact blobs from publisher proposal
`fd6d5dc5efc5745cacf66967c6799ef1bb2c805c` as data, following
[#83 → #84](https://github.com/niobium-nz/Niobium.Invoicing/pull/84) and
[#100 → #101](https://github.com/niobium-nz/Niobium.Invoicing/pull/101).
The staging PR did not change either active file. Its one-use controller rule
read staged Git blob identities from immutable main without executing the
staged copies. The activation change installs both reviewed files and removes
that rule and both staging files from the resulting tree.

| Active path | Exact predecessor blob | Staged path | Exact replacement blob |
| --- | --- | --- | --- |
| `.github/workflows/azure-deploy.yml` | `1260ddf47578dcca077b69f061188620e47ee9dc` | `.github/reviewed-pipelines/azure-deploy.yml` | `edf85f0c0c69037ecd2b6883f11e33c060a405e5` |
| `scripts/deployment_identity.py` | `81713d9de3f54c08283ff302ddc5ec3fa010aae5` | `.github/reviewed-pipelines/deployment_identity.py` | `de2a2d6442ad1c5ec34bd574e475e102b7f4a01a` |

1. Keep `MCP_OAUTH_WORKFLOW_PERMISSIONS` unset in TEST and PROD during staging and
   activation. On activation's TEST run, the prepare job still reads the prior
   trusted-main settings helper. It cannot emit the new permissions output; an
   empty value is the compatible activation case. Do not use a feature helper
   for preparation, reinterpret the old OAuth mode, or activate extra grants
   as part of either infrastructure PR.
2. Get a normal staging feature run with successful candidate and independent
   trusted integration against the exact deployed TEST commit, successful
   `Test deployment verified`, and an independent current-head PR approval.
   Merge normally; verify the resulting production deployment and read-only
   checks. Re-read the new main commit; its two active paths must still match the
   predecessor blobs and its staged copies must match both replacement blobs.
   If any protected predecessor differs, stop; a newly reviewed stage is required.
3. From that confirmed main, create a separate activation branch. Install the two
   exact staged copies at their corresponding active paths byte for byte and remove
   the staged copies and one-use replacement rule/tests in the same change.
   Keep the settings helper in the permanent protected file set. Remove only the
   transitional checks; preserve exact-main equality, ordinary tamper and
   deployment-evidence tests, and the approved publisher/reviewer requirements.
   Verify both active blob IDs from the candidate tree before pushing. No other
   authenticated pipeline definition may differ.
4. On that exact activation head, require a fresh successful TEST publication,
   candidate and independently trusted-main integration, and
   `Test deployment verified` from the immutable staged main controller. Request
   the designated independent review of the exact head and merge normally only
   once repository checks, branch currency and approval are confirmed. Verify
   the resulting production run and read-only checks. Confirm the active blobs on
   main match the reviewed pair, no staged copy/exception remains, and subsequent
   head verification again requires exact main definitions.
5. Keep the original OAuth settings unchanged on activation. After compatible
   code and the publisher are both on main, use a separately authorized TEST
   opt-in and a fresh exact-head workflow run with the trusted journey harness.
   Verify both active and ungranted discovery and calls with synthetic records.
   PROD stays blank after activation and TEST verification; do not enable
   production permissions as part of this release.

**Rollback:** First clear the optional TEST variable (PROD remains blank) and
run the normal reviewed publisher for TEST. Confirm the original discovery and
verify removed scopes cannot be renewed; already-issued access tokens retain
their grant until expiry. This operational rollback does not restore either old
pipeline file or weaken required checks. If the pipeline itself must be
reverted, stage the last known-good pair under a new reviewed transition from
the exact currently active pipeline, then take a separately tested and approved
activation PR. A direct revert of protected file bytes fails exact-main
authentication. Do not hand-write readiness or change branch/environment rules.
Keep billee disablement and issued invoice data intact in either rollback.

This route authorizes only the pair of pre-reviewed bytes against the full
predecessor. Half a pair, an additional protected-file change, or a staged file
from feature fails closed. It does not replace successful real TEST evidence,
permit posting readiness by hand, or change any GitHub protection.

#### Removing obsolete authorization settings

Preparation and publication check the environment, resource group and
public hostname together before any vault access or Azure deployment
command, including when OAuth is disabled. Cleanup repeats the check.
The Azure site module retains omitted settings. The registration workflow
checks the deployed group list, exchange settings, OAuth enablement and
client configuration after provisioning. It removes only known stale
entries, including the old fixed bindings, and verifies the result before
publishing code. Unexpected names, aliases, missing settings and mismatched
values stop publication. The first switch can briefly disable pilot sign-in.
Removing a group changes authorization and leaves existing records intact.

#### Deployment authority

The `test` environment supplies deployment settings. No required deployment
reviewer or **Prevent self-review** setting is needed. GitHub still honors any
rules an administrator chooses to enable. Request `5he11` for PRs authored by
`niobium-nz`. GitHub's platform rule accepts one eligible current-head PR
approval. A PR review and a deployment decision are separate events.
This supersedes the proposed mandatory TEST deployment review. Check
the publication restrictions below before enabling shared TEST sign-in.

1. The workflow checks the exact run, feature commit, repository, branch,
   main revision, pipeline files, original publisher and rerun actor. Only
   maintainers and administrators publishing `feature/` branches qualify.
   Each runner repeats these checks from reviewed main before any candidate
   checkout or Azure login. Preparation captures one set of application,
   exchange, OAuth, Azure and fixture settings. Publication and both suites
   check the publisher identity and, where used, the interactive client
   secret against the prepared fingerprints. Start a new run from preparation
   after changing settings. Each TEST job reads `IDENTITY_EXCHANGE_RESOURCE`
   from the environment. GitHub may suppress a job output that contains
   the masked hostname. Preparation includes the exact resource URI in
   the publisher fingerprint. A change between jobs stops the run before
   Azure login. Keep the host masked and rerun all jobs when changing it.
2. The publisher and both suites use the same Actions Azure client, tenant
   and subscription. The deployment also uses these repository Actions
   variables in PROD. Each variable takes precedence over a same-named
   secret, including an environment secret. The shared principal has its
   combined Azure permissions from both tiers even when the GitHub
   federation subjects differ. Keep the runtime managed identities
   separate. A qualifying push can run code with those privileges
   and replace the TEST sign-in host before PR review. Limit repository
   write access, review changes before pushing and keep production data and
   credentials out of TEST. Checks in this workflow cannot constrain an
   altered workflow before it runs. Limit Azure federation to the intended
   repository and environment subjects.
3. The main checkout resolves a versioned Key Vault reference and client
   digest. It deploys the [Login reader role](../infra/test-login-reader.bicep)
   only in the Identity TEST resource group. The candidate receives no
   raw OAuth key or OAuth client secret from workflow inputs. This input
   separation cannot isolate permissions held by a shared Azure identity.
   Both suites use the same `TEST_NOTIFICATION_RECIPIENT` secret in `test`.
   Leave the saved ChatGPT settings in place when disabling OAuth. Only
   `read` and `read-draft` supply an interactive client ID, callback and
   secret to the trusted tests. A disabled deployment verifies that public
   discovery is absent and still exercises registration and exchange.
4. Both runners use the same registered TEST app IDs, exchange settings and
   designated invoice supplied by the TEST environment. The candidate
   exercises public discovery. Only the fresh checkout of immutable main
   receives the confidential OAuth client secret for the interactive test.
   Verify the public origin and running commit before using it.

#### Registration evidence and retention

A single `IDENTITY_APPLICATION_ID` is sufficient in TEST. All registered
apps offer verified email. The Invoicing service uses one Azure managed
identity for Profile GET and PUT. Identity trusts this client across all
apps in the tier. Invoicing enforces group membership and ownership before
using that access. In TEST the
Identity service stores the code in Login and sends no sign-up email.
Production uses Niobium.Notification. Production verification is read-only.

The [fixture](../src/Niobium.Invoicing.Deployment.Tests/RegistrationFixture.cs)
creates two unrelated users of the primary app in each suite. It verifies a
fresh Profile write, idempotent retry, conflict rejection, returning sign-in,
denial of an unknown group and a new invoice using the saved Profile. If
another app is registered, it also checks the first additional app and
cross-group denial. Local integration tests always exercise two groups.
The interactive test checks the registration page, returning sign-in and
preview in each exercised app.

The [TEST reader](environment-configuration.md#synthetic-login-reader)
requests only each fixture's newly generated key. The Azure assignment can
read the entire TEST Login table. It grants no write access or rights to
the User or Profile tables. The fixture records synthetic app and user
GUIDs and the creation time in `synthetic-registration-ids.jsonl`. Keep
addresses, verification codes and assertions out of artifacts. Cleanup
covers temporary invoices and billees. Identity accounts, Profiles and
their group reservations remain until the service owners retire them.
Never reuse or reset an existing account for these tests.

### TEST Identity exchange workflow activation

Use the [approved TEST hostname](authentication-rollout.md#chatgpt-verification-before-cutover)
and confirm the actual revision before accessing any synthetic fixture. Run
the application exchange checks with freshly verified users under two
registered applications. Require a new profile in each suite and a successful
repeat sign-in. Keep the production invoice verification read-only.

### Invoicing-owned MCP OAuth TEST workflow

Use the [TEST settings](environment-configuration.md#invoicing-owned-mcp-oauth-in-test).
The desired mode stays in the GitHub environment across deployments.
Both runners verify the expected HTTPS origin and commit before testing
discovery. An enabled run requires the trusted runner to complete sign-in and
code redemption. A disabled run must prove that discovery is unavailable.
Verify [ChatGPT](authentication-rollout.md#chatgpt-verification-before-cutover)
separately. Scope changes and rotation require deployment and reconnection.

### Production MCP OAuth

The [production publish step](../.github/workflows/azure-deploy.yml) reads
the [production settings](environment-configuration.md#production-mcp-oauth).
Interactive biller sign-in defaults to disabled. An unrecognized access setting or
incomplete enabled configuration fails before packaging. The approved origin
is `https://api.invoicing.niobium.co.nz`. The workflow registers one
confidential client with an exact callback and a limit of 16 authorization
starts per minute. The selected mode limits the client's scopes. The verified
user can act only for their own registered biller. The app receives the client secret's SHA-256 digest.

On first activation the Function App can restart as soon as its settings
change. Before provisioning, the workflow checks the existing production vault
in the selected resource group and creates the dedicated key if missing.
It verifies that the deployment identity can read a Base64 value of at least
32 bytes. If this check fails the workflow stops before changing app settings.
Confirm the Function App's managed identity has its own vault read grant.
The reviewed helper compares the configured key to the current value and
writes a new version only when needed. The Function App uses an explicit
versioned reference. Confirm readback and keep key material out of logs.

To activate or change access, set `MCP_OAUTH_ACCESS` in the Invoicing
`prod` environment after verifying all inputs. Deploy through the normal merged-PR workflow. For a settings-only change,
open **Azure Deployment → Run workflow** on `main`, select the existing tier,
and leave `revoke_incompatible_sessions` unchecked (default false). The
publisher resolves the eligible current reviewed release automatically.
Confirm the workflow's exact current-source admission, selected tier and
corresponding verification. Do not use historical workflow reruns to apply
settings or switch branches to select production.
Avoid editing the Function App directly because provisioning replaces those
settings.

Confirm the production job and its five read-only checks pass on that
commit. Follow the [private plugin verification](authentication-rollout.md#production-chatgpt-connection)
separately. Enabling the authority should make the public discovery metadata
available. A 404 on the verified host is consistent with disabled OAuth.
Check the selected environment, grant and deployed commit before rotating
credentials.

To withdraw access, select `disabled` and redeploy the current release.
Disconnect the plugin. Disabling OAuth pauses renewal. A session can resume
if the same configuration returns before its expiry. For permanent withdrawal
revoke the session or rotate the signing key to invalidate all sessions.
Changing `read-draft` to `read` blocks renewal of grants containing draft scope.
With the same signing key, issued access tokens retain their original scopes
until expiry, normally five minutes. Reconnect to obtain the new grant.
See [OAuth maintenance](authentication-rollout.md#oauth-maintenance).
The `OAuthTransaction` table and
expiry timer stay enabled independently, including on the first deployment
before sign-in. Cleanup visits one shard per minute. Confirm expiry before
retiring any storage or timer. Application exchange and Profile authorization
remain separate.

### TEST diagnostics workflow activation

The workflow refreshes the TEST runner's Azure login after deployment and
before preparing fixture credentials. Application Insights token preparation
runs in the deployed test fixture. The candidate job prints selected storage
recovery metadata for the exact deployed commit. The evidence artifact and
Actions summary carry the receipt.
[Azure deployment workflow](../.github/workflows/azure-deploy.yml) ·
[PR #31](https://github.com/niobium-nz/Niobium.Invoicing/pull/31)

PR #31 installs the staged workflow blob and retires the staging file and
pins. The immutable main controller authenticates the agreed predecessor and
target before certifying the activation run. Later releases authenticate the
active workflow and helper blobs against main, including the reporter.

Successful authenticated deployment-completion runs publish readiness for their exact feature SHA even when no PR exists. A draft PR can run independent read-only checks while deployment is queued; do not mark it ready or merge until the latest exact source has its verified candidate and independently pinned-main suites. Opening, synchronizing or marking a PR ready does not run a privileged readiness refresh: GitHub's [default public-repository policy](https://docs.github.com/en/actions/reference/security/securely-using-pull-request-target#default-policy-for-pull_request_target) restricts that event, and the existing completion path already certifies the exact commit. A later feature SHA has no qualifying success merely because an older commit passed. Keep the protected status and normal review rules unchanged. GitHub's [workflow_run documentation](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_run) explains the default-branch requirement and privileged-code boundary; its [concurrency reference](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#concurrency) documents `queue: max`. These source controls do not replace repository administration or establish that every workflow a write-capable collaborator could add is trusted; maintain independent review/protection and audit workflow permission changes.

GitHub can report successful jobs before their final step metadata appears.
Readiness rechecks the selected workflow attempt for up to 10 minutes and
45 seconds when the required jobs succeeded and their step evidence is
incomplete. A successful status requires both exact deployed test steps to
be completed successfully. Both status writes require a current-attempt
check. A superseded notification leaves status publication to the newer
attempt.

Required repository settings are PR-only main updates with no direct-push bypass, **one** required approval, stale-approval dismissal, up-to-date branches, and the required `Test deployment verified` status. Actions does not need permission to create or approve PRs; disable that repository setting to reinforce author-controlled creation. Verify the authenticated author before creating a PR: GitHub cannot request its author as reviewer and normally disallows formal self-approval. The owner has authorized `5he11` as reviewer when `niobium-nz` authors the PR. The current owner operating process designates a genuinely separate agent review through `5he11`, recording actual model/effort. Do not silently omit the reviewer or independent handoff, impersonate the account, substitute implementation-agent approval, or change platform protections. No CODEOWNERS approval requirement is introduced.

At the PR #6 installation the connected GitHub identity could not administer repository rules or Actions permissions. PR #6 installed the trusted listener through an owner-approved one-time exception, then restored the required custom status. Its production run [41157164240](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/41157164240) and all five read-only checks passed for merge `18323085062ad49abb62f85c6529e0b857037c9d`. The audit verified required `test` deployment, the GitHub Actions status, one approval, stale-review dismissal, resolved threads, up-to-date main and no bypass actors. The owner intentionally left signed commits disabled. Historical workflow PR creation is superseded by Q25. Verify external settings separately. Source changes do not configure them. GitHub Actions cannot prevent someone opening a PR manually before tests. Protected checks and the author/agent process enforce the intended review sequence.

## Real-environment integration and configuration

Use the [fixture inventory](environment-configuration.md#required-environment-settings)
for TEST inputs and [production read-only verification](environment-configuration.md#production-read-only-verification)
for the designated existing PROD invoice. Keep fixtures in Invoicing.
Notification runs its own service tests independently.

The TEST suites use the real Notification namespace and approved
`TEST_NOTIFICATION_RECIPIENT` mailbox. They never consume Notification's
outbound work queue. Invoicing processes dedicated [delivery and failure
receipts](invoice-lifecycle.md#provider-delivery-receipts). A saved enqueue
acknowledgement alone cannot establish recipient mail-server acceptance.
See [deployed verification and cleanup](integration-tests.md#deployed-test-environment-suite).

The test workflow reads and preserves its existing signing key instead of rotating shared authentication configuration for every run. Credential setup reads actual test resource metadata and keys; it does not create tables, queues or a separate test stack. The prior extra sink queue is no longer declared or used; incremental provisioning does not automatically delete old resources.

Before test provisioning, `scripts/test-resources.py configure` reads the existing data-account key with the workflow's Azure identity and exports the masked runner setting `APPSETTING_KV_STORAGETABLEOPTIONS__KEY`. The generic settings and Key Vault hooks supply the runtime SAS issuer through the existing vault. No application-specific secret parameter or test-only setting is declared in the reusable Function App module. This does not rotate a storage key or add a resource. Production keeps its existing GitHub environment-secret projection. The deployed resource-token case must prove the returned credential reads only its owned partition and rejects writes; a 503 response is a failure, not an unavailable-test skip.

Supply `TEST_INVOICE_BILLER` and `TEST_INVOICE_ID` together.
Both suites use the pair only to exercise existing invoice behavior. Keep the approved reference invoice in place.
Temporary case records are cleaned up separately.

The protected [fixture verifier](../scripts/read-only-fixture.py) resolves the
credential and runs the [HTTP verifier](../scripts/read-only-deployment.py).
Both the normal merge and manual current-release deployment use this path.
See the [production suite](integration-tests.md#read-only-production-suite)
for the unchanged allowlist. Production deployment writes configuration.
The subsequent tests must remain read-only.

[DeploymentInfo](../src/Niobium.Invoicing.Server/DeploymentInfo.cs) returns
status, commit, release run, attempt, publisher and compatibility markers at
`/health`. Match the [release provenance](release-rollback.md#release-identity-and-private-custody)
for package verification. The health endpoint alone cannot establish
dependency health or compatibility. Investigate a failed deployment through
the reviewed process. No automatic rollback or direct push is authorized.

## Provisioning and settings flow

Use [the Azure naming convention](https://github.com/niobium-nz/Niobium.DevOps/blob/f437f5a77dbec45296c0586b5bbe828d36eeb38b/docs/azure-resource-naming.md).
The resource group is `rg-niobium-invoicing-<env>` and the compact prefix is `niobiuminvoicing`.
Functions and vaults follow `<prefix>-<abbr>-<env>`. Packages use `<prefix>sts<env>`.
Application data and the `AzureWebJobsStorage` Blob and Table endpoints use `<prefix>std<env>`.

The owner confirmed the following design on 2026-11-05 (Pacific/Auckland). Environment selection changes resource names and configuration values through the same composition path. It must not require application-specific test branches in the reusable Function App module.

| Layer | Responsibility |
| --- | --- |
| `infra/function-app.bicep` | Function App-bound resources, including its plan, deployment storage, monitoring and vault, plus internal host settings. Accept generic `appSettings` and combine them with host settings; remain reusable across applications. |
| `infra/main.bicep` | Application-specific resources, including the data account and messaging resources. Derive their environment-specific settings and pass them through the generic module input. |
| GitHub workflow and environment configuration | Supply external settings and secrets for the selected environment through explicit runner `env` projection or reviewed exports. Merely creating a GitHub variable or secret does not automatically export it to the runner. |
| `infra/scripts` and `azure.yaml` hooks | Convert runner settings into the Bicep parameter and populate Key Vault through the existing generic convention. |

Evidence: [main.bicep](../infra/main.bicep), [function-app.bicep](../infra/function-app.bicep), [azure.yaml](../azure.yaml), [main.bicepparam](../infra/main.bicepparam), and [scripts](../infra/scripts).

1. The workflow chooses the GitHub environment and projects its inputs into runner variables. Application settings use `APPSETTING_`; settings whose values belong in Key Vault use `APPSETTING_KV_`.
2. The preprovision hook `SetAppSettings.ps1` discovers `APPSETTING_` variables, strips that prefix, backs up the parameter file and writes a generated `appSettings` array. Ordinary values use `readEnvironmentVariable(...)`. For `KV_` entries it writes an empty value: Bicep needs only the setting name to construct the vault reference, while the postprovision hook reads the actual secret directly from the runner. Secret values therefore do not enter the generated Bicep deployment parameters. The parameter file is temporary deployment input, not a file to commit after provisioning.
3. `main.bicep` concatenates supplied settings with settings derived from its application resources and passes the result to `function-app.bicep`.
4. The Function App module reduces the settings into an object. A `KV_` setting becomes a Key Vault reference: remove `KV_` from the app-setting name and replace underscores with hyphens in the vault secret name. It then unions the result with internal host settings. Azure resolves these references for the running Function App; the process receives the effective secret value through configuration.
5. The postprovision hook `SetKeyVaultSecrets.ps1` reads the Bicep outputs `keyVaultName` and `functionAppName`, finds the runner's `APPSETTING_KV_` variables and resolves the app in `AZURE_RESOURCE_GROUP`. It applies the same secret-name transformation and writes their values to that environment's vault. After every write succeeds, it explicitly refreshes the app's Key Vault references through the management API. A failed lookup, write or refresh fails provisioning. No vault settings means no lookup/refresh. It suppresses secret values and API response bodies in normal output.
6. `ClearAppSettings.ps1` restores the backed-up parameter file. No rollback/finally guarantee across failed hooks is established; inspect leftover generated content/backup after a failed authorized provision.

For example, the name `APPSETTING_KV_STORAGETABLEOPTIONS__KEY` becomes Bicep input `KV_STORAGETABLEOPTIONS__KEY`, Function App setting `STORAGETABLEOPTIONS__KEY` containing a vault reference, and vault secret `STORAGETABLEOPTIONS--KEY`. .NET configuration binds the resolved setting as `StorageTableOptions:Key`. The same transformation works for each environment using that environment's values and resource names. No credential value belongs in documentation or logs.

Follow generic composition when adding runtime configuration. Inspect the resource owner, workflow `env`, parameter generation, merge precedence, secret-population hook and runtime consumer first. Do not create a test-specific module parameter as a shortcut for a missing application setting. If a value is derived from an application resource, its ownership stays in the application composition layer; any new mechanism must preserve the reusable host boundary.

### Managed recipient-link signing in TEST

The TEST application composition projects `BILLINGOPTIONS__RECIPIENTLINKSIGNINGSECRETS__1`
through the reusable Function App's Key Vault reference. Before starting the
managed-operations deployment, provision `BILLINGOPTIONS--RECIPIENTLINKSIGNINGSECRETS--1`
in the existing Invoicing TEST vault and confirm the app's managed identity can
read it. The value is 32 cryptographically random bytes encoded as base64.
The app needs the resolved value to create and replay replacement links.
The TEST public billing endpoint uses the Function App's configured custom
hostname when it is bound, so the replacement URL addresses the public host
directly.
The TEST application composition enables managed issuance with the
compatible deployed harness.
For the [TEST activation](https://github.com/niobium-nz/Niobium.Invoicing/pull/70),
the operator verified that the secret was enabled in `niobiuminvoicing-kv-test`
and decoded to 32 bytes. The Function identity `niobiuminvoicing-id-test` had
the vault-scoped **Key Vault Secrets User** role. Recheck the current grant
and reference resolution if signing fails. Keep the value private.
Production activation uses an independently provisioned key.

### Table SAS configuration

The owner-requested correction reverts PR #11's test-specific Bicep parameter, secret resource and setting override. Both Bicep modules retain their original generic composition. The test runner's existing configuration step now supplies `APPSETTING_KV_STORAGETABLEOPTIONS__KEY` through the generic hooks. It reads the existing data account's first key, without creating or rotating a key, and masks it before exporting it. Production continues using its existing GitHub environment secret. There is one settings path in both environments; application-specific credential loading stays outside the reusable host module.

This value is an account signing key, not an already issued SAS or a new test-only credential. `SetKeyVaultSecrets.ps1` writes it to the existing `STORAGETABLEOPTIONS--KEY` secret. Bicep receives only the setting name and empty placeholder, and the host setting contains the generated Key Vault reference. Incremental provisioning does not delete the existing secret when its special-case Bicep declaration is removed; the generic hook now owns populating that same secret. App Service can cache versionless references for 24 hours, so the hook performs the documented [reference refresh](https://learn.microsoft.com/azure/app-service/app-service-key-vault-references#understand-rotation) after secret writes and before code deployment. This preserves immediate use of a changed signing key without restoring application-specific Bicep ordering.

The Function App binds this value to `StorageTableOptions.Key`.
Check the [Server project](../src/Niobium.Invoicing.Server/Niobium.Invoicing.Server.csproj)
and [matched framework source](niobium-integration.md) for current dependencies.

Historical PR #11 evidence uses Niobium 4.0.60. Its [AzureTableSignatureIssuer](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.StorageTable/AzureTableSignatureIssuer.cs) uses it to sign scoped Table SAS credentials returned through the resource-token endpoint. This is normal application runtime functionality for authorized callers, not code restricted to integration tests. That release used this issuer for application Table resource grants, including invoice-item ownership grants. Its [AzureTableClientFactory](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Database.StorageTable/AzureTableClientFactory.cs) continues using identity credentials for the server's direct Table operations.

The integration runner separately reads the same account key as `TEST_STORAGE_KEY` for creating, checking and cleaning up its own fixtures. It does not consume the host's runner setting or read this vault secret. The resource-token case obtains a scoped SAS from the actual Function App and probes that credential's read/write boundaries against storage. These three uses must be distinguished: host signing key, runner fixture credential and returned scoped SAS. This key is unrelated to invoice-link token derivation and Functions HTTP authorization keys.

Production's workflow projects its runtime signing key through `APPSETTING_KV_STORAGETABLEOPTIONS__KEY` from its GitHub environment secret and the generic hooks. PR #11 did not verify production `/rsas`; the production allowlist checks only health and designated invoice reads. Preserve that verification boundary when reporting evidence.

Do not run provisioning hooks merely to validate documentation. Settings and precedence are catalogued in [development](configuration-and-development.md).

## Declared runtime topology

| Component | Declaration / defaults | Limit of evidence |
| --- | --- | --- |
| Functions | Linux .NET 10 isolated, FC1 Flex Consumption, application selects 2048 MB instances and HTTP concurrency 2, max 10, alwaysOn false | Feature verification must confirm the actual settings; not a general load-capacity guarantee |
| Storage | Two Standard_LRS StorageV2 accounts: data/host dependencies and deployment package blob container | LRS is not evidence of recoverability from overwrite/delete; no application backup policy declared |
| Service Bus | Basic default, incoming queue `issueinvoicecommand`; 5-minute lock, 14-day TTL, max deliveries 10, expiry dead-lettering, sessions/duplicate detection/partitioning off | Both environments use their real external Notification service; tests do not intercept that service’s messages |
| Identity | User-assigned shared identity plus function system identity | Actual identity permissions outside declarations not verified |
| RBAC | Table Data Contributor, Blob Data Owner, Service Bus Data Owner, telemetry publishing and Key Vault read roles as declared; optional user/deployer assignments | External profile and Notification permissions require separate configuration |
| Observability | Application Insights linked to Log Analytics; host OpenTelemetry mode | Alerts, dashboards, retention and ingestion/cost behavior unverified |
| Key Vault | App-setting references; purge protection false in declared module inputs | Do not infer production policy or successful secret rotation |
| Network / browser | Public access and wildcard CORS declared for relevant resources; optional custom domain/managed certificate | No deployed firewall/edge/security audit performed |

Azure Verified Modules and API versions are pinned in Bicep. Some comments describe a container app, but the declared app is a Function App. [Application composition](../infra/main.bicep) provisions tables from the
[configured list](../infra/main.bicepparam) plus required application tables.
See [table settings](environment-configuration.md#application-tables-and-item-placement)
before overriding that list. No SQL migration, payment processor or local
Notification provider is provisioned here. The solution uses `infra/RBAC.bicep`, while Git tracks [rbac.bicep](../infra/rbac.bicep).

### Invoice request capacity

Application composition in `infra/main.bicep` selects 2048 MB and two concurrent
HTTP requests per instance in both test and production. The generic host module
owns those resource properties and exposes environment-agnostic inputs. The
10-instance limit and existing resources remain. This increases provisioned
memory per instance fourfold and the configured maximum from 5 to 20 GiB.
Actual usage-based cost depends on execution time and scaling; it is not a fixed
fourfold monthly-cost estimate. Azure also supplies a separate host/system buffer.
See [Flex instance sizes and billing](https://learn.microsoft.com/en-us/azure/azure-functions/flex-consumption-plan)
and [HTTP concurrency](https://learn.microsoft.com/en-us/azure/azure-functions/functions-concurrency).
Explicit concurrency prevents a memory-tier change from selecting the platform's
larger implicit HTTP concurrency.

The test ARM report confirmed 512 MB during repeated large-request timeouts/502s.
Pinned local Functions binding and real domain probes rejected the same input
without writes but showed substantial host allocation before domain validation.
The size/concurrency correction must pass the unchanged domain limit and both
candidate and trusted deployed suites; it does not claim a confirmed live OOM
cause. The snapshot format remains bounded to 16 MiB. A test with two outstanding
oversized requests requires clean 400 responses, no invoice/history writes and a
successful ordinary issuance afterward. Azure may route them to different
instances, so that deployed case alone is not a same-instance memory benchmark
or a general throughput guarantee.

## Telemetry, failure recovery and operating knowledge

Matched Niobium service defaults configure OpenTelemetry logs (formatted messages/scopes), ASP.NET/HTTP client/runtime metrics and tracing, service name/version/environment attributes, optional OTLP and Azure Monitor exporters. App code does not establish a durable correlation ID connecting request, invoice, queue and downstream provider. Message ID/full invoice identity help investigation, but do not constitute a complete tracing policy.

`GET /health` identifies the responding binary. The host has no `/alive` route. Framework health-check registration does not by itself test dependencies through this endpoint. The [incident guide](incident-diagnostics.md) describes two opt-in Azure Monitor rules, aggregate diagnosis and the limits of each signal. Use the [private operations page](operations/invoice-incident-page.md) for an exact invoice. Neither path authorizes replay.

The [TEST recovery rehearsal](recovery-rehearsal-operations.md)
captures and restores an owned fixture. Production backup scheduling,
whole-account restoration and on-call ownership still require operational
evidence. A successful health response does not establish recoverability.

**Proposed investigation procedure, not a verified recovery runbook:** identify the affected stage and full invoice identity; inspect authorized sanitized telemetry; compare invoice/items and enqueue/status outcomes; establish whether Notification/provider may already have accepted a send; then agree replay or repair with the owner. Do not automatically replay a dead-letter message or mark Delivered based on queue acceptance. Each may repeat side effects. Inspect message age, attempt history and failure cause before an authorized replay.

Q28 requires inventorying actual backup settings and proving restores in the existing test environment. Cost and test engineering targets of one hour maximum data loss (RPO) and four hours restoration time (RTO); these are not an advertised SLA. Assign operational ownership for uncertain-send investigations, backups and recovery. Ten-year invoice/history retention replaces five years; validate the proposed financial-year deadline, holds and privacy handling before purging. No evidence here proves automatic ten-year history, point-in-time table recovery or cross-region recovery. Start measurement with queue age, uncertain sends, delivery failures and processing latency; derive further capacity/support targets from usage.

The accepted downstream B02 policy retries uncertain provider submissions multiple times with exponential backoff and jitter within the 24-hour window using the same key and frozen payload. Hold unresolved outcomes afterward for investigation and an explicit resend decision when evidence is inconclusive. Retain confirmed-send suppression beyond the provider window; queue SDK retries do not implement this business recovery. Keep Q21's abandoned-writer safety rule. Before these changes in Niobium.Notification, establish equivalent feature/test/review/merge/production safeguards and appropriate reviewer permissions there (Q28 #5). Source approval does not configure external rules or authorize unsafe PR-triggered production jobs.

The [verified release restoration workflow](release-rollback.md) provides the separate exact-package compatibility and custody path, with a default read-only check and a separate explicitly selected restore. Retained package presence is not successful restore acceptance. The [28 December accepted compatible TEST recovery and return-current](release-rollback.md#accepted-compatible-test-recovery) establishes the actual same-compatible pair's package restoration and synthetic refresh/invoice continuity; the normal reviewed current-main TEST redeploy returned the environment with the full current-main suite passing. Select future targets only with their own current compatible evidence and applicable authorization; no historical rerun, future mixed-ABI or actual PROD restore acceptance is implied. Package publication, credentials and storage changes are not automatically reversible. Feature changes retain normal TEST verification and reviewed PR merges retain production deployment and read-only verification.

### Proposed TEST backup schedule

The [two recovery rehearsals](implementation-progress.md#b08-retained-copy-recovery-drill)
measured recovery of one owned invoice. They leave account loss and
sustained capture frequency untested.

A proposal from the recovery review is to start a TEST capture every
20 minutes and allow 15 minutes to complete and verify it. With one
missed start, the previous verified copy would be up to **55 minutes old**
just before the next one becomes usable. That estimate assumes a cutoff
at capture start, two 20-minute intervals, no extra scheduling delay
and completion within budget. It leaves five minutes against the one-hour
recovery point target. Measure the age of the latest verified cutoff
directly. A delayed or failed capture can exceed the target.

This schedule is a proposal. Before a wider rehearsal, identify an
approved TEST backup destination with independent access control and
a recovery operator. Rehearse loss of access to the original account,
verify restored data and measure elapsed time against the four-hour
recovery target. The proposal establishes no production schedule,
retention guarantee or SLA.

#### Comparing capture intervals and cost

The earlier 30-minute proposal allowed 20 minutes from scheduled start
to verification. One missed start could leave the newest verified copy
80 minutes old. Both scenarios below assume the cutoff matches
the scheduled start and the next successful capture finishes within budget.
Monitor the age of the **newest verified** copy. The earlier proposal
suggested an alert at 50 minutes. [Scheduled jobs](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#schedule)
can be delayed or dropped.

| Start interval | Verification budget | Maximum age on schedule | Maximum age with one miss | Captures in 30 days | Azure estimate in NZD | Runner estimate in USD |
| --- | --- | --- | --- | --- | --- | --- |
| 30 minutes | 20 minutes | 50 minutes | 80 minutes | 1,440 | 0.03 or 0.30 | 17.28 |
| 20 minutes | 15 minutes | 35 minutes | 55 minutes | 2,160 | 0.04 or 0.45 | 25.92 |

These are historical planning estimates for **one synthetic invoice**.
The model uses the [224,265-byte copy](implementation-progress.md#b08-retained-copy-recovery-drill),
seven days of active copies and seven further days of
[billed soft deletion](https://learn.microsoft.com/en-us/azure/storage/blobs/soft-delete-blob-overview#pricing-and-billing).
Steady-state storage is about 0.151 or 0.226 decimal GB respectively.
The 14-day cost assumption is separate from the [invoice retention
requirement](decisions-and-risks.md#proposed-retention-review).

The Australia East budget used [Azure retail prices](https://learn.microsoft.com/en-us/rest/api/cost-management/retail-prices/azure-retail-prices)
recorded on 1 December 2026 NZDT. Each capture assumes 80 Table reads,
four scans or lists, one Hot LRS Blob write and one verification read.
The two Azure values in each row use different Table meters.

| Historical meter in NZD | Per 10,000 reads | Per 10,000 scans or lists | Per 10,000 writes | Per GB-month |
| --- | --- | --- | --- | --- |
| Table Standard LRS | 0.0006 | 0.0006 | — | — |
| Table Account Encrypted LRS | 0.0129 | 0.2313 | — | — |
| Hot LRS Blob | 0.0078 | — | 0.0979 | 0.0356 |

The [Linux runner](https://docs.github.com/en/billing/reference/actions-runner-pricing)
estimate assumes two fully billed minutes per capture at US$0.006 per
minute. Verify current rates, applicable meters, actual reads and scans,
transfer, monitoring, export size and runner duration before budgeting
for an account. These figures establish neither a cloud bill nor an
approved schedule.

### One-use MCP Billee protocol transition

**Historical transition to wire version 2.** The instructions below describe
the original cutover. Current staging files can belong to a different
transition. Use [reviewed release activation](reviewed-release-activation.md)
to determine which changes are staged and which are active.

The inert files in `.github/reviewed-pipelines/` prepare the publisher and
workflow together. Their exact Git blobs and the complete unchanged predecessor
are pinned by the reviewed delivery policy. Merge this preparation with the
currently active workflow unchanged. A separate activation PR moves the exact
staged bytes into their active paths, removes the one-use exception and staged
copies, and verifies the old runtime again. Do not combine that activation with
the breaking runtime change.

Only the renamed runtime carries `config/mcp-wire-version.json` with exactly
`{"billeeWireVersion":2,"privatePersistenceVersion":1}`. A missing manifest
denotes version 1; no other manifest is accepted. Private persistence ABI 1
preserves the existing draft and issuance JSON bytes and request/review hashes.
The DTOs visible to MCP callers use only Billee names; the private codec is not
a legacy public schema or OAuth alias. TEST fetches this as static data at the authenticated
candidate SHA and sends the resulting version to the candidate and independent
trusted verifier regardless of optional OAuth scopes. PROD reads it from the
approved merged checkout. A version 2 runtime must report both exact versions
and its commit in `/health`. Version 1 retains customer wire names. Version 2 uses only
Billee wire names, including with no optional grants. The publisher rejects a
workflow permission list inconsistent with the selected schema.

Before the first version 2 deployment per tier, the publisher packages locally,
closes only the MCP endpoint and OAuth authorization server via exact Function
App settings, verifies the settings and public 404s, waits out the bounded
prior access token and Functions invocation timeout (the tracked FC1 default is
30 minutes, overridden only by an explicit finite setting), then performs a count-only query of the old
physical `CustomerDisablement` table using the existing tier-scoped deployment
key. An existing marker or incomplete evidence fails closed; perform a separately
verified marker migration when needed, never delete evidence to pass the gate.
A populated `InvoiceDraft` or `InvoiceIssueOperation` table and Billee creation
fingerprints are legitimate records. The reviewed private ABI keeps their exact
stored representations and allocation/retry semantics unchanged; neither inspect
nor rewrite them to pass the wire naming transition. The same fence is part of provisioning inputs,
rechecked after provision, and retained until the new binary reports wire version 2,
private persistence ABI 1 and exact commit. Only then restore the selected policy and verify endpoint and
discovery behavior; the existing candidate/trusted test suites still run.
A failed cutover leaves the fence closed for operator review. Subsequent
version 2 revisions do not recheck the original marker table after a verified
wire-2/private-persistence-1 deployment. The private client reconnects
with its new grant; old customer-scope refreshes cannot authorize renamed
billee management. No broad credential rotation is part of the transition.
