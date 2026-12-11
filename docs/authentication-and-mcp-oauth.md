# Invoicing authentication and MCP OAuth design

[Documentation index](README.md) | [Migration and acceptance](authentication-rollout.md) | [Existing MCP tools](invoice-mcp.md)

**Status: approved target, not implemented by this documentation change.** Source was inspected at `9b1a661f5fa9decb1bf5833265adac10d73cf8f2`. The owner-supplied authentication/MCP redesign review dated 11 December 2026 supersedes the earlier customer-facing Entra OAuth design. It does not remove the existing path merely by documenting its replacement.

Shared authentication, assertion and Profile contracts belong in [Niobium.Identity's canonical guide](https://github.com/niobium-nz/Niobium.Identity/blob/201d1947196d2890d8a852dce75a2fce5d679d7f/docs/authentication/README.md), introduced by [Identity PR #3](https://github.com/niobium-nz/Niobium.Identity/pull/3). That link is pinned to the reviewed documentation candidate so it works before merge. This page owns only Invoicing-specific OAuth, scopes, business identities and operations.

## Fixed design decisions

Invoicing is the OAuth authorization server for its MCP resource. Identity is the headless central authentication/profile service, not an Entra account-mapping layer for customers. Invoicing owns any interactive login surface and uses Identity APIs to authenticate and complete challenges. It statically registers MCP clients, validates exact callbacks, supports Authorization Code with S256 PKCE, and issues its own resource-restricted access tokens. It also owns its RFC 8693 service exchange endpoint.

There is no separate interactive scope-consent page. Requested permissions are bounded automatically by client, resource and user policy. Unknown clients are rejected; neither dynamic client registration nor client-metadata-document registration is added. Entra remains in the **workload** path for Identity Profile and Azure infrastructure, not as an end-customer login requirement.

## Browser authorization sequence - required target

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
    AS-->>Browser: Redirect to protected Invoicing login transaction
    Browser->>UI: Complete login or reuse valid service session
    UI->>ID: Authenticate for Invoicing integration and complete challenges
    ID-->>UI: Integration-bound Identity assertion
    UI->>AS: Transaction-bound authentication result
    AS->>AS: Validate assertion and browser transaction
    AS->>Policy: Resolve authorized biller, group and allowed scopes
    Policy-->>AS: Authorized service identity and bounded grant
    AS-->>Browser: Redirect to exact callback with code, state and iss
    Browser-->>Client: Authorization response
    Client->>AS: POST code, redirect_uri, resource and code_verifier
    AS->>AS: Validate binding and atomically redeem code once
    AS-->>Client: Invoicing access token JSON response
    Client->>MCP: Bearer token for exact MCP resource
    MCP->>MCP: Validate token, granted scope and business ownership
```

HTTP redirects are sufficient for navigation, but not for collecting credentials or a challenge response. Identity needs no hosted login UI. A new user still needs a service-owned interactive surface unless an acceptable authenticated session already exists. The actual Invoicing UI integration point remains implementation work; the diagram does not introduce a fictional deployed page.

Validate the client and callback **before** redirecting to login. An invalid or unknown callback must not receive an OAuth error redirect. Bind the browser transaction to the validated request and protect completion against tampering and login CSRF. Keep assertions and credentials out of callback URLs. Only the authorization code, preserved state and consistent issuer belong in the successful client callback.

## Service identity mapping

```mermaid
flowchart LR
    Assertion["Validated Identity assertion"]
    App["Assertion audience and GroupSid identify integration"]
    Subject["Identity subject"]
    Lookup["Invoicing-owned entitlement and account lookup"]
    Deny["Reject absent or unauthorized mapping"]
    Biller["Authorized biller and management group"]
    Grant["MCP resource and bounded permission grant"]
    Assertion --> App
    Assertion --> Subject
    App --> Lookup
    Subject --> Lookup
    Lookup -->|"Not authorized"| Deny
    Lookup -->|"Authorized"| Biller
    Biller --> Grant
```

In Identity's inspected `AuthenticationDomain.IssueTokenAsync`, the application GUID is supplied as both audience and the token builder's tenant argument. It must not be treated as an Invoicing management group. Likewise, an Identity user ID is not automatically an approved biller. Resolve the service's existing account/entitlement relationship and preserve Invoicing's rule that a biller belongs to exactly one management group. Where IDs intentionally coincide, prove that relationship from service policy rather than trusting caller input.

The initial framework exchange candidate still looks up generic roles using the assertion's identifiers. That is not Invoicing's required business mapping. Invoicing must own this authorization step before issuing service claims. Reject conflicting biller/group identifiers in routes or request bodies and continue enforcing stored ownership inside tools.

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

The target service scopes are `invoicing.mcp.read` and `invoicing.mcp.draft`. Existing [InvoiceMcpTools](../src/Niobium.Invoicing.Server/InvoiceMcpTools.cs) uses same-named application roles. A role and an OAuth scope are not interchangeable merely because their strings match. The token-issuance and principal-mapping code must retain the granted-scope bound; a user who has a draft role must not gain write authority from a read-only OAuth grant.

| Existing tool | Target minimum grant and business restriction |
| --- | --- |
| `get_invoice_status` | Read; stored invoice belongs to the authorized biller and management group |
| `preview_invoice_draft` | Read; calculation uses an authorized biller profile and customer, without issuing or sending an invoice |
| `get_invoice_draft` | Read; draft ownership matches the authorized service identity |
| `create_invoice_draft` | Read and draft; preserve owned customer validation and existing idempotency/conflict behavior |

Do not automatically add an unrequested read or draft scope. Reject an unusable/empty grant or require a new valid request. Listing fewer tools is not sufficient authorization; calls must independently enforce the granted permission and business ownership. Sending, cancellation and payment remain outside these tools' approved authority. Do not broaden them through the authentication migration.

## Static client registration

The registry is provider-neutral. Configuration must distinguish public and confidential clients and their permitted grants, exact callbacks, allowed resources and scopes. Public clients use PKCE, not embedded secrets. A confidential client's authentication method and key/secret handling must be implemented explicitly; the initial framework public-client allowlist is not that implementation.

The following is a **conceptual schema**, not an existing bindable option or usable production configuration:

```json
{
  "OAuth": {
    "Clients": [
      {
        "ClientId": "OPERATOR_SUPPLIED_CLIENT_ID",
        "ClientType": "Public",
        "RedirectUris": ["https://client.example.invalid/exact-callback"],
        "AllowedResources": ["https://invoicing.example.invalid/mcp"],
        "AllowedScopes": ["invoicing.mcp.read", "invoicing.mcp.draft"]
      }
    ]
  }
}
```

Use operator-supplied values from the actual client configuration. No wildcard callbacks, guessed ChatGPT identifiers or production secrets belong in examples. Missing/invalid required registration or issuer/resource configuration must fail closed.

## Endpoint and discovery contract

| Target surface | Responsibility | Inspected status |
| --- | --- | --- |
| `/oauth/authorize` | Validate static client, callback, resource, requested scopes and S256 PKCE; start/continue protected login | Not implemented by this docs change |
| `/oauth/token` | Dispatch supported grants; authorization-code redemption and service-owned RFC 8693 exchange; OAuth JSON/no-store responses | Not implemented by this docs change |
| RFC 8414 authorization-server metadata | Publish the stable Invoicing issuer and actual endpoints, grants, client-auth policy and S256 support | New Invoicing metadata required |
| `/.well-known/oauth-protected-resource/mcp` | RFC 9728 resource metadata pointing to Invoicing's authorization server and supported scopes | Existing endpoint is tied to optional Entra settings; must be replaced at cutover |
| `/mcp` | Validate the Invoicing token for the exact MCP resource and enforce scopes/ownership | Existing SDK transport and tools should be reused; auth path must change |

Use the canonical deployed issuer and resource identifiers, not a Host header or a guessed public URL. RFC 8707 resource binding must survive authorization, code storage, token redemption and access-token validation. Include RFC 9207 `iss` in authorization responses, consistent with the metadata issuer. Select the correct well-known metadata location for the actual issuer path and verify discovery with the real client; this guide does not invent a production issuer or claim a particular MCP specification release was deployed.

The existing [Placeholder.Auth](../src/Niobium.Invoicing.Server/Placeholder.cs) declares a GET token binding and returns an empty success fallback. The new token route must accept POST and fail closed when its intended handler is missing. Merely changing the framework package does not change Functions routing.

Do not place both grants behind generic middleware that rejects `authorization_code` or all scope parameters. Invoicing needs one intentional grant dispatcher and service-specific authorization/issuance. Also inspect the shared builder's custom-claim prefixing before using it for standard OAuth claims; adding a custom entitlement named `scope` is not proof that the result has the intended standard scope claim.

## Authorization transaction and code lifecycle

```mermaid
stateDiagram-v2
    [*] --> RequestValidated
    RequestValidated --> AwaitingLogin
    AwaitingLogin --> IdentityValidated
    IdentityValidated --> ServiceAuthorized
    ServiceAuthorized --> CodeIssued
    CodeIssued --> Redeemed: Atomic valid redemption
    CodeIssued --> Expired: Lifetime reached
    AwaitingLogin --> Rejected: Invalid or tampered completion
    IdentityValidated --> Rejected: No service entitlement
    Redeemed --> [*]
    Expired --> [*]
    Rejected --> [*]
```

Store a transaction's validated client, exact redirect URI, resource, scope request, S256 challenge, state, browser/session binding and expiry. A code additionally binds the authorized service subject and granted scopes. Do not accept the caller's later request as a replacement for those stored values. Validate the verifier and all required bindings, then redeem with an atomic distributed operation so concurrent requests cannot both succeed. The persistence implementation, expiry policy and secure code representation are outstanding design-to-code work; an in-memory dictionary does not prove correctness across Functions instances.

Return OAuth errors without echoing assertions, code verifiers or sensitive validation details. Protect token and callback responses against caching and credential leakage. A failed/expired/replayed code must not create another access token. Define and test persistence failure behavior explicitly; do not report successful redemption when durable state is uncertain.

## Profile and customer Entra separation

[DependencyModule.AddInvoicing](../src/Niobium.Invoicing.Server/DependencyModule.cs) already selects `AddProfile(useServicePrincipalAuthentication: true)`. Preserve that workload path and follow the [canonical Profile trust guide](https://github.com/niobium-nz/Niobium.Identity/blob/201d1947196d2890d8a852dce75a2fce5d679d7f/docs/authentication/profile-workload-trust.md). Validate the Invoicing user locally, then make an independently authorized server-to-server call. Never forward the incoming Invoicing bearer token to Identity.

At verified cutover, remove the customer Entra fallback, `tid`/`oid` account mappings, customer consent instructions and obsolete settings/secrets. Keep managed identities, workload Entra authentication and Azure deployment credentials. The [migration checklist](authentication-rollout.md) separates these operations and their evidence.
