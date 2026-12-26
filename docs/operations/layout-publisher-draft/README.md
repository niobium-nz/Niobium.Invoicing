# Inert source proposal: explicit ordinary invoice item writer mode (#164)

**Not an active workflow, configuration, package, manifest, or deployment.** All candidate source below is stored as text for review only. Its parent is the exact #182 candidate `a04f386af651f7213a5d5456f328ad02d49bf57b`, tree `34cf6a38bed60340ffede3c8c2d5df824b1b45d6`. That lane is not assumed accepted. Rebase and prove all source, parent bytes, and protected classification again after ordinary accepted main. Do not run the draft as a publisher or grant anything.

The runtime/infra proposal is separately preserved at `83640f2146c39115ddfa3b787ebb3d32ad2e890f`. Current deployed intent is TEST scoped writes and PROD legacy writes; the future runtime's default is legacy for missing config, not environment-dependent. The exact named GitHub environment variable `USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES` was found absent in both environments; no values were written. Before any later authorized release of this publisher, explicitly declare each environment's actually verified existing setting, never choose a value by label. Ordinary publication is not a layout cutover.

## Candidate source inventory

| Future source path | Exact predecessor Git blob (candidate basis) | Inert proposed Git blob |
|---|---|---|
| `scripts/deployment_identity.py` | `b9bfc01d058e1f1b3ef40667246b5b88ab8522c0` | `9db0bcef83002b30b9c2323843c1694da651cc63` |
| `scripts/release_custody.py` | `f457418618affd38c6f7dc061d410995579b27cd` | `2567e0b51ff02135e62fad4082f77952e28aa2b2` |
| `scripts/verify-release-package-only.py` | `a4e24b461a7466170296b4f5f912ba3e0b264ddd` | `f0cfbf1279ba0491c861bfc79b7565573e1371ac` |
| `.github/workflows/azure-deploy.yml` | `565cd3d817fca060ffce4635079acdb51a92ac7f` | `2d2f9c6f4b69b35ab0d59b75286b93da4ff8a2ab` |
| `scripts/test_deployment_identity.py` | `6d5dbe83a3e8e8ebb116f2b433e0ea99718056bd` | `e35cbfbf4224e0787cf0998014cf63877734afc6` |
| `scripts/test_release_custody.py` | `4978284f0020ff4aec21046847f540b0c065e87d` | `324241422e72cb9d786e951026328b325837ac3a` |
| `scripts/test_rollback_release.py` | `9b2330520ba87dd6ee64e668dacde033d969276b` | `2745010ecc62aa26f517c073647110775b0d3df2` |
| `scripts/test_release_package_only.py` | `6e4722caa49b6362a9f5a3a6ad21ee745cea0a4f` | `d5b4eaae3419f2cd24ecbf358a44e3c36513abf9` |
| `scripts/test_item_layout_contract.py` | `(new)` | `7db0576dc6dd5a8f53602dd755596c3c3b6b600a` |

Each file is named after the future source basename with a `.txt` suffix. The four protected active paths are unchanged in this WIP. There is no activation manifest or new feature branch/PR. The four publisher/custody/verifier sources must be staged as a coherent reviewed pair plus reviewed protected helpers; the test changes belong in ordinary source. Do not infer that the existing classifier admits this future combined stage. Verify exact classification/activation paths, protected byte and required-gate behavior, ordinary package and both deployed suites on a separately approved fresh rebase. If a strict rollback consumer lands first, rebase its test changes rather than overwrite them.

## Behavior and limits

- The five existing ordinary publisher/prepare jobs validate a single explicit lowercase Boolean before Azure login, carry it through immutable current-source and existing prepared TEST policy, and refuse a changed or absent choice. No new scopes or publisher identities.
- The existing authenticated publisher observes app setting names (to reject normalized aliases) with a projection containing only the designated nonsecret setting's value. All other projected values must be Boolean false. This still uses Azure's settings read operation; do not call it credential-free. Missing, ambiguous, malformed or unequal actual mode fails closed. No raw provider response is logged. The exact CLI query semantics and existing app settings authority must be proved in later separately authorized ordinary qualification.
- Before signing registration, existing TEST Login-reader action, existing fence/provision, and before continuing after provision, validate equality; after deployment compare the existing custody manifest to the observed setting and retain the normal immutable-package readback. No new retry or change of the storage placement. Observations are not atomic exclusion of independent external change.
- The custody manifest retains its existing schema and derives its mode only from the explicit current setting, not its tier. The existing rollback verification caller remains an observation against its selected manifest and requires no new publisher input. This changes neither rollback consumer nor any live rollback policy.
- The exact package proof uses fictional input and verifies the new setting is absent from clean build children. During a future inert preparation, the trusted main may import the old active custody for preflight; the selected staged publisher's preparation does not depend on a new custody function. The future actually active publisher requires the new custody behavior as a coherent release.
- Ordinary existing-environment publication deliberately refuses an absent or contradictory setting. First initialization of an undeployed environment, or a real data-placement cutover, is **not** an ordinary release and needs a separately designed and authorized workflow, not a label fallback.

## Verified source-only proof

Fifteen dedicated pure in-memory test cases passed across three groups: 12 candidate publisher/custody tests (explicit choices independent of labels, exact projection and malformed/alias refusal, existing rollback observation, prepared/current/custody/preprovision/postprovision drift, ordinary mocked order, and exact manifest), 2 exact old-custody prepare/package-boundary cases, and 1 five-job workflow binding case. Exact proposed Python files compile syntactically; the exact workflow separately parses with PyYAML BaseLoader and all five ordinary publisher paths were structurally inspected. No filesystem staged-selector execution, full existing hosted regression suite, Azure read, deployment, real row, credential, role, session, setting, or package publication was performed. The future normal Python test discovery does not require PyYAML. Existing adjusted tests are source-reviewed only pending later actual CI.

Next, only after #182's separately approved normal acceptance: fresh protected pins and independent exhaustive source/security review; separate authorization of actual inert preparation/admission; separately authorized current-valued environment variable declaration and actual stage/activation; finally exact configuration-controlled runtime/infra adoption and actual same-mode TEST/PROD verification. No operator should run an ad-hoc script or manually manipulate business rows.
