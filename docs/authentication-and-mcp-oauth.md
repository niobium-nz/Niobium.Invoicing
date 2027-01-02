# Invoicing authentication and MCP OAuth design

<a id="rule-oauth"></a>

<!-- rule:oauth -->
Use `/oauth/token` for MCP and `/token` for application exchange. Never accept an exchanged application token on MCP. Bind authorization to the exact client, callback, resource, registered group and S256 challenge. Redeem codes once. Refresh can preserve or narrow a grant, never expand it. Keep transaction cleanup active when login is disabled.
<!-- /rule -->

[Documentation index](README.md) | [Migration and acceptance](authentication-rollout.md) | [Existing MCP tools](invoice-mcp.md)

This guide describes the Invoicing-owned OAuth implementation approved on
11 December 2026. The authority is disabled by default. Check the
[deployment evidence](implementation-progress.md#b10-invoicing-owned-mcp-oauth)
and [client verification steps](authentication-rollout.md#chatgpt-verification-before-cutover)
before relying on a live connection.

Niobium.Identity owns the shared authentication, assertion and Profile contracts. This guide covers Invoicing-specific OAuth, scopes, business identities and operations. [Identity authentication guide](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/README.md)

<a id="rule-verification-presentation"></a>

<!-- rule:verification-presentation -->
Use the same fixed mailbox instructions in every configured deployment. Presentation never selects an authority, delivery mode, destination or access policy and never reveals verification material.
<!-- /rule -->

The current local typed source uses ordinary six-digit, ten-minute mailbox
instructions for both MCP and Operations. Historic operator-assisted and
neutral presentation hints are ignored; the display descriptor and its
template projection are retired. The public Operations configuration and
its existing `isTest` field remain unchanged for compatibility, but neither
current UI branches on it. The fixed encoded HTML display attribute remains
for cached assets. No public JSON or request contract changes.

The subsequent local-only typed Operations source candidate retains the
existing same-origin proxy routes, configured group registry, bounded JSON,
operator role and separate RFC 8693 exchange. Its dedicated shared credential
transport uses only the app-scoped typed email route and local signed assertion
validation; the deliveryAccepted flag is UI state, not a server proof or
inbox receipt. The browser's immutable app/mailbox attempt takes six ASCII
digits, never a challenge identifier. Old proxy request fields refuse.
Only an independently verified assertion may be exchanged; only the same
authorized operator group bearer may be returned. No registration, grant,
incident mutation or credential persistence is introduced. The browser
invalidates and aborts outstanding work on reset/pagehide and confirms
access before retaining an in-memory bearer; stale delivery, verification,
configuration, access and diagnosis results cannot restore a session.
The fixed mailbox copy describes the typed six-digit, ten-minute source
policy. This does not establish actual delivery or provider receipt.
The owner-approved deployed acceptance is initiation through the documented
notification handoff only; full redemption, exchange, registration and
permission checks belong to isolated tests. No actual code reader, inbox
or deployed code redemption is required or permitted by the current plan.
The old deployed acceptance harness remains ineligible until coordinated
replacement of the active protection; local source is not deployment proof.

See [environment configuration](environment-configuration.md#verification-presentation)
and the [display tests](../src/Niobium.Invoicing.Integration.Tests/InvoiceVerificationPresentationTests.cs).

## Fixed design decisions

Invoicing is the OAuth authorization server for its MCP resource. Identity is the headless central authentication/profile service, not an Entra account-mapping layer for interactive billers. Invoicing owns any interactive login surface and uses Identity APIs to authenticate and complete challenges. It statically registers MCP clients, validates exact callbacks, supports Authorization Code with S256 PKCE, and issues its own resource-restricted access tokens. It also owns its RFC 8693 service exchange endpoint.

There is no separate interactive scope-consent page. Requested permissions are bounded automatically by client, resource and user policy. Reject unknown clients. Dynamic registration is unsupported. The [signed ChatGPT client prototype](signed-chatgpt-client-test.md) accepts only one explicitly configured metadata document in TEST and is off by default. Entra remains in the **workload** path for Identity Profile and Azure infrastructure, not as an interactive biller login requirement.

## Browser authorization sequence

```mermaid
sequenceDiagram
    participant Client as Registered MCP client
    actor Browser as User browser
    participant AS as Invoicing OAuth server
    participant UI as Invoicing-owned login UI
    participant ID as Headless Identity
    participant Policy as Invoicing identity and entitlements
    participant MCP as Invoicing MCP resource
    Client->>Browser: Open authorization request with state and S256 challenge
    Browser->>AS: client_id, exact redirect_uri, resource and scopes
    AS->>AS: Validate static client, callback, resource and PKCE
    AS-->>Browser: Show Invoicing form with transaction-bound cookie
    Browser->>UI: Submit form to /oauth/login
    UI->>ID: Authenticate for the selected management group
    ID-->>UI: Integration-bound Identity assertion
    UI->>AS: Transaction-bound authentication result
    AS->>AS: Validate assertion and browser transaction
    AS->>Policy: Check the signed user and selected group
    Policy->>ID: GetProfile for group and user with workload token
    opt Authorized lookup confirms a missing billing profile
        AS-->>Browser: Register as a biller
        Browser->>UI: POST /oauth/register with billing details
        UI->>Policy: Validate and reserve this user's group
        Policy->>ID: Create-only SetProfile for group and user
        ID-->>Policy: Confirm saved profile
    end
    Policy-->>AS: Authorized service identity and bounded grant
    alt Browser accepts HTML
        AS-->>Browser: Signed in successfully, Continue to client
        Browser->>Client: User follows exact callback with code, state and iss
    else Non-HTML client
        AS-->>Browser: 303 to exact callback with code, state and iss
        Browser-->>Client: Authorization response
    end
    Client->>AS: POST code, redirect_uri, resource and code_verifier
    AS->>AS: Validate binding and atomically redeem code once
    AS-->>Client: Invoicing access token JSON response
    Client->>MCP: Bearer token for exact MCP resource
    MCP->>MCP: Validate token, granted scope and business ownership
```

[The browser handler](../src/Niobium.Invoicing.Server/InvoiceMcpOAuthBrowser.cs)
returns the sign-in form directly. It verifies the transaction, browser cookie
and CSRF value before the [Identity adapter](../src/Niobium.Invoicing.Server/InvoiceMcpIdentityLogin.cs)
calls the same environment's Identity service. The browser offers password login
and [verified email](identity-business-binding.md#sign-up-or-return-with-a-verified-email)
for registered apps. The local-only typed MCP candidate for Identity #45
uses the released shared typed client, verifies the signed assertion through
the same app-specific principal parser, and preserves the independent
Invoicing entitlement and OAuth callback checks. It has no legacy fallback.
Accepted email delivery is not verified identity or an inbox receipt. The
six-digit ASCII string preserves leading zeros. The pending transaction
uses browser record version 5 (legacy browser 1, admission 2, refresh 3,
CIMD replay 4 unchanged) and an explicit typed acceptance flag plus a
domain-separated browser/app/mailbox digest. No raw mailbox, code, signed
assertion or public challenge identifier is stored. Old, mixed or partial
browser records (including ambiguous nested authorization/grant fields,
noninteger state/attempt tokens, invalid HTTPS identifiers or unknown/missing
read scope, and impossible pending/nonpending state combinations) refuse and require a fresh
connection; no existing row migration. Clear marker fields at a nonverification start, registration or
authorization. Old short-lived browser transactions must not be promoted.
The existing password form uses the typed username/password source contract
without trimming the submitted password, but actual password acceptance
remains deferred (Identity #77); no new proof enrollment or fallback.
Operations UI and deployed legacy fixture/reader retirement remain separate.
This candidate is not eligible for a feature push (which triggers TEST
deployment), actual route activation, or coordinated acceptance until those
separate gates are met.

### A visible sign-in result

Returning directly to the ChatGPT Plugins page after submitting a valid email
code did not tell a biller whether authentication had succeeded
([#123](https://github.com/niobium-nz/Niobium.Invoicing/issues/123)). The Invoicing
server now tells a browser that explicitly accepts HTML when the account has
signed in and access has been authorized. This applies to password and email
sign-in and successful first registration. The **Continue to ChatGPT** (or
connecting app) link takes the user to the already validated registered callback.
The page stays visible until the user chooses Continue, without scripts or a
timed redirect. Continue within the existing two-minute code lifetime; restart
the connection if it expires.

The message describes successful Invoicing authentication and authorization,
not successful redemption of the code by ChatGPT. The provider controls the
subsequent callback page. ChatGPT may land on Plugins; check the private
plugin's connection status there. Invoicing does not claim the plugin is
connected until the client finishes its own token exchange. Explicit non-HTML
clients retain the existing HTTP 303 response; OAuth cancellation/errors also
retain their existing behavior. No separate consent or permission is added.
The single-use code, original state and issuer use the same URL-building path,
unchanged PKCE/client validation and expiry. The HTML response retains
no-store, no-referrer, CSP and the existing transaction-cookie deletion. No
credentials, Identity assertion or access token appear in the completion page.
This browser handoff is allowed by
[RFC 6749 §3.1](https://www.rfc-editor.org/rfc/rfc6749.html#section-3.1)
and preserves the POST-to-GET credential boundary described in
[RFC 9700 §4.12](https://www.rfc-editor.org/rfc/rfc9700.html#section-4.12).

Validate the client and callback **before** redirecting to login. An invalid or unknown callback must not receive an OAuth error redirect. Bind the browser transaction to the validated request and protect completion against tampering and login CSRF. Keep assertions and credentials out of callback URLs. Only the authorization code, preserved state and consistent issuer belong in the successful client callback.

## Service identity mapping

```mermaid
flowchart LR
    Assertion["Verified issuer, signature and lifetime"]
    App["Exact audience and GroupSid = selected registered group A1"]
    Subject["Sid = U1"]
    Lookup["GetProfile for A1 and U1"]
    Register["Collect billing information and create once"]
    Deny["Stop on denial, incompatible data or service error"]
    Grant["Authorize approved client, resource and requested scopes"]
    Assertion --> App
    Assertion --> Subject
    App --> Lookup
    Subject --> Lookup
    Lookup -->|"Confirmed absent"| Register
    Lookup -->|"Failure"| Deny
    Lookup -->|"Valid billing profile"| Grant
    Register -->|"Verified save"| Grant
    Register -->|"Failure"| Deny
```

The diagram shows the [public enrollment contract](identity-business-binding.md)
for both TEST and PROD. Each group is a separate application. A2 on the same host
requires an A2 assertion. No caller can use a request field to switch groups
or bill for another user. The trusted website path runs through Service Bus
and never confers interactive access.

The [shared application exchange](identity-business-binding.md#application-exchange) checks the Invoicing registration result before issuing a token. The shared framework owns roles and entitlement projection. Reject conflicting biller/group identifiers in routes or request bodies and continue enforcing stored ownership inside tools.

## Scopes, roles and tool authorization

```mermaid
flowchart TD
    R["Requested scopes"]
    C["Static client allowed scopes"]
    S["MCP resource supported scopes"]
    U["Authenticated user's Invoicing entitlements"]
    I["Intersection only"]
    T["Access token with granted scopes"]
    E["Tool scope check plus biller and group ownership"]
    R --> I
    C --> I
    S --> I
    U --> I
    I --> T
    T --> E
```

Use the [tool and scope matrix](mcp-workflow-authorization.md) for every
registered method. All tools require read access. Read alone cannot create
a draft, issue an invoice or manage billees. The [reviewed issuance flow](mcp-invoice-issuance.md)
requires separate permissions for directory preview and issuance.

Grant only requested scopes allowed for this client and resource. Reject an
empty or unusable grant. Enforce permissions during both discovery and direct
invocation, and preserve business ownership checks in the domain. The
[tool registry](../src/Niobium.Invoicing.Server/InvoiceMcpToolPermissions.cs)
defines the capability and actor boundary for each registered method.

## Static client registration

The [authority configuration](../src/Niobium.Invoicing.Server/InvoiceMcpOAuthOptions.cs)
binds `InvoiceMcpOAuthOptions` with one issuer, one MCP resource and a static
client registry. Every client needs an exact callback and S256 PKCE. The ordinary
confidential ChatGPT registration also needs a secret. The service stores
its SHA-256 digest. Keep the original in the protected connection and the
matching GitHub environment secret. Use the [TEST inputs](environment-configuration.md#invoicing-owned-mcp-oauth-in-test)
or [production configuration](environment-configuration.md#production-mcp-oauth)
and the callback displayed for that private plugin. Only the explicitly enabled
isolated TEST signed registration can advertise client metadata support. See the
[actual private TEST pilot evidence](signed-chatgpt-client-test.md#accepted-test-pilot-evidence-29-december-2026).

## Endpoint and discovery contract

| Route | Behavior |
| --- | --- |
| `GET /oauth/authorize` | Validate the client, callback, resource, requested scopes and S256 challenge before displaying the form. |
| `POST /oauth/login` | Authenticate the selected app and check the user’s billing profile. Show registration when absent; otherwise show the completion link to the verified callback for HTML browsers or return HTTP 303. |
| `POST /oauth/token` | [Redeem the authorization code](../src/Niobium.Invoicing.Server/InvoiceMcpOAuthToken.cs) once for an MCP access token. Clients registered for refresh receive a rotating token and can use the `refresh_token` grant. |
| `POST /oauth/revoke` | Authenticate the registered refresh client and revoke a refresh session. |
| `POST /oauth/register` | Validate browser and CSRF state, register the first-time user or cancel, then show the same completion link or redirect to the registered callback. |
| `POST /biller/registration` | [Register the authenticated user](identity-business-binding.md#register-a-biller) using their Identity assertion. |
| `POST /token` | [Exchange an Identity assertion](identity-business-binding.md) for application access. This exchange rejects MCP scopes and its token cannot authorize MCP. |
| `GET /.well-known/oauth-authorization-server` | Publish the configured issuer, authorization and token URLs, S256 support and client authentication methods. |
| `GET /.well-known/oauth-protected-resource/mcp` | Advertise the exact MCP resource, Invoicing authorization server and available scopes. |
| `POST /mcp` | Validate the grant and enforce tool permissions and business ownership. |

When OAuth is disabled the two [discovery routes](../src/Niobium.Invoicing.Server/InvoiceMcpOAuthDiscovery.cs)
return HTTP 404 with caching disabled. The MCP endpoint challenges with
`Bearer` alone. When enabled, resource binding uses configured identifiers
through authorization, storage, redemption and access-token validation.
The callback's `iss` must match the discovered issuer.

## Authorization transaction and code lifecycle

```mermaid
stateDiagram-v2
    [*] --> RequestValidated
    RequestValidated --> AwaitingLogin
    AwaitingLogin --> IdentityValidated
    IdentityValidated --> ServiceAuthorized: Active biller
    IdentityValidated --> RegistrationRequired: Confirmed missing profile
    RegistrationRequired --> ServiceAuthorized: Registration verified
    RegistrationRequired --> Rejected: Cancelled or conflicting registration
    RegistrationRequired --> Expired: Lifetime reached
    ServiceAuthorized --> CodeIssued
    CodeIssued --> Redeemed: Atomic valid redemption
    CodeIssued --> Expired: Lifetime reached
    AwaitingLogin --> Rejected: Invalid or tampered completion
    IdentityValidated --> Rejected: No service entitlement
    Redeemed --> [*]
    Expired --> [*]
    Rejected --> [*]
```

The Table transaction stores the validated request, browser binding and
expiry. Sign-in binds the verified user, selected app and requested scopes. Redemption verifies
the client, exact callback, resource and S256 verifier before a conditional
update. Only one competing redemption can commit. [Storage and cleanup](authentication-rollout.md#invoicing-oauth-implementation)

Return OAuth errors without echoing assertions, code verifiers or sensitive validation details. Protect token and callback responses against caching and credential leakage. A failed/expired/replayed code must not create another access token. Define and test persistence failure behavior explicitly; do not report successful redemption when durable state is uncertain.

## Refresh and revocation

The [token endpoint](../src/Niobium.Invoicing.Server/InvoiceMcpOAuthToken.cs)
returns a refresh token after single-use code redemption for registered
confidential clients. The separate [signed TEST prototype](signed-chatgpt-client-test.md)
also supports refresh using signed assertions. Public clients retain short-lived access only.
No OIDC, extra scope or additional secret is required. Send a form POST with
`grant_type=refresh_token`, the latest `refresh_token` and the registered client
authentication method. An optional `resource` must match the MCP resource.
An optional `scope` can narrow this access token within the original grant.
Keep the replacement token and discard its predecessor. Serialize renewals.

The [refresh flow](../src/Niobium.Invoicing.Core/Authentication/OAuthRefreshFlow.cs)
checks the current callback, permitted scopes, application and active billing
profile for the same user and group. An unavailable profile service returns
HTTP 503 without consuming the token. A removed or conflicting profile
invalidates the session. Each successful refresh returns a fresh five-minute
access token by default and rotates the refresh token. Sign in again after
30 days of inactivity or 90 days from initial issuance.

One version 3 row per grant in `OAuthTransaction` uses a separate `refresh-`
row key and the existing sharded expiry sweep. The row stores the grant,
deadline and token digest. A domain-separated MAC binds a random family
handle and nonce to the issuer, resource, client and client credential.
No reusable token, password or login challenge is stored. Each rotation uses
the observed ETag. Presenting a genuine spent token, including a competing
redemption, revokes the current member of that family. If a successful response
is lost, the client may need to sign in again. Never log token bodies.

On disconnect, a client can POST `token` and `token_type_hint=refresh_token`
to the advertised revocation endpoint with its registered authentication.
Unknown or already revoked tokens also return HTTP 200. Presenting the
client's valid access JWT returns HTTP 400 with `unsupported_token_type`.
The endpoint recognizes the credential independently of the hint. Disconnecting a client
that only discards credentials leaves the server session until expiry.
Already issued access tokens retain their short lifetime. Rotating the signing
key invalidates both kinds of tokens. Changing the client secret prevents
renewal using tokens issued against the previous secret.

See [OAuth refresh grants](https://www.rfc-editor.org/rfc/rfc6749#section-6),
[refresh token protection](https://www.rfc-editor.org/rfc/rfc9700#section-4.14)
and [token revocation](https://www.rfc-editor.org/rfc/rfc7009).

### Client reauthorization and transport challenges

The [MCP endpoint](../src/Niobium.Invoicing.Server/InvoiceMcp.cs) reports
`mcpOAuthChallengeVersion: 1` through exact runtime health. For an enabled
OAuth authority, a missing bearer gets HTTP 401 with protected-resource
metadata and default scopes. An invalid presented bearer gets the same
challenge with `error="invalid_token"`. An authenticated OAuth client missing
a known tool permission gets HTTP 403. If that exact verified registered
client can request the existing scope set plus the required permission, the
response includes a Bearer `WWW-Authenticate` challenge with
`error="insufficient_scope"`, the necessary scope union, and the exact
protected-resource metadata URL. If the client cannot request that union,
return a plain 403 rather than an unsatisfiable sign-in prompt.

One immutable tool-permission map serves discovery, the SDK invocation filter,
and a bounded HTTP admission check before the SDK starts its response. The
latter applies only to a verified scoped OAuth bearer; the canonical JSON-RPC
request is read with an actual 2 MiB streaming limit and replayed as its original
bytes for an allowed request. Ambiguous method/params/tool selectors and
unsupported batches fail before any business tool runs. The SDK and domain
still validate requests and enforce exact biller, management group, ownership,
and operation requirements. Legacy application's role-token handling and
conflict, ownership, disabled Billee, and equivalent domain errors are not
converted into requests for extra OAuth scopes. A transient service failure is
not a reason to revoke a grant. A scope challenge itself grants nothing;
fresh authorization is required before retrying an action that needs more scope.

An ordinary compatible deployment or tool-description change is not a reason
to invalidate a healthy grant. Keep stable scope identifiers for stable
permission semantics. Refresh may preserve or narrow original consent, never
silently expand it. For routine release or consent transitions, existing
refresh-family revocation and the default five-minute access JWT lifetime
are sufficient; do not add a storage lookup to every request merely to make
a client reconnect. If an operational requirement for immediate targeted
revocation of unexpired access JWTs arises, design a separately verified
per-client/user/resource grant generation or revocation record; do not globally
rotate the signing key or client secret to prompt ordinary reauthorization.
Use the [plugin update runbook](authentication-rollout.md#chatgpt-mcp-plugin-updates)
for metadata refresh and supported user reauthorization. OAuth does not itself
rediscover the tool schema or guarantee silent user consent.

See [RFC 6750 bearer error challenges](https://www.rfc-editor.org/rfc/rfc6750#section-3)
and [MCP authorization](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization#scope-challenge-handling).

<a id="profile-and-customer-entra-separation"></a>
## Profile and interactive biller Entra separation

[DependencyModule.AddInvoicing](../src/Niobium.Invoicing.Server/DependencyModule.cs) already selects `AddProfile(useServicePrincipalAuthentication: true)`. Preserve that workload path and follow the [canonical Profile trust guide](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/profile-workload-trust.md). Validate the Invoicing user locally, then make an independently authorized server-to-server call. Never forward the incoming Invoicing bearer token to Identity.

The MCP endpoint no longer loads interactive biller Entra mappings or registers a
interactive biller Entra bearer handler. Keep managed identities, workload Entra
authentication and Azure deployment credentials. The [migration checklist](authentication-rollout.md)
covers verification before deploying this change.
