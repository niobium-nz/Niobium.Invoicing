# Architecture and flows

<a id="rule-composition"></a>

<!-- rule:composition -->
Register each application module once per IServiceCollection with TryBeginModuleRegistration. Server chooses concrete providers and resource control order. Core owns application, domain and billing configuration. Reusing a collection preserves its original configuration. Never use process-wide loaded flags or change the IdentityModel PII switch in a module, even for development.
<!-- /rule -->

<a id="rule-notification"></a>

<!-- rule:notification -->
Keep invoice-specific fixtures and end-to-end tests in Invoicing. Notification is an independent service. Map the biller to its Tenant at the boundary and leave template values unencoded. HTTP and reviewed MCP issuance never notify. Only eligible retries reuse the frozen payload and message identity. Notification owns downstream recovery and suppression.
<!-- /rule -->

[Compiled interface inventory](interfaces/release-contracts.md) · [Application queries](interfaces/owned-application-queries.md) · [Billee commands](interfaces/owned-billee-commands.md) · [MCP issuance](mcp-invoice-issuance.md)

Server exposes the read-only [incident page](operations/invoice-incident-page.md)
and receives delivery and failure events from Notification.
The [Operations executable](../src/Niobium.Invoicing.Operations/Program.cs)
is a separate inspection helper for the reviewed release process.

## Context and ownership

The application is a .NET 10 Azure Functions isolated worker. `Contracts` supplies shared models/arithmetic, `Core` orchestrates and renders, and `Server` supplies transport entry points and composition. `Core.Tests` references Core and Contracts. Server references Core, which references Contracts. Niobium NuGet packages provide infrastructure abstractions/adapters; [matched versions](niobium-integration.md) matter.

```mermaid
flowchart LR
    Client["Biller UI / API consumer"] -->|Bearer HTTP| Server["Invoicing Functions"]
    Store["Private integration: Niobium.Store"] --> Incoming["issueinvoicecommand queue"]
    Incoming --> Server
    Billee["Billee without an account"] -->|Invoice link| Server
    Server --> Core["Issue / Upsert / Email / HTML flows"]
    Server -->|Authenticate selected app| Identity["Niobium.Identity"]
    Core -->|Workload token and approved keys| Profile["Identity Profile GET and PUT"]
    Core --> Tables["Azure Table Storage"]
    Core --> Outgoing["Notification queue"]
    Outgoing --> Notify["Separate Notification service"]
    Notify --> Email["Email provider / recipient"]
    Server -->|Resource SAS| Client
    Client -->|Scoped direct access| Tables
    MCP["ChatGPT"] -->|OAuth and scoped MCP tools| Server
```

API and table SAS are separate access paths. Queue access is an infrastructure trust boundary; it does not repeat HTTP user checks. Profile authorization, Notification templates/provider acceptance and actual Azure deployment state are external responsibilities. A management group is not a Notification sender tenant: the sender is the biller (Q02).

## Initialization and lifetimes

Evidence: [Program.cs](../src/Niobium.Invoicing.Server/Program.cs), Server [DependencyModule](../src/Niobium.Invoicing.Server/DependencyModule.cs), Core [DependencyModule](../src/Niobium.Invoicing.Core/DependencyModule.cs), and pinned framework sources in [integration](niobium-integration.md).

1. The worker checks [Profile routing](identity-profile-environments.md) before and after creating the builder. `ConfigureFunctionsWebApplication` enables ASP.NET integration.
2. `AddInvoicing` adds platform, identity, service-principal profile access, messaging, tables, resource-token support and Core.
3. Core binds `BillingOptions`, requests the host's abstract messaging selection and scans its assembly for domain components/flows. Server owns concrete Table, Service Bus and Profile provider registration. Core does not mutate process-wide IdentityModel PII logging.
4. Server registers invoice-item ownership control/default table entitlements and a `NotifyCommand` broker using `NotificationQueueOptions`.
5. The worker adds [biller registration](identity-business-binding.md), maps the existing registered applications and eligibility fact onto the shared Identity options, and adds [MCP OAuth](authentication-and-mcp-oauth.md). `UsePlatform` then `UsePlatformIdentity` compose the single shared bearer, `POST /token` and resource-token pipeline.
6. `Build().Run()` starts the host. It was not run during discovery/validation.

