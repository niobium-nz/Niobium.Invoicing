# Application rollback contract — WIP checkpoint (#136)

Source-only checkpoint based on exact reviewed main `7a8b1ec43674314a8a251ebc868630489d10aa57`. Not a new active publisher, deployment, executable operator procedure, compatibility assertion, or restore authorization. No live data, keys, fixture content, or settings are present.

## Proven so far

The pure bounded prototype in `scripts/application_wire_contract.py` classifies actual generated Functions metadata shape and a deterministic application/model descriptor. It retains the full canonical trigger/binding declaration; it refuses unknown/ambiguous/missing declarations, missing referenced schemas, unsupported descriptor version, incomplete compiled inventory, and unmatched queue or timer classifications. Synthetic route/method/auth/queue/timer and DTO/semantic changes produce different digests. 8 isolated Python synthetic cases passed, all in memory. These are fictional fixture tests, not actual compiled package or deployed rollback acceptance.

## Next steps before any PR is ready

1. Ordinary compiled integration tests generate a deterministic descriptor from the actual `FunctionAttribute` inventory, declared typed HTTP request/response and queue models using their existing serializer settings and the standard [System.Text.Json schema exporter](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/extract-schema). Existing MCP/OAuth, rendered documents, health and other manual/non-JSON contracts remain explicitly classified; actual serializer fixtures and reviewed semantic versions remain necessary. Do not add a second manually maintained route listing or infer compatibility from an unverified arbitrary metadata blob.
2. Bind the generated descriptor and actual packaged `functions.metadata` to the existing private versioned release custody manifest and bounded public authenticated digest receipt. Fold the classifier into the existing protected custody helper rather than introduce an unprotected dependency. Strict historical v1 remains readable and byte-identical for custody, never retroactively assigned v2 compatibility. Unknown/missing/incompatible application contract refuses rollback and check-only before deployment. Existing private storage/auth/MCP/layout checks stay required.
3. Use the established reviewed preparation + exact helper/publisher activation, ordinary credential-free package-only proof, normal deployed candidate and separately pinned-main TEST, independent exhaustive current head review, and normal protected merge. No custom test-specific runtime or alternate proof workflow, no manual environment/secret, no real rollback until two distinct compatible accepted packages are independently proven. No Portal consumer switch or restore to a pre-new-owned-query artifact in the meantime.

The current native TEST recovery rehearsal holds the existing shared lane. This branch contains no active workflow or deployed configuration changes.
