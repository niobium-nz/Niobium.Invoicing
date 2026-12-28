# TEST-only signed ChatGPT OAuth client (prototype)

<a id="rule-signed-client"></a>

<!-- rule:signed-client -->
Keep the signed ChatGPT client disabled by default and restricted to the approved TEST issuer, resource and site. Require the exact registered metadata document and signed client assertion. Never fall back to a shared secret for this client. Synthetic contract tests cannot certify live interoperability or authorize production activation.
<!-- /rule -->

[Standard OAuth contract](authentication-and-mcp-oauth.md) | [Registration guard](../src/Niobium.Invoicing.Server/InvoiceMcpOAuthOptions.cs) | [Synthetic workflow](../.github/workflows/oauth-cimd-contract.yml)

The service already supports predefined private ChatGPT confidential clients.
Current shared-secret registration and all existing scopes, authorization
code/PKCE, Identity assertion, entitlement and biller/group binding remain
unchanged. This prototype adds a second explicitly configured client type
`ChatGptClientMetadataDocument`, with exact stable client identifier
`https://chatgpt.com/oauth/client.json`, callback
`https://chatgpt.com/connector_platform_oauth_redirect`, and the published
same-origin JWKS. It recognizes `private_key_jwt` with RS256, never anonymous
client registration or a shared-secret fallback for that signed client.

An explicit runtime opt-in must use the canonical TEST issuer and resource,
the TEST deployment marker and (where present) exact TEST Function site.
The signed client consumes the existing OAuth transaction cleanup capacity
with its bounded assertion admission budget. Metadata and keys use fixed
HTTPS URLs, DNS/public-address checks, no proxy or redirects, bounded body
and time, same-origin TLS, absolute cache/single-flight refresh and same-kid
rollover checks. Assertion validation binds the client, approved audience
and algorithm, signature, expiry/skew and durable create-only hashed JTI
admission; no raw JWT/JTI is saved. Stable signed-client refresh binding is
independent of provider key rotation and still relies on the server-private
token signing key. Authorization-code, refresh and revocation paths use
their existing end-user issuer, scope and business-ownership boundaries.

The standalone **OAuth signed-client contract** GitHub workflow compiles the
normal source/analyzer settings and runs all core tests plus focused
loopback Azurite tests without credentials or deployed Azure changes. It
does not use a real provider key or authenticate a real ChatGPT account.
The ordinary protected deployment verification is retained.

## Supported isolated TEST setup and operator boundary

The current reviewed publisher supports an **additional**, default-off, signed
TEST registration with only `invoicing.mcp.read`. The ordinary static client
retains its existing configuration and previously authorized grants. The
following is the accepted separate-pilot setup, not a request to repeat it
for an already connected pilot or to change a live client:

1. Verify the eligible reviewed current release, exact TEST health/discovery,
   signing-reference consistency without reading secret values, and exclusive
   TEST deployment lane. Do not rotate a signing key or edit the existing
   static registration to try CIMD. The general TEST publisher can reconcile
   a mismatched signing reference; resolve unrelated configuration drift
   separately rather than allow the pilot to cause rotation.
