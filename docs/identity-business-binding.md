# Identity assertions and Invoicing business bindings

Status: implementation candidate against
`1771a4ba67b7b9c35f04e0f98a5cc15154ccd0e5`, not a deployed OAuth cutover.
[Canonical shared contracts](https://github.com/niobium-nz/Niobium.Identity/tree/main/docs/authentication)
and [the existing OAuth design PR](https://github.com/niobium-nz/Niobium.Invoicing/pull/71)
remain separate sources of the target design. The browser OAuth design was merged separately and is not activated by this patch.

## What the patch changes

`InvoiceAccessTokenMiddleware` handles the application token route before the
generic framework exchange. It validates the registered public exchange client,
resource and signed integration-bound Identity assertion. `InvoiceIdentityResolver`
then resolves the Identity application and subject to an explicitly configured
biller and management group. Those mapped business IDs, not the assertion's IDs,
are used for role retrieval, entitlement descriptors and service-token issuance.
An absent, duplicate or invalid binding cannot fall through to generic issuance.
Roles supplied by the Identity assertion are ignored. Unknown request-body tenant
and biller fields cannot override the binding.

The service preserves its default-role plus stored-role entitlement model. The
audit claims `NB-IdentitySubject` and `NB-IdentityApplication` identify the source
principal; they do not grant permissions. Changes to a mapping or role do not
revoke already-issued access tokens or storage signatures.

## Configuration and compatibility

Configure `InvoiceIdentityBindingOptions.Bindings` through the existing approved
application-settings mechanism. Each entry contains `IdentityApplicationId`,
`IdentitySubjectId`, `BillerId` and `ManagementGroupId`. Every ID must be nonempty;
one application/subject pair has one binding; a biller cannot be assigned to two
groups. Several approved Identity subjects may share a biller in the same group.
An empty binding array is accepted as configuration but denies every exchange.

Also configure the published 5.0.0 `IdentityServiceOptions`: exact Identity issuer,
public key and application audience; registered `TokenExchangeClientIds`; explicit
Invoicing application HTTPS resource in `InvoiceIdentityBindingOptions:ExchangeResource`; the environment-specific existing API audience in `AccessTokenAudience`; service-specific issuer
and secret; and appropriate token lifetime. Identity's legacy RSA builder reads
its `AccessTokenIssuer` setting, so verify the actual emitted issuer rather than
assuming configuration property names imply a different token contract.

The inbound Identity assertion, requested exchange resource, and issued token audience are three different things. The assertion is for this environment’s registered Identity integration. The caller must request exactly the one HTTPS application resource specified by this deployment. That external resource maps only to this Invoicing API’s own internal audience (for example, `Niobium.Invoicing.Client.Test` in TEST); the issued token carries that audience, which the existing API bearer validator checks. An absent or invalid resource does not fall back to the API audience, a request Host header, or another environment. The token issuer, signing material, allowed clients and approved business bindings are independently environment-specific. Profile calls use a separately configured workload identity and the same-environment Profile service; they do not use this assertion or exchange token. Do not infer Profile partition or biller identity from any token audience.

The supplied Functions binding is `/token`. Keep `AccessTokenEndpoint` equal to
`token` or `/token`; a different path also needs a corresponding Functions route.
The binding accepts GET and POST so middleware can reject GET with 405. If
middleware is absent, the token Function returns 503 and no-store, never an empty
successful response. Resource-token routing is unchanged.

POST uses UTF-8 form encoding, rejects query-string credentials and Authorization
headers, bounds the request body, and returns RFC 8693 JSON with no-store/no-cache.
Existing GET/Authorization-response-header clients must be upgraded together.
Public client IDs are registration identifiers, not client authentication secrets.
Do not register third-party MCP clients here as a substitute for the scoped MCP
OAuth flow. Treat the application resource as distinct from the planned scoped
MCP resource; the patch does not assert that existing MCP validation already
enforces that distinction.

## Published dependencies and rollout gate

Existing shared Niobium references in Contracts, Core and Server move together
to the published 5.0.0 baseline from framework commit
`15f1f77b19f4880993d32459e706adbaa0ca22cc`. Notification.Contracts and unrelated SDK
references are unchanged. No local ProjectReferences replace published packages.
The complete resolved graph still needs restore and compatibility verification.
The earlier cryptography minimum remains in place and NuGet auditing is not
suppressed.

Prepare TEST client/resource/binding configuration before applying this change to
an environment. The patch does not configure real clients, secrets, identity
mappings or workflow projections. Missing settings deliberately deny access.
Run current-head build, coverage and deployed integration suites before review
and any production rollout. Preserve the production read-only test restrictions.

## Tests and remaining protocol work

`InvoiceIdentityExchangeTests` uses the actual assertion validator with synthetic
RSA tokens and mocks role/entitlement/token-issuance infrastructure. It verifies
mapped business IDs, no generic fallback, rejected assertion roles/body IDs,
wrong issuer/audience/subject/key/algorithm/lifetime, client/resource failures,
transport and duplicate-parameter rejection, metadata in the JSON response, and
the fail-closed Function fallback. These local checks do not prove the deployed Functions pipeline.
The TEST-only deployed suite also exchanges a synthetic mapped assertion over HTTP,
uses the issued bearer to read its own reference invoice, and requires refusal for an
unrelated biller, an unmapped assertion and an unregistered resource. Compile-only or mocked checks are not
rollout evidence: require the exact deployed head to pass those checks in TEST
before promoting. Do not run fixture-based exchange checks against production.

This is an **application-token exchange fix, not the MCP authorization server**.
The middleware rejects `scope` and `authorization_code` instead of silently
issuing broader grants. Authorization Code with S256 PKCE, login transaction/UI,
static MCP callbacks, scope intersection, distributed one-time code redemption,
metadata and customer Entra removal remain implementation work. Existing MCP
Entra handling is not deleted by this patch. Do not call the overall authentication
redesign complete or use these unscopeable application tokens as its replacement.
