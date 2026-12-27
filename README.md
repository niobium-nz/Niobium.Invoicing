# Niobium.Invoicing

Niobium.Invoicing calculates and issues invoices, renders them as HTML, and queues email notifications through the separate Niobium.Notification service. It is a .NET 10 Azure Functions application with shared C# contracts.

Small businesses can issue invoices over HTTP or through a trusted Service Bus producer. [MCP tools](docs/invoice-mcp.md) support status, previews, saved drafts, billee management and invoice issuance/browsing. Invoicing records delivery receipts and manual payments. The owner deferred payment processor integration. Accounting is outside the service boundary. See the [product and capability map](docs/product.md).

[Register a biller](docs/identity-business-binding.md) · [Configure a deployment](docs/environment-configuration.md) · [Connect ChatGPT](docs/authentication-rollout.md) · [Check what actually ran](docs/implementation-progress.md#public-registration-verification)

Each management group uses one logical Niobium.Identity application. Anyone authenticated for that application can register their own biller for free. The same rule applies in TEST and PROD. A deployment can have registration available with ChatGPT sign-in disabled.

An invoicing **tenant** is a management group containing biller businesses. Each biller belongs to exactly one group and invoices its own **billees** (the recipients of its invoices). In Notification, the sender tenant corresponds to the invoicing biller, not the management group.

## Working on a change

Start with [AGENTS.md](AGENTS.md) and [find the rule for your task](docs/README.md).
Run `python3 scripts/doc_context.py --task "change invoice defaults"` for the relevant decisions, guides and tests.
[How agents receive and enforce the rules](docs/development/agent-guidance.md) covers automatic reminders and CI.

## Repository map

| Project or directory | Responsibility |
| --- | --- |
| [Contracts](src/Niobium.Invoicing.Contracts) | Models, requests/commands, identifiers and arithmetic; published NuGet package. |
| [Core](src/Niobium.Invoicing.Core) | Issue/upsert/email/HTML flows, domains, embedded template and configuration. |
| [Server](src/Niobium.Invoicing.Server) | Functions triggers, middleware and service registration. |
| [Core.Tests](src/Niobium.Invoicing.Core.Tests) | Unit tests using mocked infrastructure and synthetic data. |
| [Integration.Tests](src/Niobium.Invoicing.Integration.Tests) | Local component, storage, compatibility and release contracts. |
| [Deployment.Tests](src/Niobium.Invoicing.Deployment.Tests) | Separate deployed TEST harness. |
| [Operations](src/Niobium.Invoicing.Operations) | Internal release inspection helper. The incident page lives in Server. |
| [infra](infra), [workflows](.github/workflows), [azure.yaml](azure.yaml) | Declared resources, provisioning hooks, deployment and publication. |
| [docs](docs/README.md) | Product, architecture, contracts, operations, decisions and validation evidence. |

## Start safely

Read [AGENTS.md](AGENTS.md) for working rules and [configuration and development](docs/configuration-and-development.md) for prerequisites and command status. `global.json` requests .NET SDK 10.0.100 with `latestFeature` roll-forward and Microsoft.Testing.Platform. Use the [test guide](docs/integration-tests.md) for local isolation and deployed verification.

```sh
dotnet build Niobium.Invoicing.slnx --configuration Release --no-restore --nologo
dotnet test --project src/Niobium.Invoicing.Core.Tests/Niobium.Invoicing.Core.Tests.csproj --configuration Release --no-build --no-restore
```

These commands require restored packages. The [clean-cache build](docs/configuration-and-development.md#clean-cache-verification) and [local Functions HTTP smoke test](docs/integration-tests.md#local-functions-http-smoke-test) document their tested revisions. A full isolated environment also needs Identity, Profile, storage and messaging configuration. A development environment name alone cannot isolate these dependencies. Do not start against existing resources or use credentials copied from tracked examples.

**Review [delivery behavior](docs/delivery-and-operations.md) before submitting changes.** The deployment workflow has no documentation path exclusion. Changes under Contracts, including comments or its README, can also qualify for package publication. The [standing delivery process](docs/pr-approval-handoff.md) covers reviewed changes and the resulting deployment. Keep production checks read-only.

## Read next

- [Task index and guide catalog](docs/README.md)
- [Architecture and invoice flows](docs/architecture.md)
- [Domain, money and persistence](docs/domain-and-data.md)
- [API and messaging contracts](docs/api-and-messaging.md)
- [Niobium package provenance](docs/niobium-integration.md)
- [Confirmed decisions and planned improvements](docs/decisions-and-risks.md)
- [Current implementation and dated receipts](docs/implementation-progress.md)

Source inspection describes implementation, not production correctness or readiness. Documents distinguish Observed, Verified, Owner-confirmed, Inferred, Proposed and Unknown claims. This repository uses [MIT license text](LICENSE.md).
