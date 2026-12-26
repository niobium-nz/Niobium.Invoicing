# Shared authoritative Profile registration adoption (source proof)

Niobium #43's signed Profile 5.0.162 and Platform.Profile 5.0.162 are verified
from framework commit 648ba7268fc309899989824bd3a164ae5400c569
([publication 51886584614](https://github.com/niobium-nz/Niobium/actions/runs/51886584614)).
Their Abstractions, Helper, Identity and Platform dependencies are signed 5.0.160.

The Invoicing `BillingProfiles` adapter consumes `IAuthoritativeProfileService<Biller>`
for fresh exact-identity read and conditional create only. It owns product-specific
Biller validation and translates typed outcomes. A verified authoritative Missing
is the only admission for registration; confirmed conflict is re-read and
compared; uncertainty or unavailable authority cannot overwrite a profile.
The shared Profile adapter, not a local HTTP stack, owns transport, freshness,
conditional request and credentials. The owning domain still reserves and
verifies the same BillerHome management group.

The host reuses its existing assigned workload identity
(`AzureWebJobsStorage:clientId`) and configured Profile resource; the shared
options select the same authority and preserve the twenty-second authoritative
budget. No extra configured secret, new identity or manual role grant. Unconfigured
local generic-profile callers retain legacy behavior. Normal invoice retrieval
continues through the shared legacy (cached) `IProfileService<Biller>` capability;
it is not silently converted to authoritative registration.

This branch is isolated source proof, not a deployment. The shared library's
independent transport tests cover HTTP freshness, identity binding, conditional
201/412 and failure provenance; product tests use a typed authority fixture with
actual isolated Table repository and registration/normal token and invoice
flows. Require actual reviewed hosted TEST registration and existing ordinary
Profile reads against the same tier before normal protected release. This work
does not enable the separate #158 global semantic storage mode or any other
optional authorization/provisioning capability. Keep #160 open until actual TEST
proof and reviewed rollout; no real user enrollment, reassignment or invoice
creation is authorized by this WIP.