Flows, domains, repositories and relevant profile/broker registrations are transient; the HTTP context accessor is singleton. `Lazy<T>` supports deferred resolution. Application module registration is idempotent per `IServiceCollection`; separate builders can each register the complete graph with their own configuration. Provider and domain lifetimes remain distinct across containers. Template caches are separate. Shared external provider cache semantics are outside that application registration guarantee (tracked in #160). No application-specific domain-event handlers are registered here; generic support does not prove an application event publication workflow.

Server also registers singleton `InvoiceQueueTelemetry` and its meter with the
existing Niobium OpenTelemetry pipeline. It measures queue age and processing
attempt duration/outcome around the complete consumer invocation without changing
business flows. After the installed Functions resource detector runs, registration
preserves nonblank `SERVICE_NAME` and `SERVICE_VERSION` in the shared telemetry
resource; absent values retain detection. See [queue measurements](queue-observability.md) for units,
cardinality, cancellation semantics and verification limits.

[DeploymentInfo](../src/Niobium.Invoicing.Server/DeploymentInfo.cs) exposes `GET /health` with the running commit. It does not probe dependencies. There is no `/alive` route.

## Issuance and partial failures

```mermaid
sequenceDiagram
    participant Caller
    participant Entry as HTTP or queue handler
    participant Issue as IssueFlow
    participant Upsert as UpsertFlow
    participant Profile as Profile service
    participant DB as Table repositories
    participant Email as EmailFlow
    participant Bus as Notification broker
    Caller->>Entry: Request / IssueInvoiceCommand
    Entry->>Issue: Entry-specific checks completed
    Issue->>Upsert: RunAsync
    Upsert->>DB: Load stored invoice and items
    opt New invoice
        Upsert->>Profile: Retrieve biller by tenant and biller ID
        Upsert->>DB: Retrieve billee unless embedded
    end
    Upsert->>DB: Conditionally claim preparation
    Upsert->>DB: Read and delete previous items
    Upsert->>DB: Create supplied items, read back, mark ready
    alt NotifyBillee is true
        Issue->>Email: RunAsync
        Email->>DB: Read invoice and items
        Email->>DB: Verify items and conditionally freeze content/token/endpoint
        Email->>Bus: Enqueue NotifyCommand
        Email->>DB: Save Delivered timestamp with the same token
    end
    Issue-->>Entry: Completion or propagated failure
```

HTTP issuance forces `NotifyBillee=false`. The trusted message path can notify and supplies an embedded billee.

The reviewed-issuance and draft-estimate application flows reuse [InvoicePlanning](../src/Niobium.Invoicing.Core/InvoicePlanning.cs) for party lookup and commercial construction: owner/tenant/billee validation, invoice snapshot, currency, line amounts, due-date defaults and the existing InvoiceValidation arithmetic. The stable line limit belongs to that application policy rather than a channel flow. [Planning contracts](../src/Niobium.Invoicing.Core/InvoicePlanningContracts.cs) live in the Core root namespace, not a transport/use-case namespace. The private draft and reviewed-operation codecs keep the same stored format, version, content/review hash and version-specific line ordering. The Core assembly is not the published Contracts package; no public JSON schema or tool identifier is changed by this internal namespace separation.

Ingress policies remain deliberate: draft estimates accept incomplete descriptions and do not require a registered BillerHome; reviewed issuance requires a registered owner, complete normalized lines, unchanged reviewed quote, exact operation allocation and no notifications. Both enforce the applicable party and disabled-billee rules before constructing a plan. The pure builder does not allocate an invoice, persist a row, render HTML, select an actor or deliver a message. Reviewed issuance uses caller-supplied line IDs (including stored legacy allocation ordering); HTTP/queue upsert and notification policy remain separately owned. Existing durable operation origins and audit messages remain unchanged. Cross-flow tests compare cents, currency and defaults for 1, 10 and 100 lines, with explicit and default due dates. Existing version, legacy codec, reviewed drift, issue and rendering tests continue to guard the original wire/domain boundaries.

 `IssueFlow` does not combine stages into a transaction. `UpsertFlow` loads the stored aggregate, conditionally claims item preparation and verifies read-back content. `EmailFlow` freezes that content before enqueue. See [recovery](invoice-recovery.md) for partial-failure and abandoned-writer limits.

### Application outcomes and channels

[InvoiceApplicationFailure](../src/Niobium.Invoicing.Core/InvoiceApplicationFailure.cs) classifies the shared framework's named InternalError codes into application outcomes. Reviewed issuance explicitly distinguishes a stale review, an exact-operation retry, an uncertain operation, an operation ID bound to another request and an unavailable billee. The restored original-layout writer adds a non-data internal outcome for definitive invoice-ID admission refusal; a matching or uncertain parent is never reallocated by that outcome. These remain the same framework exception type/code and HTTP status; only internal, non-data exception metadata carries the finer distinction. The shared Platform middleware remains the HTTP error authority, and the private marker is not serialized through its Reference property.

[InvoiceMcpFailurePolicy](../src/Niobium.Invoicing.Server/InvoiceMcpFailurePolicy.cs) maps the same outcome to deliberately safe messages for each MCP use case, including indistinguishable unavailable-owner/not-found results and the visual-link concealment boundary. No internal exception diagnostics are sent as MCP instructions, no automatic retry is performed, and unknown failures or cancellation propagate rather than claiming success. The reviewed-issue caller receives explicit original-operation guidance only where the domain has established it; uncertain/conflicted state requires checking the existing operation first. Raw infrastructure status and conditional-write semantics remain a distinct repository-contract concern (#158), and OAuth errors/challenges remain governed by the shared Identity/protocol boundary (#157). No tool, scope, public HTTP error code, private data or notification semantics change.

Failure boundaries matter: profile lookup may fail before writes; invoice save can succeed before item replacement fails; item deletion can succeed before creation fails. New token persistence precedes enqueueing, so its failure prevents notification publication. Enqueueing can still succeed before Delivered persistence fails. Repeating the operation can repeat earlier work. Azure batch limits apply within repository operations, not across the flow. See [persistence](domain-and-data.md) and [retry contracts](api-and-messaging.md).

## Viewing and sending

`HTMLFlow.RunAsync` retrieves an invoice domain, checks the saved legacy token or current managed link, renders encoded invoice parameters, enumerates item domains, renders each encoded line and replaces the marked line block in the embedded template. `HtmlTemplate` performs single-pass substitution; URL attributes are prepared separately. Formatting uses stored invoice culture/timezone and selected currency formatters. Rendering has no storage write. Saved `Template` does not select the HTML resource.

`DebugInvoice` (Q27) calls the explicit `HTMLFlow.RunForDebugAsync` entry point behind host Functions-key authorization. It shares the public renderer and line assembly but does not run public link-token authorization. This read-only diagnostic path never creates a token, freezes or sends; the public flow keeps [link validation](invoice-recipient-links.md). Invoice/items remain separate reads, so this is not a transactional snapshot.

`EmailFlow.RunAsync` reads persisted data and returns early for a blank recipient email. `InvoiceDomain.FreezeAsync` verifies items and persists the content freeze, link state and endpoint before enqueue. The flow builds unencoded invoice/line parameters and `NotifyCommand`, enqueues, then calls `OnDeliveredAsync`. Existing emailed links retain their token on resend (Q17). Provider delivery is outside this application. `Delivered` is an observed enqueue-related timestamp, despite its name.

The [lifecycle](invoice-lifecycle.md) tracks delivery separately from cancellation and preserves payment history. Confirmed recipient mail-server acceptance can mark delivery. A cancellation requires evidence that no payment has ever occurred. A late receipt cannot undo cancellation.

## Decisions and limits

The owner confirmed that overwrite-based persistence was originally a simple retry/idempotency strategy for trusted usage, and private queue integration intentionally omits user-principal checks. These are retrospective explanations, not inferred historical decisions. Other rationale remains Unknown. See [decisions](decisions-and-risks.md); the current research implementation is tracked in the [acceptance ledger](implementation-progress.md).
