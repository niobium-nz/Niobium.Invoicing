# Authentication redesign rollout and acceptance

[OAuth design](authentication-and-mcp-oauth.md) | [Documentation index](README.md)

## Registration policy

[Public enrollment](identity-business-binding.md) applies equally to TEST
and PROD. Each group has its own Identity app. A new interactive biller
completes registration after sign-in and before OAuth resumes. An existing
biller proceeds directly. Private Service Bus producers never use that form.
The pilot evidence and connection fields below describe `5c51c47`.
Keep production sign-in disabled pending the public registration rollout.

## Baseline and remaining work

This checklist for the owner-approved 11 December 2026 redesign uses Invoicing source baseline `9b1a661f5fa9decb1bf5833265adac10d73cf8f2`. Identity maintains the shared release sequence and assertion and Profile contracts. [Identity rollout guide](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/rollout-and-acceptance.md)

| Source/component | Observed behavior | Required change or proof |
| --- | --- | --- |
| [Server project](../src/Niobium.Invoicing.Server/Niobium.Invoicing.Server.csproj) | Platform.Identity 4.2.80 and Platform.Profile 4.2.70 | Adopt compatible published 5.0.0 framework packages in the coordinated rollout and record the resolved graph |
| [Placeholder](../src/Niobium.Invoicing.Server/Placeholder.cs) | GET token route with empty success fallback | POST token endpoint and intentional grant dispatch; fail closed on missing handler |
| [InvoiceMcp](../src/Niobium.Invoicing.Server/InvoiceMcp.cs) | Accepts recognized application principal, with optional Entra authentication fallback | Accept the intended service resource-restricted token; remove customer Entra fallback at cutover |
| [InvoiceMcpEntraOptions at baseline](https://github.com/niobium-nz/Niobium.Invoicing/blob/9b1a661f5fa9decb1bf5833265adac10d73cf8f2/src/Niobium.Invoicing.Server/InvoiceMcpEntraOptions.cs) | Entra tenant/client/resource and object-ID-to-biller mappings | Replace customer OAuth configuration with provider-neutral static clients and service-owned Identity-subject authorization |
| [DependencyModule](../src/Niobium.Invoicing.Server/DependencyModule.cs) | Entra JWT registration for MCP; Profile workload mode already enabled | Add service OAuth/discovery/code-store composition, preserve Profile workload mode |
| [InvoiceMcpTools](../src/Niobium.Invoicing.Server/InvoiceMcpTools.cs) | Application-role and biller/group checks | Preserve business checks and bind effective permissions to OAuth scopes |
| Local and deployed MCP tests | Existing application/Entra-era checks | Add new protocol/security cases; retain ownership, draft and no-side-effect assertions |

The table records the original baseline. [PR #73](https://github.com/niobium-nz/Niobium.Invoicing/pull/73)
adopted the published Niobium 5.0.0 packages and added the application exchange at
`POST /token`. The MCP client redeems authorization codes at `POST /oauth/token`.
The two grants have separate resources and permissions. Production's five
read-only checks cover the deployed commit and invoice reads. Application
exchange has separate [configuration requirements](identity-business-binding.md).
[Framework release](https://github.com/niobium-nz/Niobium/actions/runs/48729157829) ·
[Production evidence for PR #73](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/48941692428/artifacts/16603047756)

## Work packages

**Service authorization and issuance.** Implement Identity-subject-to-biller/group resolution, client/resource/scope policy, resource-bound service token validation and scope-aware token issuance. Add a synthetic second integration to prove assertion and access-token isolation. Keep authentication and business authorization separate.

**OAuth and browser transaction.** Implement the authorization/token/discovery endpoints, static clients, S256 PKCE, transaction-bound service login and distributed atomic code redemption. Keep client authentication separate from public-client identification. The legacy generic exchange must not swallow the authorization-code grant or turn a read-only grant into general application permissions.

**Identity integration.** Use the canonical headless authentication/challenge contract and verified compatible Channel/Blazor package versions. A UI component class is not proof that Identity challenge delivery works. Confirm the actual service-owned UI host and its browser/session protections before claiming the authorization flow is usable.

**Profile trust.** Preserve independent workload token acquisition. Coordinate Identity's explicit permitted-caller policy and integration/operation authorization. Prove that Invoicing does not forward end-user tokens.

**Cutover.** Verify the intended ChatGPT client in TEST and record the result
before deploying the change that retires customer Entra authentication.
Retain the independent Profile workload grant and Azure credentials.
On the new build, verify the former customer token is rejected and disabled
discovery returns HTTP 404 without advertising an alternate issuer.
[Deployment procedure](delivery-and-operations.md#retiring-customer-entra-access)

### Invoicing OAuth implementation and TEST pilot (issue #74)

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
allow it. Sign-in still grants only the requested scopes allowed by the mapped
account.

Hosted activation requires the [registered ChatGPT client and dedicated key](environment-configuration.md#invoicing-owned-mcp-oauth-test-pilot).
The pilot uses password sign-in. Any future Identity challenge flow must bind its
continuation to the same browser transaction. Cutover follows verification with
the intended MCP client in TEST.

The password adapter uses Identity's integration-specific password wire
contract and the published assertion validator. An authenticated subject needs an
explicit MCP read grant on its Invoicing binding. Draft authority needs a separate
grant and the client's draft request. Local adapter tests use signed assertions
and a substitute Identity transport. The email challenge depends on delivery and
completion support in Identity. [Identity authentication contract](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/authentication-contract.md)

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

The historical TEST pilot used an explicit subject and biller with
`MayReadMcp` and `MayCreateMcpDrafts`. Do not add new user bindings.
Use Identity's same-environment HTTPS origin. Preserve the existing workload
Profile configuration and keep the OAuth key separate from recipient-link
signing. Store the client's secret in its connection setup and configure only
its digest in the service registry. Confirm actual callbacks from the registered
ChatGPT client before running the signed-in TEST cases.

The deployed OAuth case checks that the authority stays disabled before pilot
configuration. Configure the [GitHub environment settings](environment-configuration.md#invoicing-owned-mcp-oauth-test-pilot).
The workflow supplies the issuer and resource and retrieves fixture credentials
from the existing TEST vault. The public discovery runner receives no OAuth
client secret, signing key or user password.
The live case checks the public TEST host's deployed commit and the configured
reference invoice before signing in. It verifies browser binding, single-use
redemption and isolation across billers and management groups. It obtains
separate read and draft grants. The read grant lists three tools, reads status,
previews totals for a temporary owned customer and retrieves a saved draft.
The draft grant adds `create_invoice_draft`. The test checks the creator and
the unchanged storage version on retry. The reviewed-main runner uses the exact
public-pilot commit marker for discovery and protocol metadata checks once that
suite has shipped. A run with the authority disabled checks its HTTP 404 response.

### ChatGPT verification before cutover

Use a private TEST plugin for this check. Confirm the [public health endpoint](https://test.api.invoicing.niobium.co.nz/health)
reports the selected feature commit before signing in. Each deployed suite
checks this public origin even with the authority disabled. A DNS error
means the hostname could not be resolved. Only a verified host returning
404 on discovery is evidence of the disabled path.
The sign-in page authenticates
the existing mapped TEST account through Niobium.Identity. The Profile
workload grant is independent of the ChatGPT client.

1. Open [ChatGPT Plugins](https://chatgpt.com/plugins) on the web and choose
   **+ → Add custom MCP server**. Use OAuth with a predefined confidential
   client. Enter the TEST client ID and secret in the protected connection
   settings. Choose a dedicated ID and generate a fresh random client secret
   in a password manager if this is a new registration.
2. Use the following settings for the four-tool pilot. Prefer automatic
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
| Base scopes | Select both above for all four tools. In a space-separated field use `invoicing.mcp.read invoicing.mcp.draft`. For a read-only check request only `invoicing.mcp.read` in both fields. |

3. Copy the exact redirect URI shown by ChatGPT to `MCP_OAUTH_CALLBACK`.
   Do not guess a callback ID. In the Invoicing `test` environment, set
   `MCP_OAUTH_CLIENT_ID` and the two secrets `MCP_OAUTH_CLIENT_SECRET`
   (same secret as ChatGPT) and `MCP_OAUTH_SIGNING_KEY` (separate, random
   Base64 key decoding to at least 32 bytes). Set `TEST_MCP_OAUTH_PILOT_COMMIT`
   **last** to the full reviewed feature SHA from a push using these names.
   Re-run all jobs of that Azure Deployment run. A rerun uses the workflow from the original push.
   Choose a push containing the current TEST hostname guard. Do not rerun
   49093638466, which uses a retired hostname. The selector compares the
   push SHA, so a squash SHA
   will not enable that run. If the builder tries to sign in during setup,
   return to it after the deployment and verify the exact redirect URI again.
4. Confirm the candidate reports registered-client sign-in, code redemption,
   ownership and all four scoped tools. Check the trusted runner's public
   discovery result. HTTP 404 on [authorization server metadata](https://test.api.invoicing.niobium.co.nz/.well-known/oauth-authorization-server)
   means the authority is disabled. A successful disabled run cannot establish
   that ChatGPT authentication works.
5. Install the private plugin, select it with `@` and follow the
   [TEST sign-in steps](#sign-in-with-the-mapped-test-account).
   Confirm the browser returns to ChatGPT and the connection is active.
   Use approved fixtures for `get_invoice_status` and `preview_invoice_draft`.
   Call `create_invoice_draft` for a synthetic draft, repeat the same UUID and
   input, then call `get_invoice_draft`. Verify the retry returned the original.
   Record the commit, tool names and outcomes only. Exclude credentials,
   tokens, callback queries and customer data.
6. Keep the selected TEST deployment in place until the result is recorded.
   Another feature push deploys a different SHA and disables the pilot.
   To turn the pilot off deliberately, clear `TEST_MCP_OAUTH_PILOT_COMMIT`
   and redeploy TEST. Preserve the separate Profile workload identity.

#### Sign in with the mapped TEST account

The **Sign in to Niobium Invoicing** form uses a Niobium.Identity account.
The OAuth client secret belongs in the ChatGPT plugin configuration only.

1. In [Azure Portal](https://portal.azure.com/), open **Key vaults** →
   **niobiuminvoicing-kv-test** → **Secrets** →
   **INVOICING-EXCHANGE-TEST-SIGN-INS**. Open the current enabled version and
   choose **Show Secret Value**. Use the `mapped` object in the JSON.
   The `unmapped` account is reserved for denial tests.
2. Start **Connect** from the private TEST plugin. Verify the address bar
   shows the exact origin `https://test.api.invoicing.niobium.co.nz`.
   Enter `mapped.username` in **Account** and `mapped.password` in
   **Password**. Enter the field values without JSON quotes or prefixes.
   Select **Sign in**. Keep both values out of chat, screenshots and logs.
3. The [browser transaction](../src/Niobium.Invoicing.Core/Authentication/OAuthTransactionDomain.cs)
   expires after ten minutes. If it expires or you switch browsers, start
   again from the plugin so the form and its cookie belong to the same
   transaction. Never send the authorization or callback URL to another person.

#### Check the four tools in ChatGPT

Find the invoice ID and saved draft UUID in the private records for the
[December TEST check](implementation-progress.md#b10-live-chatgpt-test-access).
Replace the two placeholders only in the private chat. Reading the original draft gives
the approved synthetic customer ID without a storage lookup. If the draft
is unavailable, stop and confirm the account and fixture. The save below
creates one new TEST draft. The original draft remains unchanged.

> @Niobium Invoicing - TEST use get_invoice_status for `<invoice ID>` and
> get_invoice_draft for `<saved draft UUID>`. Use the returned
> content.customerId for preview_invoice_draft with one line, quantity 1
> and unitPriceCents 1000. Verify NZD, a NZ$10.00 subtotal and a total equal
> to the subtotal plus the returned tax. Stop if any check fails.
>
> Generate one new draftId UUID. Call create_invoice_draft for that customer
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
   separately. Defer activation until registration replaces the pilot.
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

3. After the public enrollment rollout, complete the [production settings](environment-configuration.md#production-mcp-oauth).
   Set `MCP_OAUTH_ACCESS` to `read` last, then [deploy the current release](delivery-and-operations.md#production-mcp-oauth).
   The five automated production checks cover health and invoice reads.
   Verify the ChatGPT connection separately.
4. Select **Connect**. Check that discovery identifies the server and
   resource above. On the Invoicing sign-in page, verify the origin
   `https://api.invoicing.niobium.co.nz`. Use the approved production
   Niobium.Identity username and password. Keep the client secret in the
   connection settings. Confirm ChatGPT reports a successful connection.
5. Use `get_invoice_status` with an approved existing invoice owned by this
   biller and group. Check the known status. The other read tools are
   `preview_invoice_draft` and `get_invoice_draft`. Confirm the biller's
   currency and tax policy before relying on a preview. Keep invoice tokens,
   credentials, callback parameters and customer data out of the evidence.
6. To allow saving real drafts, select `read-draft` and deploy again. Add
   `invoicing.mcp.draft` as a second line in **Scopes**, select both base
   scopes and reconnect. Check that `create_invoice_draft` is available.
   Reserve synthetic draft writes and retry checks for TEST.

### OAuth maintenance

ChatGPT can discover authorization endpoints through the existing OAuth
metadata. The current server issues access tokens with a five-minute default
lifetime and no refresh grant. Reconnect if prompted. Request only the
Invoicing scopes. The pilot rejects `openid`, `profile`, `email` and
`offline_access`. OIDC would require ID-token issuance, signing and validation
in addition to MCP authorization. It would not by itself remove static client
setup, implement refresh tokens or replace biller and management group checks.

[OpenAI authentication](https://developers.openai.com/plugins/build/auth) ·
[Connecting a custom MCP server](https://developers.openai.com/api/docs/guides/custom-mcp-server)

### Future work to reduce manual ChatGPT configuration

These items are unprioritized. Keep the current confidential client and
authorization-code flow until replacements pass a live ChatGPT check.

1. **Prefer automatic OAuth discovery.** Use the existing protected-resource
   and authorization-server metadata to populate endpoint URLs and scopes.
   Check which fields ChatGPT still needs manually and verify the selected
   issuer, exact resource, redirect URI and S256 support.
2. **Add rotating refresh tokens.** Evaluate client support, one-time rotation,
   replay detection, revocation, expiry and disconnect handling. Recheck the
   current biller and management-group grants before renewing a session.
   Today a five-minute access token can require another sign-in.
3. **Evaluate Client ID Metadata Documents (CIMD) and `private_key_jwt`.**
   Assess whether ChatGPT can supply trusted registration metadata and
   authenticate with a signed assertion to remove shared-secret copying
   and rotation. Plan URL trust checks, redirect validation, key rollover,
   assertion audience and replay checks before enabling either mechanism.

## Required security tests

| Area | Required cases and result |
| --- | --- |
| Exchange | Wrong method/content type, malformed/duplicate input, unsupported token/grant type, unregistered client, wrong resource, wrong issuer/audience/key/algorithm, expired/future assertion and cross-service token all rejected |
| Authorization request | Unknown client, callback mismatch, absent/non-S256 challenge and invalid resource rejected before login; no redirect to untrusted callback |
| Login transaction | Tampered, cross-browser or expired completion rejected; Identity application GUID cannot become management-group authority |
| Code redemption | Wrong client/callback/resource/verifier, expired/replayed code and simultaneous double redemption rejected; at most one successful redemption |
| Discovery | Protected-resource metadata identifies Invoicing AS; metadata issuer and callback `iss` agree; endpoint/resource values match deployment |
| Scoped access | Read token cannot call draft creation even for a draft-capable user; token for a different resource rejected; missing/unauthorized scopes never added implicitly |
| Business ownership | Cross-biller and cross-management-group access denied for status, customers, profiles and drafts |
| Profile | Wrong workload caller/tenant/resource denied by Identity; captured outbound request never carries incoming Invoicing user token |
| Cutover | Former customer Entra token rejected; required Entra workload and Azure infrastructure paths still work |

The existing `Origin` rejection and HTTP-method behavior of `/mcp` must be reviewed deliberately against the chosen client/transport. Do not remove a security restriction simply to make a UI demonstration pass. Login UI requests and direct MCP transport requests are different paths.

## Configuration and operational evidence

Before activation, obtain actual client IDs and exact callbacks from the intended MCP client/operator, canonical Invoicing issuer and resource identifiers, permitted scopes, integration audience, signing-key distribution and Profile workload authorization. These are unresolved deployment facts, not reasons to reopen static registration, headless Identity or consent decisions. Keep values in the existing environment and Key Vault configuration paths. Do not add application-specific settings to the reusable Function App host module.

Record the following in the implementation PR: source HEADs, package versions and repository metadata, safe build/test commands and terminal results, current-head CI links, TEST deployment versions, real client authentication/discovery/tool results, negative authorization results, native code/security review receipts and independent current-head approval. Browser login or a successful token alone does not prove biller isolation or Profile caller authorization.

Use normal feature-branch CI and the existing real TEST resources and approved fixtures. Preserve the separate read-only production allowlist. No production seeding, invoice sending, profile mutation or migration is authorized by this guide. A skipped/pending pipeline or unrelated older passing run does not satisfy the delivery gate.

## Documentation acceptance

The review package consists of the framework PR, Identity's canonical documentation PR and this Invoicing-specific documentation PR. Documentation can be reviewed independently of the future package cutover. The diagrams explain intended behavior; they do not mark the runtime work above complete. Update this checklist and the existing implementation ledger only when each claim has actual implementation and verification evidence.