2. In the GitHub `test` environment, set the **nonsecret** variable
   `MCP_OAUTH_TEST_SIGNED_CHATGPT=true` only after the guarded publisher and
   server are present. Keep the existing `MCP_OAUTH_ACCESS` static setting
   and other configuration unchanged. Run the existing reviewed
   [settings-only TEST deployment](environment-configuration.md#invoicing-owned-mcp-oauth-in-test)
   at current `main`, `environment=test`, with incompatible-session revocation
   unchecked (`false`). Require verified current health, normal TEST results
   and no PROD/optional reconciliation before testing the client.
3. Independently verify current authorization-server and protected-resource
   discovery at the canonical TEST origin/resource: support for client-ID
   metadata documents, RS256 `private_key_jwt` for token and revocation,
   issuer identification, authorization code, S256 and refresh. Verify the
   existing static methods remain advertised. Do not select public `none` or
   copy a shared secret if the expected signed mode cannot be selected.
4. In the supported [ChatGPT web plugin settings](https://chatgpt.com/plugins),
   create a **separate private TEST-only** custom MCP listing when an additional
   pilot is intended. Use exactly `https://test.api.invoicing.niobium.co.nz/mcp`,
   OAuth client-ID metadata discovery, the stable metadata URL and callback
   documented above, and only the `invoicing.mcp.read` base and default scope.
   Keep all broader permissions unselected. The verified form selects the
   signed client method via discovery; no operator copies a per-client
   secret. If the currently supported UI differs or discovery does not offer
   this mode, stop and record the actual limitation, not a guessed fallback.
5. Complete the normal authorized TEST sign-in; the platform may require the
   account holder to act. Verify the exact resulting read-only connection.
   Retrieve an already-owned synthetic draft and compare only the fixed
   expected output. Check the same private connection after its applicable
   maximum access-token lifetime without forced expiry, another sign-in,
   mutation or new scopes. Record only sanitized outcome/custody; do not
   disclose account, grant, callback query, record ID or credentials in the
   repository. An observed authorized read after that bound does not itself
   expose the provider's grant-specific token exchange.

## Accepted TEST pilot evidence (29 December 2026)

- The credential-free [integrated OAuth signed-client contract](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51875067137)
  on `51e1cd0d558729b5f38ec45be293386c37b4410e`, attempt 1, passed normal
  analyzer build, 422/422 core and 61/61 focused signed/legacy loopback
  tests, zero failed/skipped. The dedicated signed/CIMD contract workflow
  and the selected 32 related code/test paths (including token/refresh,
  metadata, durable replay and legacy composition) are unchanged at the
  deployed current release. These invented tests do not establish a real
  provider assertion or grant.
- The normal [reviewed-main TEST settings-only deployment](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/52388669122),
  attempt 1, exact source/publisher `d5e3f987ef7a0ab2ab1da6bf6ee4d07f79d1c411`,
  completed with 143/143 TEST cases, zero failed/skipped. The named signed
  flag was enabled in TEST; existing static `read-draft` was retained, the
  pre-existing signing reference was consistent, and PROD and optional
  incompatible-session reconciliation were skipped. Exact deployment health
  and public signed discovery were verified.
- A separate private read-only ChatGPT TEST listing was created and connected
  through the discovered signed metadata mode with no copied client secret.
  The actual granted scope was exactly read. An owned synthetic draft was
  successfully retrieved with expected IDs, subject, one line, quantity 1
  and 100-cent unit price; creation time was present. Exact timestamp and
  optional-field equality were not asserted. No record issuance, notification,
  static-client change or PROD configuration change occurred.
  [Initial factual acceptance receipt](https://github.com/niobium-nz/Niobium.Invoicing/issues/142#issuecomment-8165826505).
- The same private connection passed the scheduled natural-lifetime check
  at 12:11 NZDT, at least 65 minutes after the initial read, exceeding the
  maximum validated 3,600-second access-token lifetime. One ordinary read
  of the same owned synthetic draft returned successfully with the expected
  identifiers, subject, quantity 1, one 100-cent item and a present creation
  timestamp. No new sign-in, forced expiry, connection change, other pilot
  call, record write, issue/notification or PROD action occurred. This is
  observed user-visible continuity beyond the access-token lifetime, not
  a captured grant-specific refresh exchange or exact timestamp/optional
  value comparison. [Sanitized renewal receipt](https://github.com/niobium-nz/Niobium.Invoicing/issues/142#issuecomment-8167406240).

The existing static connection remains supported; no in-place conversion of
its definition or mandatory replacement of current clients was demonstrated.
The additional private listing is a one-time separate setup in this observed
supported UI; no per-client manually copied secret is needed, but ordinary
user authorization is still required. In-place/published same-listing migration
and provider publication/review are separate and were not tested. No public
app publication, PROD signed-client activation, secret rotation or existing
customer session invalidation is authorized or implied. Track this isolated
acceptance under #142; published same-app upgrade and opt-in session
reconciliation remain separate (#135 and #134).
