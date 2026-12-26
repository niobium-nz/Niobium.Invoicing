# Shared authoritative Profile registration adoption (source proof)

The authoritative API first appeared in signed framework #43, Profile and
Platform.Profile 5.0.162. The subsequent .164/.169 coherent graph and
credential-free package proof from the previous WIP are documented in #160.

Independent source review found a real durable field-name compatibility
dependency. Existing Invoicing registration serializes BillerRegistration
using declared member names; the old shared conditional-create overload uses
web camel-case. The Identity authority persists raw top-level names. A
case-insensitive CLR read alone is not proof of durable schema compatibility.
[Niobium #50](https://github.com/niobium-nz/Niobium/issues/50) and
[Niobium.Identity #28](https://github.com/niobium-nz/Niobium.Identity/issues/28)
own the shared and authority corrections. Use the actual verified signed
[Profile handoff 5.0.172](https://github.com/niobium-nz/Niobium/issues/50#issuecomment-8094311405)
from exact framework main `a96a89f8`; publication
[51953614697](https://github.com/niobium-nz/Niobium/actions/runs/51953614697).
The shared `CreateIfAbsentAsync` explicit
`ProfileRegistrationFieldNames.DeclaredMemberNames` overload preserves the
legacy Biller registration's declared member contract. Core and Contracts
Profile, and server Platform.Profile, are pinned to 5.0.172, with prior
Platform/Functions/Identity/ServiceBus/StorageTable 5.0.169 and Identity,
Database.StorageTable/Channel.Identity 5.0.164, base .160 intact.

The Invoicing `BillingProfiles` adapter consumes
`IAuthoritativeProfileService<Biller>` for fresh exact-identity read and
conditional create, explicitly chooses declared member names, owns product
validation and maps typed outcomes. A verified authoritative Missing alone
admits registration; confirmed conflict is re-read and compared; uncertainty
cannot permit overwrite. Shared Profile owns transport, freshness, field
contract, conditional requests and credentials. The domain retains
BillerHome group reservation and exact eligibility, and ordinary shared
cached Profile reads remain unchanged by registration.

Reuse existing assigned workload identity (`AzureWebJobsStorage:clientId`)
and configured Profile resource with explicit shared options, twenty-second
budget and no additional secrets or grants. Unconfigured local legacy
callers retain prior behavior. Do not enable #158 semantic repository mode
or #165 optional provisioning.

This WIP is based on actual reviewed main `1ca0c18e7abe209e5c6da8af01cd7e4a3bbdd727`
after inert #164 preparation #177. Prior #176 ordinary reviewed TEST
return-current passed 123/123; #136 restore continuity itself remains
unaccepted, no new rollback is implied. The signed consumer graph is ready
for credential-free compile and synthetic proof only. Standalone Identity
#28 authority persistence and ambiguity handling must be actually accepted
before this consumer undergoes independent deployed TEST registration,
repeat/equal/conflict and ordinary read/own-group regression, then protected
reviewed release. No live enrollment, reassignment, configuration/role
mutation, new invoice or unsafe operation is authorized by this source WIP.
