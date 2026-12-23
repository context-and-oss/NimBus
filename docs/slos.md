# Service level objectives

This page proposes service level indicators (SLIs) and starting objectives for a NimBus
platform deployment, and links each objective to the Azure Monitor alert that guards it. It is
for whoever runs the platform. Endpoint owners get their own business alerts from the WebApp's
[alert rules](notifications.md#alert-rules-alerts-tab); the rules here watch the platform
underneath them.

> **The targets below are starting points, not measurements or guarantees.** They have not yet
> been measured on a load test run. Measure your own baseline with the CrmErpDemo load test
> (`tests/CrmErpDemo.LoadTest.Tests`) or a week of production traffic, then set each objective
> a little below what you see. The workbook below shows every indicator.

## Indicators and starting objectives

| SLI | How it is measured | Starting objective | Guarded by |
|---|---|---|---|
| WebApp availability | Share of time the WebApp instances pass the App Service health check on `/alive`, and `/ready` answers 200 from your own probe | 99.5% per 30 days | `webapp-health`, `webapp-5xx` |
| Resolver outcome-write latency | `nimbus.resolver.write.duration` | 95th percentile of one-minute means below 500 ms | `resolver-store-retries`, `cosmos-ru` or `sql-dtu` |
| Resolver keeps up | Active messages on the Resolver topic; deliveries from it | Backlog below 1000 messages, never silent for 15 minutes with a backlog | `resolver-backlog`, `resolver-silent` |
| Dead-letter count | `DeadletteredMessages` per Service Bus entity | 0 outside an incident; every dead-lettered message is resubmitted or skipped within one business day | `servicebus-deadlettered` |
| End-to-end latency | `nimbus.message.e2e_latency` (broker enqueue to handler completion) | 95th percentile of one-minute means below 5 s | `resolver-backlog`; endpoints' own alert rules |

**Percentiles.** The Azure Monitor OpenTelemetry exporter sends each histogram as a
per-interval sum, count, minimum and maximum, without buckets. A true p95 is therefore not
available from `customMetrics`; the workbook and these objectives use the 95th percentile of
one-minute means, which smooths out single slow messages. Use the maximum next to it to see
outliers.

**`/ready` is not the health check path.** App Service takes an instance that fails its health
check out of rotation. `/ready` also checks Service Bus and the store, so an outage of either
would fail it on every instance at once and leave nothing serving; the health check therefore
uses `/alive`. Probe `/ready` from your own availability test (for example an Application
Insights standard test) to measure dependency-inclusive availability.

## Platform alert rules

`nb infra apply` and `nb setup` create these rules when `--monitor-alerts on`, which is the
default unless the [environment setting](deployment.md#environment-setting) is `dev` or
`development`. They are named
`nimbus-{solutionId}-{environment}-<rule>`. They notify the action group given with
`--monitor-action-group`, or a simple group that mails `--monitor-alert-email`; with neither
they fire in the Azure portal only. Override a threshold with
`--monitor-alert-threshold <name>=<value>` (repeatable), or the `monitorAlertThresholds`
parameter, on every run: the rules belong to the template.

| Rule | Signal | Threshold name | Default | Severity |
|---|---|---|---|---|
| `servicebus-deadlettered` | `DeadletteredMessages` per entity, maximum over 15 min | `deadLetteredMessages` | > 0 | 2 |
| `resolver-backlog` | `ActiveMessages` on the Resolver topic, average over 15 min | `resolverBacklog` | > 1000 | 2 |
| `resolver-silent` | Resolver topic has active messages **and** delivered none for the whole window | `resolverSilentMinutes` | 15 (5, 15, 30 or 60) | 1 |
| `servicebus-server-errors` | `ServerErrors` in 5 min | `serviceBusServerErrors` | > 10 | 2 |
| `servicebus-throttled` | `ThrottledRequests` in 5 min | `serviceBusThrottledRequests` | > 10 | 3 |
| `cosmos-throttled` | `TotalRequests` with `StatusCode` 429 in 15 min | `cosmosThrottledRequests` | > 100 | 2 |
| `cosmos-ru` | `NormalizedRUConsumption`, average over 15 min | `cosmosNormalizedRuPercent` | > 90% | 2 |
| `sql-dtu` | `dtu_consumption_percent`, average over 15 min | `sqlDtuPercent` | > 80% | 2 |
| `sql-storage` | `storage_percent`, maximum over 15 min | `sqlStoragePercent` | > 85% | 1 |
| `storage-availability` | Resolver storage `Availability`, average over 15 min | `storageAvailabilityPercent` | < 99% | 1 |
| `webapp-5xx` | `Http5xx` in 5 min | `webAppHttp5xx` | > 10 | 2 |
| `webapp-health` | `HealthCheckStatus` (healthy instances on `/alive`), average over 15 min | `webAppHealthCheckPercent` | < 100% | 1 |
| `outbox-parked` | `nimbus.outbox.parked`, sum over 15 min, per endpoint | `outboxParked` | > 0 | 2 |
| `store-failures` | `nimbus.store.operation.failed`, sum over 15 min | `storeOperationFailed` | > 10 | 2 |
| `publish-failures` | `nimbus.message.publish.failed`, sum over 15 min, per endpoint | `publishFailed` | > 10 | 2 |
| `resolver-store-retries` | `nimbus.resolver.store_retry`, sum over 15 min, per endpoint | `resolverStoreRetry` | > 100 | 3 |
| `circuit-breaker-opened` | `nimbus.circuit_breaker.transitions_total` to `Open`, per endpoint | `circuitBreakerOpened` | > 0 | 2 |

The Cosmos DB rules exist only on the Cosmos provider and the SQL rules only on a provisioned
SQL server. The last five are log alerts on the NimBus OpenTelemetry metrics in the Application
Insights component's `customMetrics`. They see the Resolver, the WebApp and any endpoint that
exports to the same component; an endpoint that sends its telemetry elsewhere needs its own
copy of the rule.

**Why "Resolver silent" watches Service Bus.** The Resolver has no HTTP endpoint to probe. The
rule fires when the Resolver topic holds messages but delivered none for the whole window,
which covers a stopped, crashed, unscaled or locked-out Resolver without depending on its own
telemetry. A Resolver that receives but cannot write shows up in `resolver-store-retries`,
`store-failures` and the dead-letter rule instead. Microsoft documents Service Bus metrics per queue
and topic (the `EntityName` dimension), not per subscription, so the rule watches the Resolver
topic, whose only subscription is the Resolver's.

**During a deployment.** `nb deploy apps` stops the Elastic Premium Resolver for its zip deploy,
typically one to three minutes, so `resolver-backlog` can fire then. A Flex Consumption Resolver
is not stopped.

## Workbook

Every deployment also gets a shared workbook, **NimBus overview ({solutionId}-{environment})**,
on the Application Insights component (Azure portal → the component → Workbooks). It shows
throughput and failure rate, processing and end-to-end latency, queue wait per destination,
backlog and dead-lettered messages per entity, outbox and deferred counters, Resolver outcome
writes and write duration, store failures, and Cosmos DB RU or SQL DTU consumption. The source
is [`deploy/workbooks/nimbus-overview.workbook.json`](../deploy/workbooks/nimbus-overview.workbook.json).

## Related

- [Deployment › Azure Monitor](deployment.md#azure-monitor): the workspace, the diagnostic
  settings and the options.
- [Throughput tuning](throughput-tuning.md): what to change when the Resolver falls behind.
- [Notifications](notifications.md): alert rules for endpoint owners.
