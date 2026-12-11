# Invoicing OAuth implementation and activation

This change implements the service-owned OAuth boundary from the owner-approved authentication redesign. It is a coordinated breaking upgrade to Niobium 5.0.0, not evidence that real client registration and production cutover have occurred. The shared Identity contract remains under [Niobium.Identity](https://github.com/niobium-nz/Niobium.Identity/tree/main/docs/authentication). Identity's separate Profile authorization change requires its own caller allowlist and verification.

## Implemented service boundaries

`InvoiceOAuthPolicy` maps a validated Identity subject to an explicitly configured biller and management group. The Identity application GUID is only the assertion audience and integration identifier; it is never copied into business authorization claims. Scopes are the intersection of the request, static client, resource-supported scopes and biller grant. Only `invoicing.mcp.read` and `invoicing.mcp.draft` exist in this release. No payment, sending or cancellation permission is added.

`POST /oauth/token` supports the RFC 8693 JWT subject-token exchange and Authorization Code with S256 PKCE. It accepts only statically configured clients and their registered token authentication method: public `none`, `client_secret_basic` or `client_secret_post`. Confidential secrets are checked against a stored SHA-256 hash of a high-entropy secret. No client discovery/registration or refresh-token grant is provided. Parameters are bounded, duplicate values rejected, credentials are not forwarded, and responses are non-cacheable.

`GET /oauth/authorize` validates the client, exact callback, resource, state and S256 challenge before creating a browser transaction. `/oauth/login` is Invoicing-owned HTML, using a Secure/HttpOnly/SameSite cookie, transaction-derived CSRF proof, exact Origin validation, bounded attempts and an encoded form with restrictive content policy. It calls Identity's existing headless authentication API. Redirects contain only code, state and issuer. Passwords and assertions are not persisted.

The central Identity email challenge delivery remains a separate implementation gap. A challenge response alone does not prove that a code was delivered. Verify a genuinely working Identity authentication method in TEST before enabling a real MCP client. This implementation does not add an Identity-hosted UI or a separate scope-consent page.

```mermaid
sequenceDiagram
    participant C as Static MCP client
    participant B as Browser
    participant I as Invoicing OAuth
    participant ID as Headless Identity
    participant DB as OAuthTransaction table
    C->>B: Authorization URL with state and S256 challenge
    B->>I: Validated client, callback and resource
    I->>DB: Create pending transaction with browser-secret hash
    I-->>B: Secure cookie and service-owned login
    B->>I: Credentials, cookie and CSRF proof
    I->>ID: Authenticate for the registered Identity application
    ID-->>I: Signed Identity assertion
    I->>I: Validate assertion and resolve biller/group/scopes
    I->>DB: ETag transition to Authorized; save code hash only
    I-->>C: Exact callback with code, state and iss
    C->>I: Code, verifier, client authentication and resource
    I->>DB: ETag transition to Redeemed
    I-->>C: MCP-only access token
```

`OAuthTransactionDomain` uses the framework repository and a single stored row. Pending transactions expire after ten minutes and issued codes after two minutes. A conditional ETag update atomically redeems a code; competing or replayed requests cannot obtain a second grant. Raw browser secrets, codes and credentials are not stored. Expired rows are never valid; a retention job for expired transaction rows is an operational follow-up, not an authentication prerequisite. No production deletion is introduced.

## Token isolation and cutover

New MCP tokens use an explicit resource audience, `at+jwt` type, short expiry, subject/client/scope claims and a dedicated signing key. They carry no general API or direct-storage entitlements. Every MCP request rechecks current client and business grants. The new signing key and resource must differ from the general API key and audience; read-only MCP credentials must not gain general API/SAS authority.

When `InvoiceOAuthConfiguration.Enabled` is true, `/mcp` exclusively validates the new tokens. Neither a pre-populated general API principal nor an Entra end-user token is accepted as a fallback. Protected-resource metadata then points to Invoicing's own authorization server. When disabled, the existing pre-cutover MCP path remains operational so registration can be coordinated; this is not a second token-exchange protocol. Remove the obsolete Entra registration and secrets only after the new TEST client is verified and production cutover is approved.

The old generic `/token` exchange is retired with 410 rather than issuing a token with the Identity application as a management group. Native clients using that route must migrate before production rollout. This MCP-specific exchange does not manufacture general application roles or SAS claims. The existing authenticated API/resource routes otherwise remain on their established validation policy.

## Configuration and activation gates

Supply `InvoiceOAuthConfiguration` as one protected JSON configuration object through the existing application/Key Vault path. It contains:

| Field | Required value |
| --- | --- |
| `Enabled` | False until the actual registration, storage and Identity flow are verified |
| `Issuer` | Canonical HTTPS origin without a trailing slash; never inferred from Host headers |
| `Resource` | Exactly the issuer followed by `/mcp` |
| `IdentityApplicationId` | Actual registered Identity integration GUID |
| `IdentityAuthenticationEndpoint` | Actual fixed HTTPS Identity authentication endpoint |
| `AccessTokenSigningKey` | Base64-encoded dedicated random signing key, at least 32 bytes; not the existing API secret |
| `TokenLifetimeSeconds` | Between 60 and 900; default 600 |
| `Clients` | Exact client ID, registered HTTPS callback URIs, allowed grant types/scopes, token endpoint auth method and optional base64 SHA-256 secret hash |
| `Billers` | Exact Identity subject, biller, management group and permitted MCP scopes |

Use operator-supplied registrations and actual Identity subjects, never Entra object IDs as a substitute. Client IDs are not secrets. Public integrations are identified, not cryptographically authenticated. Do not put confidential client secrets into browser code. The existing `IdentityServiceOptions` issuer/public-key settings must match Identity's assertion signer.

The application data account needs the `OAuthTransaction` table, accessible only through server workload rights; no client table entitlement is granted. The tests use local synthetic identities and isolated emulator tables. A real TEST run must additionally demonstrate browser login/challenges, callback and issuer validation, RFC 8693 exchange, Profile workload access, read/draft tool behavior, concurrent replay rejection and rejection of the former Entra customer token. Do not merge for production rollout merely because disabled-path tests pass.

## Standards and verification

Protocol references: [RFC 8693](https://www.rfc-editor.org/rfc/rfc8693), [RFC 7636](https://www.rfc-editor.org/rfc/rfc7636), [RFC 8707](https://www.rfc-editor.org/rfc/rfc8707), [RFC 9207](https://www.rfc-editor.org/rfc/rfc9207), [RFC 8414](https://www.rfc-editor.org/rfc/rfc8414), [RFC 9728](https://www.rfc-editor.org/rfc/rfc9728), and [MCP authorization](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization).

Tests and current-head pipeline results, not this design explanation, establish verified behavior. No client registration, real-user login, production configuration or independent approval is invented by this change. The separate documentation PR remains independent until GitHub records its merge.
