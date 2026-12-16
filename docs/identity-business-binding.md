# Identity applications and biller registration

The same sign-in rules apply in TEST and PROD. Anyone authenticated by
Niobium.Identity for a registered Invoicing application is eligible to
register as their own biller for free. No administrator chooses the user.
This is the [owner-approved contract](https://github.com/niobium-nz/Niobium.Invoicing/issues/97).
See [the implementation boundary](#implementation-boundary) before rollout.

## One logical application per management group

A1 and A2 represent distinct, nonempty GUIDs. They can share one Function App.
The host locates the service. Each group has its own logical App ID in Invoicing.
Identity uses that ID in the account and Profile keys.

| Stage | First group | Second group |
| --- | --- | --- |
| Selected registered application | A1 | A2 |
| Identity Login partition for an email login | `60\|A1` | `60\|A2` |
| Expected Identity assertion `aud` and `GroupSid` | A1 | A2 |
| Profile partition | A1 | A2 |
| Invoicing management group and `Invoice.Tenant` | A1 | A2 |

Select the registered application before authenticating. Validate issuer,
signature, lifetime, **one exact audience** and the matching application
claim for that transaction. Reject an A1 assertion at A2 and an unregistered
A3. A hostname, incoming request field, client ID or unverified claim cannot
supply authority. Keep the group fixed through authorization, Profile lookup,
draft preview and issuance. Check stored ownership on every protected access.

### Selecting the group on a shared host

The registration design uses a server-configured list of registered
applications in the current environment. The browser offers only these
groups. A sole entry can be selected automatically. With several groups,
require an explicit selection before calling Identity. Store the selection
on the server in the browser-bound OAuth transaction on the first login
attempt. Retain it across retries, registration and code redemption.
A client that needs a different group must start a new transaction.

For application exchange and biller registration, require the app selector
when several groups exist. Look up the selected app in the same registry
and pin it to the request before validating the Identity assertion against
that exact audience. Reject a missing or ambiguous selection.
Require the signed application claim to match it and derive the biller
from the authenticated user. Reject an unknown or conflicting selector.
Never accept a request's biller or tenant as a substitute for these checks.
This is the required behavior for [#95](https://github.com/niobium-nz/Niobium.Invoicing/issues/95).
The current single-account deployment cannot exercise this sequence.

### What registration stores

An example email login uses `60\|A1` and the trimmed row key
`person@example.invalid`. Its `User` column references U1. For U1 equal to
`1a2b3c4d-1111-4000-8000-000000000001`, the User partition is `1a2b3c4d`
and the row key is the full GUID. Authentication kind determines the first
Login segment. This example describes storage independently of enabled login
methods. An account can exist without any Profile.

The central [Profile service](https://github.com/niobium-nz/Niobium.Identity/issues/12)
stores an application-defined GUID per profile in the application's partition.
For example, customer C1 can have `(A1, C1)` without Login or User.
`(A2, C1)` is independent. Apps can store tenant or business profiles too.
Keep IDs unique across profile kinds in a partition. These examples leave
the local [Billee and invoice keys](domain-and-data.md#identifiers-tables-and-mapping)
unchanged. See [the Identity model contract](https://github.com/niobium-nz/Niobium.Identity/issues/13).

## Interactive biller

1. Authenticate against the selected registered app. Multiple login methods
   linked to U1 identify the same user. For an interactive biller,
   **Login.User = User.ID = biller ID = billing Profile row key**. One user has
   one biller, one billing profile and one management group.
2. Invoicing's backend calls GetProfile for `(A1, U1)` with its own workload.
   A valid existing billing profile lets a returning biller continue.
   Only a confirmed, authorized missing row opens registration. Stop on
   denial, timeout, a routing error or an incompatible existing row.
3. After MCP sign-in, show **Register as a biller** to a first-time user.
   The [registration API](https://github.com/niobium-nz/Niobium.Invoicing/issues/98)
   accepts verified Identity users before they have a biller token.
   Collect business name, currency, culture and time zone plus applicable
   contact, address, tax and payment details. Derive both IDs on the server.
   Reject attempts to assign a different biller or change groups.
4. Validate the information and use [create-only SetProfile](https://github.com/niobium-nz/Niobium.Identity/issues/14)
   with `If-None-Match: *`. Verify the saved profile. On contention or an
   uncertain response, read the same pair, never overwrite another submission.
   Resume the browser-bound transaction only after successful registration.
   Preserve CSRF, state, callback, scope and S256 PKCE checks. Failure,
   cancellation or expiry cannot issue a code.
5. Use `POST /token` for the registered application's RFC 8693 exchange.
   Use `POST /oauth/token` for the separate MCP authorization code.
   Neither grants the other resource's permissions. Check client, role,
   scope, resource and record ownership even after registration.

## Trusted website biller

An operator manually provisions a billing Profile at `(A1, W1)` directly in
the same environment's Identity Profile table. W1 can be a website without
a User or Login. The trusted backend has Azure Service Bus RBAC permission to
send to `issueinvoicecommand`. The command supplies `Tenant=A1` and
`BillerID=W1`. The [queue handler](api-and-messaging.md) trusts the private
producer's issuer identity and validates the command. For new invoices,
[UpsertFlow](../src/Niobium.Invoicing.Core/Flows/UpsertFlow.cs) calls
GetProfile for `(A1, W1)`. The same invoice validation and snapshot rules
apply. Public callers cannot select W1 or borrow this registration bypass.

## Service configuration

Configure the management group in Invoicing as `IDENTITY_APPLICATION_ID`.
For another group on this host, add the GUID to
`IDENTITY_ADDITIONAL_APPLICATION_IDS`. Both groups use one backend client.
The [Identity grant](identity-profile-environments.md) uses
`PROFILE_APP_CLIENT_IDS` to identify trusted backend clients in this tier.
Their Profile permissions apply across every logical app. Invoicing must
enforce its own application selection and record ownership for each user.
Never let a user supply an arbitrary Profile partition or row.
Service Bus send access is a separate trust decision. The Entra API
resource, directory and ChatGPT client have separate identifiers.
Use each environment's own origins, keys, data and test fixtures.

## Implementation boundary

At `5c51c47` the group/biller Profile keys above already work for issuance
and draft preview. The pilot validates a single configured Identity audience
and uses a fixed subject-to-biller mapping. Its TEST job also reuses the
reference biller and group. This prevents public onboarding. Production
OAuth is opt-in and the separate production application exchange lacks
its deployment inputs. Do not onboard customers by adding more bindings.

Track [removal in both environments](https://github.com/niobium-nz/Niobium.Invoicing/issues/94),
[registered group validation](https://github.com/niobium-nz/Niobium.Invoicing/issues/95),
[stable TEST activation](https://github.com/niobium-nz/Niobium.Invoicing/issues/96)
and [the registration flow](https://github.com/niobium-nz/Niobium.Invoicing/issues/98).
Preserve the [existing deployment inputs](environment-configuration.md)
until the corresponding workflow switches. Test fixtures never define
the public authorization policy.

## Application exchange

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

## Verification

Use synthetic TEST data to verify two unrelated users. Also exercise two
registered groups locally and in TEST when a second group exists. Check
same-row isolation across applications, returning and first-time logins,
competing sign-ups, denial of foreign records, client and resource mismatch,
expired assertions, stale browser transactions and a website queue producer.
Keep production checks read-only. Verify the public TEST host and exact build
before any interactive test. Record browser evidence separately from static
checks or disabled discovery.
