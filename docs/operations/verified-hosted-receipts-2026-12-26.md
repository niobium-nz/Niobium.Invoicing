# Verified hosted acceptance receipts (26 December 2026 UTC)

This record contains public CI run links and fixed aggregate outcomes only. It does not include environment configuration, operator instructions, identity or invoice references, or credential material.

| Scope | Public verification | Result |
| --- | --- | --- |
| Shared typed Identity adoption | [Reviewed TEST suites](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51867156621) | 118 candidate and 117 independent pinned-main cases passed |
| Standard release | [Normal PROD verification](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51873864878) | Five existing read-only checks passed |
| Portal adoption | [Pinned Release and browser tests](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51873938920) | Both jobs passed; synthetic remembered and transient browser sessions |
| Environment readiness | [TEST](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51873941846), [PROD repeat](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51875788971) | All 12 and 16 checks passed respectively. The prior automatic run correctly isolated a missing read-only permission. |
| Incident signals | [TEST aggregate diagnostics](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51858025232), [TEST alert configuration](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51861219326) | Two TEST rules, three metric series, one persistent stateful alert observed without duplicate instances; incomplete telemetry not asserted healthy |
| Direct incident diagnosis | [Reviewed TEST suites](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51867156621) | Synthetic same-host access/denial, isolation, unchanged records and cleanup verified; no real operator exercised |
| Reviewed release-controller preparation | [#168 exact review](https://github.com/niobium-nz/Niobium.Invoicing/pull/168#pullrequestreview-6512157783), [standard PROD](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51891896645) | Both actual TEST suites 118/118; all five normal PROD read-only checks |
| Reviewed release-controller activation | [#169 exact 5he11 review](https://github.com/niobium-nz/Niobium.Invoicing/pull/169#pullrequestreview-6512386563), [TEST](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51892547126), [standard PROD](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51897975489) | Both actual TEST suites 118/118, exact active binary verified; private package custody receipts for TEST and PROD; five PROD read-only checks pass through existing credential fallback (automatic fixture lookup permission-denied) |
| Public Contracts release | [Official readback](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51874609737), [new verifier proof](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/51876201474) | 2.0.133 signature and exact public source/metadata verified, independent of publication |

The standard release verification does not imply a separate production operator grant, real notification, invoice change, or activation of optional server response modes. TEST evidence is not a business-data recovery guarantee. The direct operations page intentionally remains read-only.
