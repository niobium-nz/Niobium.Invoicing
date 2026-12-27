# Invoice queue measurements

B07 / Q28 #13 calls for initial queue-age and processing-latency measurements.
`IssueInvoiceCommandConsumer` now measures each invocation through
[`InvoiceQueueTelemetry`](../src/Niobium.Invoicing.Server/InvoiceQueueTelemetry.cs).
This observes the existing issuance flow; it does not change persistence, retries,
message identity, cancellation handling or notification delivery semantics.

| Instrument | Type / unit | Meaning | Attributes |
| --- | --- | --- | --- |
| `niobium.invoicing.queue.age` | Histogram / seconds | Start time minus Service Bus `EnqueuedTime`, sampled once per attempt | None |
| `niobium.invoicing.queue.processing.duration` | Histogram / seconds | Monotonic elapsed time through parsing, validation and awaited issuance | `outcome` |
| `niobium.invoicing.queue.processed` | Counter / attempts | Attempts that finished or threw, including repeated deliveries | `outcome` |

`outcome` is one of `succeeded`, `failed` or `cancelled`. Cancellation is recorded
only when processing throws `OperationCanceledException` and the invocation's
cancellation token is requested. Other exceptions, including an unrequested
cancellation exception, are failures. The original exception is rethrown so the
Functions host retains control of retry/dead-letter behavior.

Missing/default enqueue timestamps produce no age sample. Future timestamps are
clamped to zero because host/broker clocks can differ. Elapsed processing time uses
`TimeProvider` timestamps, so a wall-clock correction does not change the duration.
Redelivery samples age again from the message's original enqueue time and counts
another attempt. Counters do not count unique invoices, provider submissions or
recipient deliveries. A successful attempt may have notification disabled.

There are no invoice, biller, tenant, billee, message-ID, recipient, payload or
exception-text metric attributes. The fixed outcome set bounds cardinality.
The platform's existing service/version/environment resource attributes remain
separate from these application measurements.

## Framework integration

For current package versions check the [Server project](../src/Niobium.Invoicing.Server/Niobium.Invoicing.Server.csproj)
and [dependency map](niobium-integration.md). For operational signals use
[incident diagnostics](incident-diagnostics.md).

`AddInvoiceQueueTelemetry` registers a singleton observer and the
`Niobium.Invoicing.Queue` meter with the existing OpenTelemetry builder. The
container-owned `IMeterFactory` owns meter disposal. An existing `TimeProvider`
registration is preserved; production defaults to `TimeProvider.System`.

At the PR #18 milestone, Niobium.Platform **4.0.61**, source
[`c246274`](https://github.com/niobium-nz/Niobium/blob/c2462746614ee6c768d725c99e3c54df2e3848c8/Niobium.Platform/ServiceDefaultsExtensions.cs),
configured metrics and exporters. Its Azure Monitor exporter is enabled
by `APPLICATIONINSIGHTS_CONNECTION_STRING`; its OTLP exporter is conditional on
`OTEL_EXPORTER_OTLP_ENDPOINT`. This change adds the meter to that pipeline and
introduces no exporter, destination, credential or package upgrade.
That milestone used Functions composition 4.0.60 at source
[`1fa0449`](https://github.com/niobium-nz/Niobium/blob/1fa044968f504ef575021720c728a17dc72bb067/Niobium.Platform.Functions/DependencyModule.cs).

That Functions module calls `UseFunctionsWorkerDefaults` after Platform configures
its resource. The installed Worker.OpenTelemetry 1.2.0
[`FunctionsResourceDetector`](https://github.com/Azure/azure-functions-dotnet-worker/blob/e704163e5177f5364bf168ce1d554772b886a069/src/DotNetWorker.OpenTelemetry/FunctionsResourceDetector.cs)
then overwrites `service.name` and `service.version` with its site/assembly
defaults unless the corresponding `OTEL_` environment overrides exist. The
deployed assertion exposed that mismatch with the configured workflow version.
`AddInvoiceQueueTelemetry` now reapplies nonblank `SERVICE_NAME` and
`SERVICE_VERSION` after that detector. Missing/blank settings preserve detection;
the detector's other metadata remains. This shared resource configuration also
aligns tracing/logging identity with those explicit settings. Existing dashboards
grouped by the Functions site/assembly fallback must use the configured service
identity for new telemetry. No exporter, host setting or package is changed.

## Evidence and limits

Nine component cases execute the actual consumer and collect through the actual
OpenTelemetry `MeterProvider`/reader with a local exporter. They cover awaiting
issuance, a wall-clock change, flow failures, requested and unrelated cancellation,
malformed transport, missing/future enqueue timestamps and repeated delivery.
They verify instrument names, units, values and the complete attribute set.
Repeated service registration does not duplicate observations.
Four additional cases compose the installed Functions defaults and verify metric
and trace identity with both explicit settings, each setting alone, and blank
settings. The explicit-identity case failed before the fix and passes afterward.

`Deployed_queue_measurements_reach_the_current_test_Application_Insights` sends an
owned synthetic invoice with notification disabled through the existing test
queue and requires its persisted total. It then queries the existing test
Application Insights component through the workflow's Azure identity, after
matching its instrumentation key to the verified Functions host's exporter.
The query requires all three metric names, nonnegative values, nonempty samples
and a successful processing outcome/count. It filters by the workflow's exact
service version, test service name and a timestamp after this case started, so
historical deployment measurements cannot satisfy it. Export/ingestion has a
six-minute deadline; missing configuration, query access or measurements fail.
Only the number of verified instruments is returned; configuration, billee data
and raw telemetry are not logged. The case uses existing runner settings and
resources, performs no provisioning and sends no notification. It never runs in
production. Local tests verify the instrument units; Azure Monitor's metric
conversion does not carry those units into `customMetrics`.

PR #18 records CI and review evidence for that revision. A local build or
exporter pass cannot establish Azure ingestion. Alert thresholds and capacity
require separate measurements. Refer to [provider receipts](invoice-lifecycle.md#provider-delivery-receipts)
for delivery and failure evidence. This consumer cannot infer a delivery outcome from an
enqueue acknowledgement.
