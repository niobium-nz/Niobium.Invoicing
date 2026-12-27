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

No deployment configuration or private plugin is automatically changed by
this source increment. The existing publisher still provides only its
configured static client. A follow-up reviewed CI/CD activation must add
a default-off isolated TEST-only setting to register the additional client,
prove effective discovery and same-environment configuration, then validate
actual metadata discovery, provider-signed client assertion interoperability,
user authorization and read/refresh through an approved isolated TEST app.
If ChatGPT private developer registration cannot use CIMD, record that exact
provider limitation; do not pretend a synthetic JWT proves a real setup.
Neither a public app publication, PROD signed-client activation, secret rotation
nor existing-customer session invalidation is authorized or implied here.
Track the remainder in #142; published same-app upgrade and opt-in session
reconciliation are separate (#135 and #134).
