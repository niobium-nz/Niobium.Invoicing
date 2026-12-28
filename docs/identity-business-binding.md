# Identity applications and biller registration

<a id="rule-identity"></a>

<!-- rule:identity -->
Use one registered Identity application per management group. Derive the interactive biller from the verified user. Only `Missing` from an actually received Profile GET 404 at the verified application and environment permits the existing registration path; the former `Niobium-Profile` marker is not required. Use same-environment workload credentials and create-only writes. Fixtures never grant access. Only a trusted private queue producer can issue for a website biller without a user account.
<!-- /rule -->

[Application bearer queries](interfaces/owned-application-queries.md) | [MCP OAuth](authentication-and-mcp-oauth.md) | [Profile environments](identity-profile-environments.md)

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

Invoicing uses a server-configured list of registered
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

### What registration stores

An example email login uses `60|A1` and the trimmed row key
`person@example.invalid`. Its `User` column references U1. For U1 equal to
`1a2b3c4d-1111-4000-8000-000000000001`, the User partition is `1a2b3c4d`
and the row key is the full GUID. Authentication kind determines the first
Login segment. This example describes storage independently of enabled login
methods. An account can exist without any Profile.

The central [Profile service](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/profile-applications.md)
stores an application-defined GUID per profile in the application's partition.
For example, billee C1 can have `(A1, C1)` without Login or User.
`(A2, C1)` is independent. Apps can store tenant or business profiles too.
Keep IDs unique across profile kinds in a partition. These examples leave
the local [Billee and invoice keys](domain-and-data.md#identifiers-tables-and-mapping)
unchanged. See [the Identity model contract](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/model-contracts.md#registration-and-profile-keys).

## Interactive biller

1. Authenticate against the selected registered app. Multiple login methods
   linked to U1 identify the same user. For an interactive biller,
   **Login.User = User.ID = biller ID = billing Profile row key**. One user has
   one biller, one billing profile and one management group.
2. Invoicing's backend calls GetProfile for `(A1, U1)` with its own workload.
   A valid existing billing profile lets a returning biller continue.
   With the shared [5.0.186 client](niobium-integration.md#profile-response-contract-migration),
   an actually received GET 404 maps to `Missing` whether it is plain, formerly marked,
   or generated by the route. It does not prove permission to create. Stop on access
   denial, conflict, a lost response, timeout or an incompatible existing row.
3. After MCP sign-in, show **Register as a biller** to a first-time user.
   The [registration API](#register-a-biller)
   accepts verified Identity users before they have a biller token.
   Collect business name, currency, culture and time zone plus applicable
   contact, address, tax and payment details. Derive both IDs on the server.
   Reject attempts to assign a different biller or change groups.
4. Validate the information and use the [shared conditional create](niobium-integration.md#choosing-a-profile-client)
   with `If-None-Match: *`. On creation or contention, read the same pair
   again and compare the saved details. An uncertain result returns 503.
   An explicit retry checks the profile again and never overwrites another submission.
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

The [application resolver](../src/Niobium.Invoicing.Server/InvoiceIdentityOptions.cs)
selects an entry from `InvoiceIdentityOptions:Applications`. With multiple
apps the browser asks for the group at sign-in. The first attempt binds the
transaction to that app. API clients must select one using
`X-Invoicing-Application` on both registration and exchange. Only a
single-app deployment can infer a missing selection. A selector is a routing
hint. The issuer, signature, time bounds, exact audience, matching GroupSid
and one nonempty Sid determine whether the request belongs there.

Identity account creation and billing registration are independent. A
password sign-in requires an existing Identity username under that app.

### Sign up or return with a verified email

Every registered management group supports free email sign-up. For a single
group the form selects `IDENTITY_APPLICATION_ID` automatically. A new user
can sign in before creating their billing profile. Preloading a website
biller's Profile has no effect on sign-up for other users.

Under **Sign in or create a free account with email**, choose a group and
enter the address. Use the same form for a new or returning email account.
The server checks the cookie, request proof and registered application
before sending `POST /applications/{app}/email-challenges` to the matching
Identity host. It stores only a challenge ID and an address digest bound to
this browser and application. Identity sends the eight-digit code through
Notification in production. In TEST use the [synthetic Login
procedure](environment-configuration.md#synthetic-login-reader). No code is
sent by email in TEST.

Enter the code in the same browser within ten minutes. The original OAuth
transaction can expire sooner. Each transaction allows five login attempts.
A request for a code needs one attempt for the request and one remaining
attempt for verification. A newer attempt supersedes pending responses.
A delayed response cannot replace a newer challenge or complete sign-in.
The adapter submits the code and stored
challenge ID to `/auth`. The same issuer, user and application checks apply
to the signed assertion from either sign-in method. The code is single use.
A change of email address, management group, cookie or transaction cannot
complete the original request. Restart sign-in if the form expires. Wait
before retrying a rate-limited request. Never put an assertion or code
in a URL, log, attachment or support message.

A verified Identity user can still lack a billing profile. Only a successful
registration or an existing valid billing profile can complete the OAuth
flow. An email address matching a username never establishes a link between
two accounts. Login methods already linked by Identity to the same user
resolve to the same biller.

## Existing account under another logical application

**Operator guidance only.** Account repair and invoice transfer require separate authorization. Neither is a registration step. For the normal application flow, continue to [Register a biller](#register-a-biller) or [Application exchange](#application-exchange).

The same email address can legitimately identify separate Login rows under
different applications. In Identity the key includes both authentication kind
and application; the email flow does not search other application partitions or
automatically merge accounts. A fresh sign-up in a new app can therefore create
a second User and billing Profile even for the same mailbox. For interactive
Invoicing the selected application and User GUID are **both** part of the
authorization result.

For an operator correcting an unintended duplicate, first establish that the
same person owns both logins and that the intended old User exists and is not
disabled. A completed Login's `User` reference is the account link, not an
invoice-data key migration. Identity signs the referenced User GUID as subject
and still signs the Login's application as the assertion audience and group.
The signed application does not change when the User reference changes.
An app-local Login can refer to an existing global User, but matching email
alone is not authority for a consumer to create that linkage.

Before an operator changes a link, verify:

- The exact completed email Login in the intended environment and application,
  its current User reference, registration completion and version. Preserve its
  original metadata and keep pending or in-flight login challenges out of
  the maintenance operation.
- The intended User's existing active row under its GUID prefix.
- The intended biller's valid billing Profile at `(selected app, intended User)`,
  and its existing BillerHome association if present. A home reserved to
  another management group is a conflict, not a reason to overwrite it.
- The intended Invoice partition has the expected biller GUID and stored
  `Tenant` equals the selected application; a Billee belongs to that biller
  only. A different old Login application does not establish the old invoices'
  Tenant. Check these separately before treating the link as sufficient.

Use the supported conditional update of the exact Login row if doing an
authorized repair; record the original pointer/ETag privately for rollback
and do not recreate the User or overwrite Profile, home, invoices, or billees.
Pending registration has additional RegistrationID consistency requirements;
do not repoint an incomplete registration. This document does not grant a
consumer direct Identity storage authority or authorize a production repair.

Existing Invoicing MCP access and refresh grants are tied to the subject and
group that were authorized. Refresh rechecks that grant's biller registration,
not the email Login pointer. It cannot change the subject of an existing
connection. After a confirmed operator correction, disconnect/revoke the old
connection and start a new browser authorization with the intended app/account.
Verify the new signed subject/group and existing biller Profile before reading
invoice/billee lists. Do not delete the unintended User, Profile or home until
its references and old refresh sessions are checked. If the intended biller is
actually owned by another group, a separate approved migration or registration
of that group is needed; merely repointing the Login will not make its invoices
visible under the new group.

### Moving historical invoice data between verified billers

An ownership migration is a separate, explicit data operation, not an Identity
account-link repair. If a historical group is no longer registered and the
biller has an established billing home under the current application, verify
the old and new billing Profiles describe the intended same business before
moving data. The source and destination biller IDs and signed management
groups are distinct inputs. Do not infer old tenant attribution solely from a
matching email or from the current application ID.

For a one-off legacy-table transfer:

- Inventory the complete old Billee directory (including entries not referenced
  by an invoice), invoice parents, the actual line layout, revisions/parts,
  notification receipts and operation/disablement markers. Distinguish absent
  historical Tenant values from contradictory ownership. Verify attribution
  of any missing values with the operator. Legacy `InvoiceItem` keys are not
  biller-scoped; verify each source invoice ID is unambiguous before using them.
- Preserve the original IDs, business fields, currency, line order and exact
  totals. Inspect raw typed fields as well as the current model: retired legacy
  commercial fields can still exist, including `Billee.TradeName` and
  `Invoice.BillingPeriodKind`. Azure's generated OData ETag is server metadata,
  not a business property.
- If the agreed transfer omits historical link credentials, payment ledger and
  revision history, preserve the numeric settled amount and the original
  notification enqueue timestamp. A legacy enqueue timestamp is not proof of
  successful delivery. Do not carry old public tokens or automatically issue or
  send anything. Keep original history/receipts and raw backup separately.
- The 28 December 2026 owner correction withdraws the scoped-new-write
  relocation design. Preserve the original business item key and any existing
  historical scoped locations. A transfer that retains an invoice ID cannot
  create a second live parent under that ID, overwrite its original lines or
  repurpose an admission reservation. The earlier create-destination-then-delete
  source proposal is not an eligible procedure under the restored contract.
  Require a separately reviewed exact ownership-transfer plan, writer fence,
  independently attributed history/lines, and explicit owner authorization.
- Keep a protected, verified typed source backup (including unknown properties,
  keys and original ETags) and an exact operation journal. Reconcile uncertain
  outcomes from exact keys and stored versions; never blindly retry, delete
  the source or change a live reservation. Retained historical lines, history
  and receipts are not part of an ordinary account-link repair.
- Confirm the owner can browse the new complete directory and invoices through
  the current service. Verify the source live parents are retired and the
  retained source evidence is still present. Do not rewrite Identity Login,
  User, Profile or billing-home records merely to perform this transfer.

This is an operator runbook boundary; normal MCP and Portal requests must never
perform cross-biller ownership changes. There is no runtime account-merge
endpoint. Keep operation-specific business data and backup keys out of Git.

## Register a biller

Send `POST /biller/registration` with Content-Type `application/json` and
`Authorization: Bearer <Identity assertion>`. Select the registered group using
`X-Invoicing-Application: <app GUID>`. Send no query parameters. The
[registration endpoint](../src/Niobium.Invoicing.Server/BillerRegistrationApi.cs)
accepts the signed Identity assertion before the user has an Invoicing
access token. Keep credentials, profile fields and callback queries out of
logs. The maximum body is 16 KiB. A minimal synthetic request follows.

```json
{
  "businessName": "Example Studio",
  "currency": "NZD",
  "culture": "en-NZ",
  "timeZone": "Pacific/Auckland"
}
```

All four fields are required. Currency is `NZD` or `AUD`. Use a regional
culture and a recognized time zone. Optional fields are `contactName`,
`phone`, `email`, `addressLine1`, `addressLine2`, `city`, `suburb`, `state`,
`zipcode`, `country` (`NZ` or `AU`), `businessID`, `taxID`, `taxKind`,
`taxRatePercentile` (0–10000, with 1500 meaning 15%) and
`paymentInstructions`. The browser accepts a normal tax percentage, so
enter `15` on the form for the same 15% tax rate. See [validation](../src/Niobium.Invoicing.Core/Authentication/BillerRegistration.cs).
Business and contact fields allow up to 256 characters. Payment instructions
allow 2000. Omit unused fields. Unknown or duplicate properties, including
caller-selected ownership fields, fail validation.

| HTTP response | Client action |
| --- | --- |
| 201 | A create-only write succeeded and Identity returned the saved details. Continue to exchange. |
| 200 | Identical profile already exists. Continue to exchange. |
| 400 | Correct the request or the reported fields. |
| 401 | Check the selected app and obtain a valid Identity assertion for it. |
| 404 | Check that this host has registered applications. |
| 409 | The existing profile or group conflicts. Registration never overwrites a profile. |
| 503 | The service could not confirm the billing profile or management group. Retry the same details in the same group. |

The [domain](../src/Niobium.Invoicing.Core/Authentication/BillerRegistrationDomain.cs)
uses a conditional create in the Invoicing `BillerHome` table. Its partition is
the first eight characters of the user GUID and the row key is the full user
GUID. It records the management group for that user. The reservation prevents
two simultaneous registrations under different groups. It carries no billing
details and cannot establish access by itself. After an uncertain Profile
write it remains bound to the original group, where an identical retry can
safely complete. When no reservation exists, Invoicing first checks that
same verified user ID in each other configured group. A pre-existing Profile
in another group blocks a second registration. A failed lookup returns 503.
Multiple existing Profiles require operator review. Login order cannot select
the owner. A returning biller with one valid Profile can establish the
reservation in its original group. No account is reserved just for viewing
a registration form. Website billers do not require a reservation.

The browser submits `POST /oauth/register` with the original transaction,
cookie and CSRF value. It shares this domain with the JSON API. Validation
errors keep the form open. Cancel returns `access_denied` to the verified
callback. Restart authorization after an expired, interrupted or failed
transaction. A successful write survives a lost callback. The next sign-in
reads the saved profile and resumes without creating another.

## Application exchange

### Who owns the exchange?

The standalone [Niobium.Identity service](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/authentication/authentication-contract.md) issues an identity assertion for one registered logical application. Invoicing hosts `/token`. The [shared framework](https://github.com/niobium-nz/Niobium/blob/main/docs/rfc8693-exchange.md) owns how to exchange that assertion: POST/form, assertion validation, roles, resource grants, token construction, and OAuth JSON. The Invoicing MCP code/refresh endpoint `/oauth/token` is a separate protocol and remains service-owned.

**Observed at [0945e6d](https://github.com/niobium-nz/Niobium.Invoicing/commit/0945e6dde08d4f247a236a0e3bd664c0a6591dcc):** [historic startup](https://github.com/niobium-nz/Niobium.Invoicing/blob/0945e6dde08d4f247a236a0e3bd664c0a6591dcc/src/Niobium.Invoicing.Server/Program.cs) registered a local [InvoiceAccessTokenMiddleware](https://github.com/niobium-nz/Niobium.Invoicing/blob/0945e6dde08d4f247a236a0e3bd664c0a6591dcc/src/Niobium.Invoicing.Server/InvoiceAccessTokenMiddleware.cs) first. It read the framework Role table via a local projection and repeated the shared descriptor loop. Both duplicates are removed by the [shared composition](../src/Niobium.Invoicing.Server/Program.cs).

**Shared application exchange:** use the shared handler once. The [options and registration adapter](../src/Niobium.Invoicing.Server/InvoiceIdentityOptions.cs) maps the same existing registry, selector and external resource into the package options. Its narrow eligibility adapter calls the existing biller registration domain and maps only its status; it specifies no roles, claims, response body or token. Keep the existing resource grant registrations. [IEntitlementDescriptor](https://github.com/niobium-nz/Niobium/blob/ae839114fbda52f938664608589fcafb6d101d24/Niobium.Identity/IEntitlementDescriptor.cs) adds resource permissions based on verified tenant, user and role; returning no grants still yields a token with the configured default role. It cannot represent “registration required” vs “Profile could not be reached.” Use [the existing domain result](../src/Niobium.Invoicing.Core/Authentication/BillerRegistrationDomain.cs) to preserve that difference; do not silently turn refusal into an empty-grant token.

Keep these compatibility checks explicit during migration:
- Bind a selected registered management group to the assertion's exact signed application before looking up biller data; retain support for two groups on one host.
- Distinguish the requested public HTTPS resource from the internal JWT audience validated by this API. The standard token carries verified subject and group; the historical duplicate aliases are no longer emitted. The current Portal and service authorization use the standard claims.
- [MCP](../src/Niobium.Invoicing.Server/InvoiceMcp.cs) refuses both the shared and historical signed exchange-resource markers, including for ordinary application tokens issued before cutover.

[Server migration #109](https://github.com/niobium-nz/Niobium.Invoicing/issues/109) and [framework #21](https://github.com/niobium-nz/Niobium/issues/21) track these differences. The [Portal repair](https://github.com/niobium-nz/Niobium.Invoicing.Portal/issues/1) uses the equivalent POST/form wire contract before and after cutover. A health or invoice-link smoke check does not exercise browser login or renewal. Record the tested published package/API/Portal revisions in the linked rollout issues.

### Calling the current endpoint

Send the standard token-exchange grant with the registered `client_id`,
`subject_token`, `subject_token_type` and configured `resource`. Omit scopes.
Select the app exactly as for enrollment. A `registration_required` error
directs the user to [register](#register-a-biller) and retry. If the
provider is unavailable, `temporarily_unavailable` does not mean the row
is missing. See [environment settings](environment-configuration.md).

The supplied Functions binding is `/token`. Keep `AccessTokenEndpoint` equal to
`token` or `/token`; a different path also needs a corresponding Functions route.
The binding accepts GET and POST so middleware can reject GET with 405. If
middleware is absent, the token Function returns 503 and no-store, never an empty
successful response. Resource-token routing is unchanged.

POST uses UTF-8 form encoding, rejects query-string credentials and Authorization
headers, bounds the request body, and returns RFC 8693 JSON with no-store/no-cache.
Existing GET/Authorization-response-header clients must be upgraded together.
Public client IDs are registration identifiers, not client authentication secrets.
Register third-party MCP clients through the separate scoped OAuth flow. Each shared
exchanged application token carries the signed `NB-ApplicationExchangeResource`
claim. The MCP endpoint denies this and the historical `NB-InvoicingExchangeResource`
marker even when a biller's stored roles include an MCP permission.

## Verification

Check [registration tests](../src/Niobium.Invoicing.Integration.Tests/BillerRegistrationTests.cs)
for authorized absence, contention and ownership. Check
[exchange tests](../src/Niobium.Invoicing.Integration.Tests/InvoiceIdentityExchangeTests.cs)
for group selection and denied issuance.

Use synthetic TEST data to verify two unrelated users. Also exercise two
registered groups locally and in TEST when a second group exists. Check
same-row isolation across applications, returning and first-time logins,
competing sign-ups, denial of foreign records, client and resource mismatch,
expired assertions, stale browser transactions and a website queue producer.
Keep production checks read-only. Verify the public TEST host and exact build
before any interactive test. Record browser evidence separately from static
checks or disabled discovery.
