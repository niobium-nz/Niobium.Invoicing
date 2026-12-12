# Authentication redesign rollout and acceptance

[OAuth design](authentication-and-mcp-oauth.md) | [Documentation index](README.md)

## Baseline and remaining work

This checklist for the owner-approved 11 December 2026 redesign uses Invoicing source baseline `9b1a661f5fa9decb1bf5833265adac10d73cf8f2`. Identity maintains the shared release sequence and assertion and Profile contracts. [Identity rollout guide](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/rollout-and-acceptance.md)

| Source/component | Observed behavior | Required change or proof |
| --- | --- | --- |
| [Server project](../src/Niobium.Invoicing.Server/Niobium.Invoicing.Server.csproj) | Platform.Identity 4.2.80 and Platform.Profile 4.2.70 | Adopt compatible published 5.0.0 framework packages in the coordinated rollout and record the resolved graph |
| [Placeholder](../src/Niobium.Invoicing.Server/Placeholder.cs) | GET token route with empty success fallback | POST token endpoint and intentional grant dispatch; fail closed on missing handler |
| [InvoiceMcp](../src/Niobium.Invoicing.Server/InvoiceMcp.cs) | Accepts recognized application principal, with optional Entra authentication fallback | Accept the intended service resource-restricted token; remove customer Entra fallback at cutover |
| [InvoiceMcpEntraOptions](../src/Niobium.Invoicing.Server/InvoiceMcpEntraOptions.cs) | Entra tenant/client/resource and object-ID-to-biller mappings | Replace customer OAuth configuration with provider-neutral static clients and service-owned Identity-subject authorization |
| [DependencyModule](../src/Niobium.Invoicing.Server/DependencyModule.cs) | Entra JWT registration for MCP; Profile workload mode already enabled | Add service OAuth/discovery/code-store composition, preserve Profile workload mode |
| [InvoiceMcpTools](../src/Niobium.Invoicing.Server/InvoiceMcpTools.cs) | Application-role and biller/group checks | Preserve business checks and bind effective permissions to OAuth scopes |
| Local and deployed MCP tests | Existing application/Entra-era checks | Add new protocol/security cases; retain ownership, draft and no-side-effect assertions |

Framework 5.0.0 is available from NuGet. Invoicing's 4.x package graph now sets a patched `Microsoft.Bcl.Cryptography` minimum in Contracts. The authorization server and 5.0.0 adoption follow the work packages below. Use published package metadata as adoption evidence. [Framework Publish run](https://github.com/niobium-nz/Niobium/actions/runs/48729157829)

## Work packages

**Service authorization and issuance.** Implement Identity-subject-to-biller/group resolution, client/resource/scope policy, resource-bound service token validation and scope-aware token issuance. Add a synthetic second integration to prove assertion and access-token isolation. Keep authentication and business authorization separate.

**OAuth and browser transaction.** Implement the authorization/token/discovery endpoints, static clients, S256 PKCE, transaction-bound service login and distributed atomic code redemption. Keep client authentication separate from public-client identification. The legacy generic exchange must not swallow the authorization-code grant or turn a read-only grant into general application permissions.

**Identity integration.** Use the canonical headless authentication/challenge contract and verified compatible Channel/Blazor package versions. A UI component class is not proof that Identity challenge delivery works. Confirm the actual service-owned UI host and its browser/session protections before claiming the authorization flow is usable.

**Profile trust.** Preserve independent workload token acquisition. Coordinate Identity's explicit permitted-caller policy and integration/operation authorization. Prove that Invoicing does not forward end-user tokens.

**Cutover.** After verified TEST flows, upgrade the mutually compatible server/client packages together. Replace customer Entra discovery/authentication/configuration and its onboarding instructions. Keep old operational documentation clearly labelled until the replacement actually exists, then remove obsolete setup material without deleting unrelated workload identity guidance.

### Staged transaction store (issue #74)

The Core transaction model and domain implement pending browser sessions, bounded login attempts, S256-bound single-use authorization codes, short expiries and conditional Table updates. Independent workers can read the same transaction without sharing memory. The component expects already-validated requests and business grants; it does not itself register clients, verify Identity or authorize users.

This stage is deliberately not wired into any Function, service registration, configuration, or Azure provisioning. It does not register a new Table in TEST or production and leaves the existing application exchange and Entra MCP path unchanged. Only isolated local tests create temporary tables. A subsequent stage must implement and verify the end-to-end browser, scope and ownership gates below; do not enable a new issuer or retire an existing route based on storage tests.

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
