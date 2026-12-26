# TEST-only signed ChatGPT OAuth client (installed, default off)

The service already supports predefined private ChatGPT confidential clients.
Current shared-secret registration and all existing scopes, authorization
code/PKCE, Identity assertion, entitlement and biller/group binding remain
unchanged. The reviewed source adds a second explicitly configured client type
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

The reviewed publisher is installed and supports the explicit TEST-only,
default-off GitHub environment setting `MCP_OAUTH_TEST_SIGNED_CHATGPT=true`.
Actual canonical TEST and PROD discovery still advertised only their configured
static authentication methods on 26 Dec 2026; no signed client was enabled by
installing the source. An approved qualification uses the normal reviewed
current-main Azure Deployment workflow for TEST, with optional incompatible
session revocation left false. It must verify the exact effective additional
signed read-only client, stable authority/resource/callback and that the existing
static client remains unchanged and usable. No new operator source script or
secret copy is needed for the signed client.

The actual [ChatGPT public client metadata](https://chatgpt.com/oauth/client.json)
matches the installed parser: current metadata advertises supported methods
including the signed method, with a legacy singular preference; the configured
signed client requires the signed method and never falls back to a public client.
This public-document check is feasibility evidence, not a real negotiated
ChatGPT authorization.

Next, an appropriately approved isolated private TEST CIMD connection must
actually select metadata client registration (without static credentials or
a shared-secret/public-client fallback), confirm provider-signed authentication,
normal authorized synthetic end-user binding and successful owned read/renewal.
Retain the existing static TEST connection during proof. If private developer
registration cannot select CIMD, record the actual UI/platform limitation
rather than pretending synthetic tests prove client setup. Do not create a new
connection or mutate test records without the applicable synthetic scope.

Neither a public app publication, PROD signed-client activation, secret rotation
nor existing-customer session invalidation is authorized or implied here. The
label-coupled pilot restrictions are tracked separately in #170; do not remove
the actual authority constraints or silently expand the capability in the name
of environment parity. See [the current installed/pending receipt](https://github.com/niobium-nz/Niobium.Invoicing/issues/142#issuecomment-8096660563)
and [current public metadata evidence](https://github.com/niobium-nz/Niobium.Invoicing/issues/142#issuecomment-8097370541).
Track the remainder in #142; published same-app upgrade and opt-in session
reconciliation are separate (#135 and #134).
