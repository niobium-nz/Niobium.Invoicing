# Identity assertions and Invoicing business bindings

[PR #73](https://github.com/niobium-nz/Niobium.Invoicing/pull/73) introduced
the application exchange. See the [shared Identity contracts](https://github.com/niobium-nz/Niobium.Identity/tree/main/docs/authentication)
and [MCP OAuth endpoints](authentication-and-mcp-oauth.md#endpoint-and-discovery-contract)
for the two grants.

## Application exchange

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

For [production ChatGPT access](environment-configuration.md#production-mcp-oauth),
the workflow binds a single Identity application and subject to the approved
biller and management group. Both the registered client and the binding must
allow the requested access. The separate application exchange stays disabled.

For application exchange, configure the published 5.0.0 `IdentityServiceOptions`
with the exact Identity issuer, public key, application audience and registered
`TokenExchangeClientIds`. Set the Invoicing HTTPS application resource in
`InvoiceIdentityBindingOptions:ExchangeResource`. Supply the environment's
existing API audience in `AccessTokenAudience`, the service issuer and secret,
and an appropriate token lifetime. Identity's legacy RSA builder reads
`AccessTokenIssuer`, so verify the issuer in the emitted assertion.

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
Register third-party MCP clients through the separate scoped OAuth flow. Each
exchanged application token carries the signed `NB-InvoicingExchangeResource`
claim. The MCP endpoint denies these tokens even when a biller's stored roles
include an MCP permission.

## Published dependencies and rollout gate

PR #73 adopted Niobium 5.0.0 from framework commit
`15f1f77b19f4880993d32459e706adbaa0ca22cc`. Use published packages and
verify the resolved dependency graph for each release. The
[environment inventory](environment-configuration.md#required-environment-settings)
lists the required client, resource and binding inputs. Missing settings
deny access. Preserve the production read-only test restrictions.

## Verification

`InvoiceIdentityExchangeTests` uses the actual assertion validator with synthetic
RSA tokens and mocks role/entitlement/token-issuance infrastructure. It verifies
mapped business IDs, no generic fallback, rejected assertion roles/body IDs,
wrong issuer/audience/subject/key/algorithm/lifetime, client/resource failures,
transport and duplicate-parameter rejection, metadata in the JSON response, and
the fail-closed Function fallback. These local checks do not prove the deployed Functions pipeline.
The TEST-only deployed suite also exchanges a synthetic mapped assertion over HTTP,
uses the issued bearer to read its own reference invoice, and requires refusal for an
unrelated biller, the MCP endpoint, an unmapped assertion and an unregistered
resource. Require the exact deployed head to pass those checks in TEST before
promoting. Keep fixture-based exchange checks in TEST.

The application exchange rejects `scope` and `authorization_code`. MCP
clients redeem their code at `POST /oauth/token`. Their sign-in requires
`MayReadMcp` on the binding. A request for draft access also needs
`MayCreateMcpDrafts` to receive that grant.
