# Shared repository semantic outcome migration (source-only handoff)

This isolated candidate addresses Invoicing #158 against the exact signed framework
#42 release 5.0.160 (source 319b090d11a345e296048686d3c9f8630986add6,
NuGet publication 51884730255). It is not a deployable release and does not
change current TEST/PROD options. The shared host boundary follow-up
[Niobium #48](https://github.com/niobium-nz/Niobium/issues/48) must be signed and
adopted before the single whole-service semantic failure opt-in, including the
actual protected Identity/entitlement failure test. Do not merge this source
candidate with production's legacy exception behavior still active.

- Business recovery consumes `RepositoryFailureException.Kind` and
  `WriteOutcome` from the shared abstraction. A known competing write permits
  only existing exact readback/reconciliation or a safe conditional failure;
  unknown/partial/possibly committed outcomes propagate or retain a fence.
- Line replacement has two separate delete and create calls. If deletion already
  completed, a later definitely rejected create must not be interpreted as
  an entirely uncommitted replacement. Reading back or updating the parent after
  successful lines is also not a reason to release preparation.
- Current test adapters opt into the shared failure contract, with SDK zero
  write retries verified by their fixture construction. Historical executable
  behavior is exercised using separate prior-version native-mode test
  repositories, not modified historical source. Direct SDK cleanup fixtures
  remain separate.
- The read-only incident and OAuth inventory adapters belong in server/operator
  infrastructure, not the application Core. Narrow direct queries project
  their existing minimum fields; the inventory converts its own read boundary
  into shared provider-neutral failure kinds. Core has no StorageTable package
  reference. The internal reconciliation executable remains read-only.

The credential-free hosted proof is limited to public packages, isolated
Azurite/Functions, synthetic records and source/package checks. Its loopback
configuration explicitly opts into semantic failures only in that local
environment. Existing reviewed release, TEST/PROD, and package publication
controllers are not invoked from this WIP branch. Complete actual signed #48
host error handling, domain and current-vs-prior storage tests, and reviewed
exact deployment before setting the production option. Keep #158 open until
that actual acceptance. No new provider, schema, permissions or data migration.

