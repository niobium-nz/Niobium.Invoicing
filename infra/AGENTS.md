# Infrastructure changes

Follow [root instructions](../AGENTS.md). Run `python3 ../scripts/doc_context.py infra/main.bicep`
with your actual repo-relative paths. Check [settings flow](../docs/delivery-and-operations.md#provisioning-and-settings-flow)
and [environment inputs](../docs/environment-configuration.md). Keep reusable hosts environment-neutral.
Staged publisher changes do not authorize runtime activation or a data migration.
