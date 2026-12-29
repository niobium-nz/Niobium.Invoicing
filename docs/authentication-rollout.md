# Authentication redesign rollout and acceptance

[OAuth design](authentication-and-mcp-oauth.md) | [Documentation index](README.md)

## Registration policy

[Public enrollment](identity-business-binding.md) applies equally to TEST
and PROD. Each group has its own Identity app. A new interactive biller
completes registration after sign-in and before OAuth resumes. An existing
biller proceeds directly. Private Service Bus producers never use that form.
Keep production sign-in disabled until the environment-specific grants,
credentials and interactive biller account flow have been verified. Historical pilot
results cannot establish readiness for public registration.

## Baseline and remaining work

The [registration API](identity-business-binding.md#register-a-biller)
and browser form share one domain. Identity offers free verified email
sign-up before biller registration. The [registration release](implementation-progress.md#public-registration-verification)
exercised the API and returning sign-in in TEST. Record enabled browser
OAuth, actual ChatGPT use, each additional deployed group and production
readiness separately. No second group is required for a one-group launch.

Before production onboarding, confirm the [Identity verification sender
and template](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/email-registration.md#production-delivery)
for each group, as well as Profile read and write access. For verification
email the Notification tenant is the logical app. For an invoice email it
is the biller. Production verification must never create a test account
or send a test code.

## Work packages

### Invoicing OAuth implementation

The Core transaction model and domain implement pending browser sessions, bounded login attempts, S256-bound single-use authorization codes, short expiries and conditional Table updates. Independent workers can read the same transaction without sharing memory. The component expects already-validated requests and business grants; it does not itself register clients, verify Identity or authorize users.

The authorization code flow accepts an explicit static client registry and one
canonical MCP resource. It checks the exact callback, resource, requested scopes
and S256 challenge before creating a login transaction. Public clients redeem
with PKCE. A confidential client must also supply the secret that matches its
configured SHA-256 digest. A stored grant can only narrow the scopes requested
before sign-in.

A scoped access-token component uses a dedicated MCP signing key and exact issuer
and resource identifiers. Token validation projects only the granted scopes plus
the authenticated subject, biller and management group. Issuance uses the client
and resource recovered from the redeemed code. Local HTTP tests redeem codes and use
temporary tables to verify draft permissions, biller and group ownership, and
attribution to the authenticated subject.

Local requests to `/oauth/token` cover public and confidential code redemption,
invalid client credentials, invalid resources, mismatched callbacks and replay.
Confidential clients can use HTTP Basic or form credentials. Duplicate fields
and mixed credential sources are rejected. The endpoint returns OAuth JSON
with cache prevention when the code flow and issuer are registered.

The browser boundary renders a sign-in form after validating the static client
and exact callback. The form is tied to a secure browser cookie and the stored
transaction. The callback carries the issued code, original state and configured
issuer. Request errors return to an already-verified callback with the original
usable state and issuer. The local browser test uses a substitute sign-in service
for the Identity boundary and exercises the real Table transaction and code redemption.

Local discovery checks verify that the bearer challenge, authorization-server
metadata and protected-resource metadata use the configured identifiers. The
metadata advertises S256 and the authentication methods of the registered clients.
The unauthenticated challenge offers draft scope when all registered clients
allow it. Sign-in grants only the requested scopes that the registered
client may request. The browser authenticates the selected application
through Identity in the same environment. Existing username and password
sign-in and [one-time email verification](identity-business-binding.md#sign-up-or-return-with-a-verified-email)
both require a signed assertion for the selected application.
[Identity authentication contract](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/README.md)

The Functions worker composes the authority when `InvoiceMcpOAuthOptions:Enabled`
is set. The setting is off by default. Enable it with the canonical issuer and
MCP resource, static client registrations, a dedicated Base64 signing key and
`MaximumStartsPerMinute`. OAuth admissions use one shared limit per registered
client, with a total configuration limit tied to cleanup capacity. The function
visits one of 256 storage shards each minute and deletes expired rows with their
recorded ETags. A full rotation takes 256 minutes. Both TEST and production
keep the `OAuthTransaction` table and cleanup schedule when OAuth is turned
off. Outstanding rows can expire without retaining client or signing settings
in the application. Verify expiry and cleanup before retiring maintenance.

The candidate deployment exercises public discovery. The trusted runner
checks interactive login on the deployed host when enabled. Each suite
verifies the expected build, application exchange and cross-biller denial.
Use only synthetic TEST accounts for verification. Keep the approved
mailbox, invoice fixtures and synthetic Login reader out of runtime settings.

### ChatGPT verification before cutover

Use a private TEST plugin for this check. Identify an existing connection by its issuer and resource using the [historical client guide](delivery-and-operations.md#retiring-customer-entra-access). Confirm the [public health endpoint](https://test.api.invoicing.niobium.co.nz/health)
reports the selected feature commit before signing in. Each deployed suite
checks this public origin even with the authority disabled. A DNS error
means the hostname could not be resolved. Only a verified host returning
404 on discovery is evidence of the disabled path.
The sign-in page authenticates
the chosen TEST account through Niobium.Identity. The Profile
workload grant is independent of the ChatGPT client.

1. Open [ChatGPT Plugins](https://chatgpt.com/plugins) on the web and choose
   **+ → Add custom MCP server**. Use OAuth with a predefined confidential
   client. Enter the TEST client ID and secret in the protected connection
   settings. Choose a dedicated ID and generate a fresh random client secret
   in a password manager if this is a new registration.
2. Use the following settings for the four base tools. Prefer automatic
   discovery once TEST is enabled. If the form asks for the individual
   values, use the exact URLs below.

| Field | TEST value |
| --- | --- |
| Server URL and Resource | `https://test.api.invoicing.niobium.co.nz/mcp` |
| Authorization server base | `https://test.api.invoicing.niobium.co.nz` |
| Authorization URL | `https://test.api.invoicing.niobium.co.nz/oauth/authorize` |
| Token URL | `https://test.api.invoicing.niobium.co.nz/oauth/token` |
| Token endpoint auth method | `client_secret_basic` (HTTP Basic). The endpoint also accepts `client_secret_post`. Use one method per request. |
| Registration URL | Leave blank. Registration is static. |
| Grant and PKCE | Authorization code with `S256` |
| Scopes (one per line) | `invoicing.mcp.read`<br>`invoicing.mcp.draft` |
| Base scopes | Select both above for the four base tools. In a space-separated field use `invoicing.mcp.read invoicing.mcp.draft`. For a read-only check request only `invoicing.mcp.read` in both fields. |

3. Copy the exact redirect URI shown by ChatGPT to `MCP_OAUTH_CALLBACK`.
   Do not guess a callback ID. In the Invoicing `test` environment, set
   `MCP_OAUTH_CLIENT_ID` and the two secrets `MCP_OAUTH_CLIENT_SECRET`
   (same secret as ChatGPT) and `MCP_OAUTH_SIGNING_KEY` (separate, random
   Base64 key decoding to at least 32 bytes). Set `MCP_OAUTH_ACCESS` to
   `read-draft` for the four base tools, or `read` for read-only access. For a
   read-only connection request only `invoicing.mcp.read` in ChatGPT.
4. Run the current reviewed [TEST workflow](delivery-and-operations.md#invoicing-owned-mcp-oauth-test-workflow).
   Confirm the exact deployed commit and the public discovery result.
   Verify that the trusted runner completed the registered-client sign-in,
   role and ownership checks. HTTP 404 on the verified
   [metadata URL](https://test.api.invoicing.niobium.co.nz/.well-known/oauth-authorization-server)
   indicates disabled discovery. A green disabled test cannot demonstrate
   a working connection. If the form cannot discover tools while disabled,
   finish the manual fields, enable the reviewed deployment and retry.
5. Install the plugin, select it with `@` and connect. Record the commit,
   tool names and results only. Exclude credentials, callback queries,
   bearer tokens and biller and billee data. Keep a second eligible deployment
   enabled with the same configuration and verify the interactive result
   again. To turn it off, select `disabled` and redeploy TEST.

#### Sign in and register a TEST biller

1. Verify the sign-in origin is `https://test.api.invoicing.niobium.co.nz`.
   Choose **Sign in or create a free account with email** and the registered
   management group. Request a code for a fresh synthetic address. In TEST
   [read the code from the exact Login record](environment-configuration.md#synthetic-login-reader)
   and enter it in the same form. There is no TEST sign-up email. Returning
   password users can still use the original sign-in. A new user needs no
   shared username or password. Never enter the OAuth client secret into
   the sign-in form or use the notification mailbox for sign-up.
2. A valid first-time user sees **Register as a biller**. Enter synthetic
   business details. Confirm the business name, currency, culture and time
   zone, then submit. Correct any reported errors. Cancel returns to the
   client without a code. Retry the original information after an uncertain
   response. A successful registration cannot be overwritten here.
3. After successful registration or returning sign-in, verify the browser
   displays **Signed in successfully**. Select **Continue to ChatGPT** within
   two minutes. ChatGPT may return to Plugins: check there that the connection is
   active. A returning biller should not see the registration form again.
   Use the user's own invoice, draft and billee for follow-up checks.
   A fixture belonging to a different biller should be inaccessible.
   A new billing profile alone supplies no existing billee, invoice or
   draft. Arrange authorized synthetic data for that biller before the
   [four-tool check](#check-the-four-tools-in-chatgpt).

#### Check the four tools in ChatGPT

This check covers the base tools only. See [the grant matrix](mcp-workflow-authorization.md)
for additional opt-in tools and verification.

Use the synthetic invoice ID and saved draft UUID owned by this biller.
Use this check only with the read and draft scopes. The saved draft
supplies an owned synthetic billee ID. Keep the identifiers private.

> @Niobium Invoicing - TEST use get_invoice_status for `<invoice ID>` and
> get_invoice_draft for `<saved draft UUID>`. Use the returned
> `content.billeeId` for preview_invoice_draft with one line, quantity 1
> and unitPriceCents 1000. Verify NZD, a NZ$10.00 subtotal and a total equal
> to the subtotal plus the returned tax. Stop if any check fails.
>
> Generate one new draftId UUID. Call create_invoice_draft for that billee
> with the same quantity and unit price, subject "OAuth TEST" and description
> "Synthetic TEST line". Repeat the identical request with the same new
> draftId. Call get_invoice_draft with that new ID and check that the ID,
> creation time and content match both save results. Report only pass or
> fail for each operation. Stop at the first error.

The explicit description avoids a required-field prompt in ChatGPT.
The [preview](../src/Niobium.Invoicing.Core/Flows/InvoiceDraftPreviewFlow.cs)
reads the current Identity TEST biller profile. Verify the expected rate
independently before treating the preview as a tax calculation test.
[Recorded ChatGPT results](implementation-progress.md#b10-invoicing-owned-mcp-oauth)

### Production ChatGPT connection

1. Confirm the registered application for each production group and the
   [workload grant](identity-profile-environments.md). Prepare the client
   separately. Confirm registration and sign-in in TEST before enabling PROD.
   A production smoke-test identity must never select eligible users.
2. In [ChatGPT Plugins](https://chatgpt.com/plugins), choose **+ → Add custom MCP server**.
   Use a separate private plugin such as **Niobium Invoicing - PROD**.
   Select OAuth with a predefined confidential client. Choose a unique
   production client ID and a new client secret. Copy the exact redirect URI
   from this plugin to `MCP_OAUTH_CALLBACK`. If discovery is unavailable,
   use manual configuration and defer connection until after deployment.
   Never guess a redirect URI.

| Field | Production setting for the first connection |
| --- | --- |
| Server URL and Resource | `https://api.invoicing.niobium.co.nz/mcp` |
| Authorization server base | `https://api.invoicing.niobium.co.nz` |
| Authorization URL | `https://api.invoicing.niobium.co.nz/oauth/authorize` |
| Token URL | `https://api.invoicing.niobium.co.nz/oauth/token` |
| Token endpoint auth method | `client_secret_basic` (HTTP Basic) |
| Grant and PKCE | Authorization code with `S256` |
| Registration URL | Leave blank for this static client |
| Scopes and Base scopes | `invoicing.mcp.read` in both fields |

3. Complete the [production settings](environment-configuration.md#production-mcp-oauth).
   Set `MCP_OAUTH_ACCESS` to `read` last, then [deploy the current release](delivery-and-operations.md#production-mcp-oauth).
   The five automated production checks cover health and invoice reads.
   Verify the ChatGPT connection separately.
4. Select **Connect**. Check that discovery identifies the server and
   resource above. On the Invoicing sign-in page, verify the origin
   `https://api.invoicing.niobium.co.nz`. Use your production
   Niobium.Identity account for the selected group. A returning password
   user can use their existing credentials. Verified email uses a one-time
   code sent through Notification. First-time registration saves a profile. Reserve that action for intentional biller
   onboarding, outside the production smoke check. Keep the client secret in the
   connection settings. Once **Signed in successfully** is displayed, choose
   **Continue to ChatGPT** within two minutes. The sign-in result confirms
   Invoicing authentication, not a finished ChatGPT connection. A redirect back
   to Plugins is expected; verify the private plugin is connected there.
5. Use `get_invoice_status` with an approved existing invoice owned by this
   biller and group. Check the known status. The other read tools are
   `preview_invoice_draft` and `get_invoice_draft`. Confirm the biller's
   currency and tax policy before relying on a preview. Keep invoice tokens,
   credentials, callback parameters and biller and billee data out of the evidence.
6. To allow saving real drafts, select `read-draft` and deploy again. Add
   `invoicing.mcp.draft` as a second line in **Scopes**, select both base
   scopes and reconnect. Check that `create_invoice_draft` is available.
   Reserve synthetic draft writes and retry checks for TEST.
7. For the approved production billee and invoice workflow, add the
   separately approved scopes to this same private plugin (in both **Scopes**
   and **Base scopes** as appropriate): `invoicing.mcp.directory`,
   `invoicing.mcp.billees`, and `invoicing.mcp.issue`. Keep the existing
   read/draft settings. The corresponding environment variable is
   `MCP_OAUTH_WORKFLOW_PERMISSIONS=directory,billees,issue`.
   Enable issue only with the actual reviewed compatible writer and Portal
   reader. The former scoped-new-write requirement is superseded by the
   28 December original-layout decision; keep historical scoped readers. An existing access/refresh token cannot expand its grant;
   reconnect through the existing OAuth flow with explicit scopes. Verify
   recorded grant and tool discovery without creating real billees or
   invoices, payment, notification or cancellation.

### ChatGPT MCP plugin updates

Treat **tool metadata**, **OAuth client configuration**, and **user grants**
as distinct. The service owns validation and can challenge a stale/insufficient
token, but the ChatGPT client owns schema discovery and the interactive
sign-in flow. This runbook avoids asking every customer to know when to
manually disconnect or recreate their plugin.

1. **Classify the change.** Keep OAuth scope identifiers stable when their
   authorization semantics are unchanged, even when wording or code changes.
   Neither a normal deployment nor an additive description/tool change should
   intentionally revoke existing sessions. A truly new or broader permission
   must be requested explicitly and authorized; a refresh token cannot enlarge
   the original grant. Keep active/approved tool definitions working during
   client metadata transitions for external customers, or prepare a separately
   compatible staged endpoint for a breaking change. Do not infer tool metadata
   availability from the server's deployment status.
   The hosted [MCP release compatibility workflow](https://github.com/niobium-nz/Niobium.Invoicing/actions/workflows/mcp-release-compatibility.yml)
   now compares the exact reviewed baseline and candidate server discovery on
   relevant pull requests, using the same synthetic SDK instrument on both
   revisions. It captures actual OAuth scope identifiers, the minimum sufficient
   grants for each tool, checking visibility remains present for every larger
   scope grant (a non-monotone disappear/reappear fails export), input/output
   schemas, exact issuer/endpoint identifiers,
   authorization capabilities, declared Functions transport routes/methods and opt-in client-registration profiles. The visibility experiment observes tools/list only; real tool execution authorization and effects remain separate deployed proof. The copied instrument builds its own synthetic request, middleware and JSON/SSE parser rather than depending on each revision's other test helpers. Its direct route invocation does not replace deployed Functions routing, actual environment settings or ChatGPT client acceptance. A newly
   supported registration mode (including a signed CIMD profile when present)
   requires interoperability review, not automatic revocation.
   Review the linked JSON report when a breaking or not-provably-compatible
   change is flagged; unchanged complex schemas and description-only changes are ignored, but a change inside any complex or unknown schema context is explicitly reviewed because interacting keywords can alter previously accepted/emitted values. New operations (including reads) available to existing consent require review of data and permission meaning; additions requiring a new permission do not silently expand an existing grant. Proven compatible additions require no repeated operator maintenance. For a manual diagnosis, run the workflow on
   main (previous first-parent release automatically), or provide an explicit
   ancestor SHA to compare a particular revision. Reports are versioned by
   source commit, use fictional identities and never contain real client
   credentials or records. A schema difference does not itself justify revoking
   OAuth grants; that separately evaluates stored consent against the target
   client configuration as specified by #134.
2. **Private custom MCP development.** Verify the exact deployed revision and
   discovery, then open the existing connection in [ChatGPT Plugins](https://chatgpt.com/plugins).
   Refresh its tool metadata and confirm the actual tool names, descriptions,
   argument and result schemas in a fresh conversation. If authentication
   configuration changes, edit the existing client/scopes when supported and
   authorize again; otherwise prepare a supported replacement, preserve the
   exact registered redirect/client settings, verify it, and only then remove
   the obsolete connection if the owner approves. Do not create a different
   account, expose a client secret in chat, or instruct users to rotate credentials
   simply because the current access token expired.
3. **Published plugin (future external customer distribution).** Use the
   supported existing-plugin [staged MCP update workflow](https://developers.openai.com/plugins/deploy/submission#update-your-mcp-server)
   for changed auth/server/scopes: stage the full configuration, verify the
   linked provider/callback, connect and scan the staged tools, review findings,
   and publish the verified update when authorized. Keep the live server
   compatible with the currently approved tool definition while tools are
   held/cached. OpenAI documents that publishing a staged MCP configuration change,
   including a URL-only change, prompts an OAuth user to reconnect in chat
   when fresh authorization is needed; existing access tokens can work until
   renewal and metadata can be cached. Users do not need to reinstall. At the
   same URL and unchanged authentication settings, eligible hosted tool updates
   are scanned daily and can become available without a new package upload;
   keep incompatible changes off the live server until ready because staging
   does not pause the live scan. The supported changed-configuration path is
   currently documented in the existing plugin dashboard. Do not publish publicly merely to
   test this procedure, and do not represent the private TEST procedure as a
   verified published customer UX.
4. **Run and verify.** Confirm exact deployment commit, OAuth discovery and
   scope/tool selection. A valid existing TEST connection should renew after
   access expiry without needless sign-in. Missing/invalid tokens and valid
   tokens with an available missing scope should drive the documented challenge
   flow; a client without access to that scope, wrong tenant/biller, or domain
   refusal must not be sent into a misleading consent loop. Use synthetic TEST
   users/grants when deliberately invalidating an old refresh session or
   testing a new permission. Verify actual ChatGPT reconnect/consent UI where
   the client supports it; record a specific platform limitation rather than
   claiming a successful silent or automatic reconnect. Verify grants and
   metadata again after any user sign-in (use the intended account, then
   **Continue to ChatGPT** from the successful Invoicing sign-in page).
5. **Recover safely.** If an expected invoice or billee is missing, follow the
   [read-only account and search checks](invoice-mcp.md#finding-an-expected-invoice-or-billee)
   before treating it as an authentication failure or creating another record.
   A correct shared-service release does not itself verify the user's private
   connector account, owned read or published same-listing update.
   If metadata is stale, refresh/re-scan or correct the
   staged configuration, not the user's saved invoice or OAuth data. If a
   genuinely invalid grant is presented, the resource sends a discovery
   challenge and the client can guide the user through reauthorization. A
   refresh-family revoke is scoped to that family; existing valid access JWTs
   otherwise retain their short expiry. Keep real session revocation, key/client
   rotation, public publication and changes of identity within their own
   authorized scope. Never use production invoice creation, draft modification,
   payment or notification as an authentication smoke test.

Primary references: [OpenAI MCP authentication](https://developers.openai.com/plugins/build/auth),
[private tool metadata refresh](https://developers.openai.com/plugins/deploy/connect-chatgpt#refresh-metadata),
and [published MCP configuration update](https://developers.openai.com/plugins/deploy/submission#update-your-mcp-server).

### Optional release reconciliation (installed workflow, execution not qualified)

Ordinary compatible releases do not invalidate sessions. The reviewed current-release
CI/CD workflow installed by #169 exposes a **Revoke incompatible sessions** checkbox, off by
default. The optional destructive selector is currently unavailable because the
workflow has no supported trusted proof of external ChatGPT reconnect/renewal for
the exact intended same-tier registration and OAuth policy. Selecting it fails
before deployment or session mutation; ordinary manual deployment works without
it. The goal is a single CI/CD selection, not an operator script or manual grant
selection. Before the explicit option can eventually reach the deployed authority,
the same workflow compares the current reviewed merged source and its exact
first-parent baseline with the credential-free [MCP release compatibility job](../.github/workflows/mcp-release-compatibility.yml).
The job captures synthetic actual discovery and emits a classified contract
report, both revisions and a SHA-256 digest. Failure to produce exact report
provenance refuses the opt-in path; it does not block normal deployment.

For supported JSON Schema values and bounds in the credential-free
[release compatibility report](../scripts/mcp-release-compatibility.py), compare JSON
numbers by their exact mathematical value, not rounded binary floating-point
approximations; this is not general metadata or annotation validation. Equivalent number spellings are equal, while
numbers, strings and booleans remain distinct. The report distinguishes input
bounds that narrow accepted values and output bounds that widen returned values
from the reverse, compatible changes. Missing bounds are unconstrained;
explicit null, boolean, malformed bounds and fractional or negative collection
or string counts require review rather than a compatibility conclusion.
Unrepresentable or nonfinite JSON numbers refuse the report. This is synthetic
source-contract comparison only, not client acceptance or an authorization,
session or publication decision.

After a successful deployment and its existing tier-specific verification, the
reconciliation component independently checks the exact live release, discovery,
effective client registry, application groups, signing reference and resource.
This is server evidence, not proof that an external existing/replacement client
can request the new registration. A trusted same-tier representative-client
acceptance bound to its precise intended registration/policy is required before
revocation; #134 stays open pending this qualification. Source-only #135 and a
healthy server cannot substitute for it. A future admitted operation must write
and independently read back a new immutable private intent using exact source,
run/attempt and client-proof provenance before changing any family. A prior intent at the same exact run/attempt coordinate or an
unreadable/unwritable destination cannot admit that coordinate again. A future
attempt has different coordinates, so unresolved earlier intent/outcome recovery
must be established before enabling the destructive selector (#134). The outcome
is kept separately; intent without a verified terminal outcome is indeterminate,
never success or proof of zero changes. The internal executable also refuses
mutation before reading inputs, constructing a credential or making any network
request, and its table factory is read-only while the qualification is unavailable. It compares each stored refresh family's old grant and known client-credential
binding with that effective policy. The public source-contract classification
is linked to its private reconciliation receipt for traceability, **not** a
decision to revoke any family: even a breaking source report cannot revoke a
compatible grant; an unknown historical credential digest is not assumed
incompatible. A previously verified older rollback binary may accept the optional v3 binding fingerprint but drop it when rotating the same session. The next forward release must treat that family's binding as Unknown and preserve it, not infer incompatibility or revoke the grant. This distinction matters when a release only changes runtime
configuration or when different families were originally issued under different
policy versions. Counts remain private; the hosted log records only outcome,
source/attempt and digest. Short-lived access JWTs still expire naturally.

Ordinary deploy, compatible tool/schema refresh, and individual customer
reauthentication remain separate. The reviewed release-controller workflow
supports explicit current-release settings deployment. The incompatible-session
selector remains reserved and unavailable while exact representative client
reconnect readiness and indeterminate-intent recovery are not qualified. The
published same-plugin staged-update rehearsal remains a separate actual client
acceptance requirement. Source/hosted server tests alone cannot verify that
customer experience.

### OAuth maintenance

If the confidential client secret is lost, generate a replacement and save
the same new value privately in ChatGPT and `MCP_OAUTH_CLIENT_SECRET` in
the matching GitHub environment. GitHub cannot display a saved secret.
Open **Azure Deployment → Run workflow** on reviewed `main`, select the
matching existing environment, and leave the reserved incompatible-session
option unchecked. Verify the resolved current release and discovery, then
use the configured client's supported reconnect flow if new authorization is
required. Do not rerun a historical release solely to apply a setting.
A GitHub edit alone leaves the deployed digest unchanged. Keep the callback
exactly aligned if the plugin was recreated. No signing-key change is needed
for a client-secret rotation.

ChatGPT can discover authorization endpoints through the existing OAuth
metadata. After deploying refresh support, reconnect a pre-existing connection
once so ChatGPT receives its first refresh token. Keep the same client,
callback and Invoicing scopes. Confirm discovery lists `refresh_token` and
`/oauth/revoke`. From the same private chat, check an authorized read again
after the five-minute access token expires, without signing in again.
A successful initial login alone cannot verify automatic renewal.

A confidential client receives a replacement refresh token on each renewal.
An inactive session expires after 30 days and all sessions require sign-in
after 90 days. An expired, revoked or replayed grant requires a new login.
See [refresh and revocation](authentication-and-mcp-oauth.md#refresh-and-revocation).
Request only the Invoicing scopes. The authority rejects `openid`, `profile`, `email` and
`offline_access`. OIDC would require ID-token issuance, signing and validation
in addition to MCP authorization. It would not by itself remove static client
setup, implement refresh tokens or replace biller and management group checks.

[OpenAI authentication](https://developers.openai.com/plugins/build/auth) ·
[Connecting a custom MCP server](https://developers.openai.com/api/docs/guides/custom-mcp-server)

### Future work to reduce manual ChatGPT configuration

Keep the current confidential client and authorization-code flow unchanged.
Separate TEST qualification does not authorize replacing an existing client.

1. **Prefer automatic OAuth discovery.** Use the existing protected-resource
   and authorization-server metadata to populate endpoint URLs and scopes.
   Check which fields ChatGPT still needs manually and verify the selected
   issuer, exact resource, redirect URI and S256 support.
2. **Separate TEST Client ID Metadata Document (CIMD) registration.** The
   [isolated read-only signed pilot](signed-chatgpt-client-test.md#accepted-test-pilot-evidence-29-december-2026)
   has actual private setup, an owned synthetic read and subsequent
   same-connection continuity beyond the maximum access-token lifetime,
   without manually copying a client secret or repeating sign-in. Its
   recorded evidence and operator limits are in
   that guide. Existing static and published registrations are unchanged;
   in-place conversion and external-client acceptance are separate.

## Required security tests

| Area | Required evidence |
| --- | --- |
| Exchange | Reject wrong methods and content types, malformed or duplicate input, unsupported grants, invalid assertions, unregistered clients, wrong resources and excess scopes. |
| Application selection | Reject an A1 assertion for A2, a mismatched application claim, unknown A3, duplicate registrations and group changes during login. |
| Registration | Require an authorized missing Profile. Test errors, cancellation, concurrent submission, replay, uncertain writes and incompatible existing rows. |
| OAuth | Reject unknown clients, redirect changes, absent S256, bad verifiers, tampering, cross-browser completion and expired or reused codes. |
| Refresh | Check rotation across workers, old-token replay, expiry, client and callback changes, profile and grant checks, narrower access, outage recovery and explicit revocation. |
| Access | Enforce exact resource and scope. Registered users can operate only on their own group's data. An old mapped grant cannot represent another user. |
| Workloads | Verify that Identity checks the workload client, operation and optional role across apps. Check that Invoicing restricts the app and row for each user. Exercise a trusted queue biller without a login. |
| Discovery | Check the public issuer, protected resource, actual deployment SHA and expected mode. Keep Origin and HTTP method checks in place. |

## Configuration and operational evidence

Report the feature and main harness commits, workflow URLs and sanitized
outcomes. Verify live ChatGPT behavior separately from automation. A
successful disabled run does not establish interactive access. Keep
[production verification](integration-tests.md#read-only-production-suite)
read-only.
