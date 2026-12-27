# Application and test changes

Use the [root process](../AGENTS.md). From this directory run
`python3 ../scripts/doc_context.py --task "short description" src/Niobium.Invoicing.Core/Flows/EmailFlow.cs`
with the actual repo-relative paths. Include the corresponding contract and tests.
[Model ownership](../docs/model-contracts.md), [domain responsibilities](../docs/domain-data-access.md)
and [wire compatibility](../docs/release-rollback.md) cross project boundaries.
Keep prior writer fixtures pinned. Any Contracts edit can trigger publication.
