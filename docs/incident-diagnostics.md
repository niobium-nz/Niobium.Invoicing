# Invoice incident diagnostics and recovery

<a id="rule-incidents"></a>

<!-- rule:incidents -->
Use reviewed aggregate diagnostics for queue signals and the same-tier, authenticated operations page for private invoice investigation. Keep business identifiers, credentials and raw telemetry out of public Actions inputs, logs and artifacts. Missing signals prove neither health nor failure. A timeout or dead letter never authorizes replay, a writer takeover or a resend.
<!-- /rule -->

The invoice-command processor already emits the [bounded queue measurements](queue-observability.md).
The queue acknowledges commands, not successful issuance or recipient delivery. These operational
signals are intentionally incapable of deciding that a biller has issued an invoice or that a
recipient received a notification.

## Aggregate diagnosis

Use the **Invoice aggregate incident diagnostics** workflow from reviewed `main`. Select TEST
or PROD and a 30- or 60-minute lookback. No invoice ID, biller, token, recipient or other private
identifier is an input. The same workflow selects the appropriate existing tier after an actual
runtime deployment/test failure (not a compilation failure, cancelled job, superseded retry or
unrelated PR). It queries the ordinary environment OIDC identity for bounded broker and
Application Insights aggregates; no application request, storage data-plane business row, queue
message body or notification is issued.

The public workflow summary exposes only fixed signal labels, the public deployment revision,
and complete/incomplete metric coverage. Actual broker counts, processing volumes and queried
numeric telemetry stay in the tier’s Azure Monitor/Service Bus; follow the private Azure portal
for the underlying values. A public run never displays or publishes those counts. It excludes the most
recent ten minutes of application telemetry and five minutes of broker telemetry to allow ingestion.
Unknown or missing series are reported as unverified rather than filled with zeros. A
`no_configured_signal_observed` classification is not a health or delivery guarantee. Lack of
traffic can legitimately result in unobserved telemetry; a broker queue with no incoming traffic
is not automatically a failed implementation.

Initial **provisional** signals: a non-empty dead-letter count; the queue disabled for receiving;
active backlog with no observed processor attempt; three adjacent five-minute bins with age at
least 60 seconds or at least three failed attempts; fifteen consecutive one-minute bins with
positive minimum active messages and zero completed messages. Failed counts are attempts,
including retries. Aged samples are observed starts, not unsampled oldest queue age. The
broker-completion signal is an observation over a bounded platform window, not proof that a
particular writer failed. Calibrate these thresholds against measured TEST/PROD behavior before
treating them as operational targets.

## Automatic alert definitions

The independent **Invoice incident alert configuration** workflow accepts a tier and action:
`plan` (default, no changes, previews enabling the rules), `enable`, or `disable`. It verifies
reviewed main, environment account, and exact existing invoice queue. Only two specifically
owned Azure Monitor metric alert rules may be created or modified; no application or broker
resource, credentials, delivery path or data-plane state is changed. Existing unexpected alert
definitions or action groups are not overwritten. A disable operation never creates a missing
rule; an already matching state is a no-op. ARM what-if uses full resource payload semantics for
Modify/NoChange, projecting only IDs and change kinds before the script receives the result. The source is `infra/incident-alerts.bicep`.
The rules do not run as part of ordinary deployment.

The two stateful rules use the existing Azure Service Bus namespace and exact
`EntityName = issueinvoicecommand` dimension, evaluated every minute:

- Maximum dead-lettered message count above zero over five minutes.
- Minimum active message count above zero **and** total completed messages at most zero over
  fifteen minutes (Azure REST metric name `CompleteMessage`).

They auto-mitigate when the signal clears. The Azure Monitor rule window and any missing-sample
behavior should be tested in TEST before enablement; the separate aggregate workflow checks
complete coverage before classifying the latter as a sustained broker signal. Azure Monitor
alerts may fire without establishing why a particular invoice has not completed. There are three
metric time series per tier; billing depends on the subscription's existing monitored series.
No paid polling schedule or action group is created here. Alerts are visible as stateful instances
in that tier's Azure Monitor, not yet forwarded to an external notification channel or GitHub.
See [Service Bus metrics](https://learn.microsoft.com/azure/azure-monitor/reference/supported-metrics/microsoft-servicebus-namespaces-metrics),
[metric alerts](https://learn.microsoft.com/en-us/azure/templates/microsoft.insights/2018-03-01/metricalerts),
and [Azure Monitor pricing](https://azure.microsoft.com/en-us/pricing/details/monitor/).

Before enabling in PROD, verify the actual TEST plan, the exact rule readback and a bounded
synthetic TEST signal, and check the expected platform monitoring charges. Ordinary deployment
does not toggle these rules. An operator can inspect the stateful alert or run the aggregate
workflow without an ad hoc CLI. No automatic recovery or notification is implied by either.

## Private targeted investigation

This repository and its Actions runs are public. Never put real invoice, operation, biller,
tenant, notification correlation, recipient, request body, token, or raw telemetry in workflow
inputs, output, artifacts or commits. Use the existing [same-host operations page](operations/invoice-incident-page.md)
with an active registered biller and the group-specific operations read
entitlement. The page accepts one exact reference privately and returns
bounded classifications. It performs no repair. [Hosted TEST evidence](operations/verified-hosted-receipts-2026-12-26.md)
covers synthetic access, denial, isolation and cleanup. Verify the actual
tier's configuration and authorization before use.

A recovery action is separate from observation. A timeout, missing telemetry, dead letter,
stale preparation or uncertain provider send does not prove the previous writer is fenced. Use
the existing conditional recovery and idempotency domain rules described in [invoice recovery](invoice-recovery.md);
a proven safe retry must match the exact original content, state and ETag. Do not blindly replay
an uncertain command or recipient delivery. Notification owns provider delivery and its defined
uncertain-submission policy. No live recovery, invoice mutation, resend or expanded grants are
authorized by this document. Follow-up recovery and alert routing remain tracked
in [#140](https://github.com/niobium-nz/Niobium.Invoicing/issues/140).
