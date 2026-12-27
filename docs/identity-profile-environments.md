# Which Identity service does Invoicing use?

## Which IDs belong where?

| Setting | Owner | Value |
| --- | --- | --- |
| `IDENTITY_APPLICATION_ID` | Invoicing | Management group GUID, signed assertion audience and Profile partition |
| `IDENTITY_ADDITIONAL_APPLICATION_IDS` | Invoicing | Optional comma-separated group GUIDs on the same host. Leave unset for one group. |
| `PROFILE_APP_CLIENT_IDS` | Identity | Comma-separated client GUIDs of trusted managed identities for this environment. One GUID works. |
| `ProfileOptions.ProfileAppID` | Profile SDK | Entra API resource used to obtain the workload token |

In Identity, include the **client ID** of the managed identity attached to
this environment's Invoicing Function App. Keep the deployment principal
and the ChatGPT OAuth client out of that list. All listed services share
the same Profile permissions across **every logical app** in that tier.
Invoicing needs GET and PUT for lookup and
[safe registration](https://github.com/niobium-nz/Niobium.Identity/issues/14).
Entra authenticates the caller. Identity checks the signed caller ID,
operation and any required role before looking up the supplied keys.

Invoicing selects the allowed groups. For example, adding A2 beside A1
uses the same Invoicing managed identity and requires no new Profile grant. Add A2 to the Invoicing application list and prepare its production verification email template. A user presenting
an A1 assertion cannot act in A2, and Invoicing rejects an unconfigured A3
even though the trusted backend can address its partition. A direct Identity
user assertion remains limited to the user's own app and row. See
[the provider contract](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/profile-applications.md)
and [the two biller paths](identity-business-binding.md).

In Azure inspect the **Client ID** on the user-assigned identity attached to
the Function App. The [provider guide](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/profile-applications.md#matching-invoicing-to-identity)
includes read-only commands for each tier. Azure RBAC uses a separate
principal/object ID. The SDK's `ProfileAppID` selects the API resource for
`api://<resource-guid>/.default`. Keep that SDK setting. Identity needs no
variable naming the consumer's group. The same workload calls GetProfile
and SetProfile for all groups in the tier.

## Environment boundaries

**Niobium rule:** A deployed service calls dependencies in its own environment. TEST calls TEST; PROD calls PROD. A missing TEST or DEV dependency is a deployment blocker, not permission to use production. Use a separate service, storage account and workload grant even when two environments intentionally share an Entra resource audience. Keep the normal table keys; do not add environment prefixes to simulate isolation.

This page documents enforcement for **Invoicing → Identity Profile**. It does not certify every dependency in this or other repositories. See the [Identity provider's environment contract](https://github.com/niobium-nz/Niobium.Identity/blob/main/docs/identity-profile-environments.md) for the other half.

| Caller | Profile origin | Data and permission boundary |
| --- | --- | --- |
| Invoicing TEST | `https://test.api.identity.niobium.co.nz` | Identity TEST Function, TEST data account, TEST workload's read and write permissions |
| Invoicing PROD | `https://api.identity.niobium.co.nz` | Identity PROD Function, PROD data account, independently approved caller |
| Local development | Inject a mock; an explicitly configured HTTP(S) loopback emulator is also supported | Synthetic fixtures/credentials only; never use a cloud bearer with an emulator |
| Deployed DEV or new environments | None registered here | Block provisioning/startup until an owner verifies the same-environment provider and approves its origin in the policy. Do not infer a hostname from a naming pattern. |

```mermaid
flowchart LR
  subgraph Test["TEST"]
    TI["Invoicing TEST"] -->|Profile GET and PUT| TP["Identity TEST"]
    TP --> TT["TEST data account · Profile table"]
  end
  subgraph Prod["PROD"]
    PI["Invoicing PROD"] -->|Profile GET and PUT| PP["Identity PROD"]
    PP --> PT["PROD data account · Profile table"]
  end
  TI -.->|"blocked: wrong destination"| STOP["No production call"]
```

The [registration Profile adapter](../src/Niobium.Invoicing.Server/BillingProfiles.cs)
uses the server workload to check the exact verified group and user. It treats
only a 404 with the explicit missing-profile marker as absence. A plain 404,
an access denial or a timeout cannot open [registration](identity-business-binding.md#interactive-biller).

## Why a valid TEST workload received a 403

A new invoice needs the issuer's profile. For the failed deployed test, the TEST workflow had set the **production** Profile origin. TEST obtained a workload credential, then called the wrong Identity service. The production provider denied the read. A workload credential alone is not authorization; a missing required app-only claim or a missing matching read grant can both result in the same 403. The historical token and the complete policy in effect at that instant were not inspected. Invoicing surfaced the upstream error as an invoice-issuance failure. The repair in [#79](https://github.com/niobium-nz/Niobium.Invoicing/pull/79) established an authoritative TEST-to-TEST origin in infrastructure. Its [deployed run](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/48764873499) passed both the candidate and trusted suites. The repair did **not** require granting TEST access in PROD. A valid host mapping alone does not prove a particular caller is permitted or that a fixture exists.

```mermaid
sequenceDiagram
  participant R as TEST invoice runner
  participant I as Invoicing TEST
  participant P as Identity TEST
  participant T as TEST Profile table
  R->>I: Issue invoice for configured biller and management group
  I->>P: GET /profile/{group}/{biller} with workload token
  P->>P: Validate issuer, audience, app-only caller, read permission and required role
  P->>T: Read partition = group GUID, row = biller GUID
  T-->>P: Biller profile (or no matching row)
  P-->>I: Profile, 404 if missing, or 403 before table access if denied
```

The route is `/profile/{tenant}/{user}`. In [new-invoice issuance](../src/Niobium.Invoicing.Core/Flows/UpsertFlow.cs), `tenant` is `request.Tenant` (the biller's management group) and `user` is `request.BillerID`. Identity uses the canonical GUID strings directly as Azure Table partition and row keys. The first GUID is not necessarily the Entra directory. The second is not the invoice billee. These are logical keys **inside a particular environment's storage**. No billee rows or production permission changes are needed to fix the destination.

## How a wrong destination is stopped

1. The [Bicep parameters](../infra/main.bicepparam) select the approved origin for the actual Azure environment from [one reviewed map](../src/Niobium.Invoicing.Server/profile-environments.json). Missing or unsupported environments cannot generate valid cloud parameters. The [application infrastructure](../infra/main.bicep) independently derives the same origin. If a caller explicitly supplies a conflicting Bicep host parameter, provisioning fails instead of applying it.
2. Infrastructure reserves the Profile host and the environment stamp: duplicate raw app settings, alternate colon spelling or Key Vault aliases cannot replace them. In TEST it also preserves the workload identity pin introduced in #79. Before activation, the workflow still sent the historical raw host; #79 discarded it rather than using it. The [exchange deployment workflow](../.github/workflows/azure-deploy.yml) omits the raw TEST host. Both the historical and activated paths therefore select the registered TEST origin; keep the activated exchange settings when publishing a branch. Production keeps its production origin and its existing workload identity selection. The [worker](../src/Niobium.Invoicing.Server/IdentityProfileEnvironment.cs) checks the final origin and relative Profile path before registering a client; a wrong manual setting cannot silently route a running worker to another environment. It cross-checks the environment stamp against the Azure site name where available, not ASP.NET's development/production labels. Core Tools and explicitly local mocks do not provision Azure.
3. The destination determines the service and its store; the **audience** determines which Entra resource the token is for. Current reviewed workflows configure the same resource app ID in both environments. Do not substitute the Invoicing ID-token audience or the TEST biller group for the Profile audience. Identity still validates issuer, audience, workload identity and permissions. Identity grants are environment-specific even where the audience is shared. Changing an audience or introducing a new environment requires coordinated review on both sides.
4. Configuration assertions use synthetic inputs: [deployment contract tests](../scripts/test_profile_environment.py) and [worker tests](../src/Niobium.Invoicing.Integration.Tests/IdentityProfileEnvironmentTests.cs). Neither can certify the live TEST grant or seed the TEST provider.

## Deployment and acceptance checklist

- Verify the expected TEST custom hostname is bound to the running TEST Function. Verify the deployed Identity TEST audience, its TEST data-account binding and its read and write permissions for the actual Invoicing TEST workload. Do not treat a healthy public endpoint or a resource group name as proof of the grant or row.
- With the provider owner, confirm the agreed TEST biller already has a synthetic profile under the reference invoice's management group in Identity **TEST**, or arrange separately authorized TEST-only seeding. The [deployed issuance test](../src/Niobium.Invoicing.Deployment.Tests/BillerInvoiceItemDeploymentTests.cs) reads its TEST reference invoice and creates a synthetic invoice billee; it does **not** create the Identity biller profile. Never copy a production record, broaden production access, or replace this check with a stub. Reconcile any earlier retained fixture under the standard procedure.
- Run the candidate deployment and the main-branch trusted test suite against that same deployed TEST instance. Verify the actual dependency target from the TEST issuance trace and that issuance, the exact reviewed release’s expected item layout and cleanup succeeded. The restored writer’s expected layout is the original key; the former scoped pilot is historical compatibility, not an Identity permission requirement. A 403 before table access is different from an authorized lookup with no matching row (404). Neither is permission to fall back.
- These guardrails do not change the reviewed exchange deployment workflow or its trust controls. Any future revision to the protected delivery pipeline requires reviewed activation; do not weaken the readiness controller or merge solely on local results. Older uncorrected branches can redeploy their old configuration to shared TEST. Coordinate the rollout and update or withhold stale branches before another feature run. No PROD rollout, access grant, automatic fixture edit or biller cutover follows from this checklist.
