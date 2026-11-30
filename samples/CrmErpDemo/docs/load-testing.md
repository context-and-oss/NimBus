# Load testing the CRM + ERP demo

`CrmErpDemo.LoadTest` puts the demo under load and reports what it sustained, how long a
transaction took, which queue grew first, and whether anything was lost, duplicated or
dead-lettered on the way. The design and its reasons are in the
[load-test plan](../../../docs/plan/2026-11-30-crmerp-load-test.md).
[docs/throughput-tuning.md](../../../docs/throughput-tuning.md) gives starting points for the
settings involved. These runs measure them.

This version drives the **round trip**: `POST /api/accounts` on crm-api, through the ERP
adapter, erp-api and its outbox, and back to the CRM link. A second, platform-only path
(`pipeline`) and the stress scenarios (`hot-session`, `payload`, `failure-storm`, `slow-consumer`,
`soak`, `data-volume`) come in a later pull request.

## Quick start

```bash
# 1. Start the demo with the load-test switch (from the repository root; needs Docker for SQL Server).
NIMBUS_LOADTEST=true aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj

# 2. When every resource is green, run the smoke test in a second terminal.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --profile local --scenario smoke

# 3. Find the maximum sustainable rate.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario ramp
```

Each run prints a line every 5 seconds and finishes with its summary. It writes
`loadtest-results/{runId}/summary.json`, `summary.md` and `samples.csv` under the directory you
ran it from. The directory is git-ignored.

Run the tool with `-c Release`, so the tool itself is as fast as it can be and does not cause send lag.

## The load-test switch

`NIMBUS_LOADTEST=true` on the AppHost (an environment variable, or `--NIMBUS_LOADTEST=true` after
`--`) prepares the demo for a run. Without it nothing below changes, and the tool refuses to run
because the load-test routes answer 404.

With the switch on, the AppHost:

- maps `GET /api/admin/load-test/*` on crm-api and erp-api (`LoadTest__Enabled=true`);
- applies a **preset** of receiver and outbox settings, and any individual override on top;
- turns partner-portal's recurring leads off, so the tool's traffic is the only traffic;
- pins the Service Bus emulator to port **17672**, where the tool's `local` profile finds it, and
  raises the emulator's memory budget from 512 MiB to 2 GiB for backlogs;
- refuses to start with `E2E:Enabled`, which changes receiver settings itself, and refuses to
  publish. The Azure deployment gets its load-test parameters in a later pull request.

### Presets

`NIMBUS_LOADTEST_PRESET` picks one:

| Preset | What it applies | Use it for |
|---|---|---|
| `shipped` | nothing: every host keeps the settings the demo ships with | a baseline of the demo as it is |
| `tuned` (default) | 64 sessions, 1 s session idle timeout and prefetch 0 on every receiver below, and an outbox batch of 250 (profile B of the tuning guide) | measuring NimBus rather than idle timeouts |

### Overrides

Each override replaces one value of the preset. Later rows win over earlier ones:

| Key (AppHost configuration) | Applies to |
|---|---|
| `LoadTest:Receivers:MaxConcurrentSessions`, `:SessionIdleTimeout`, `:PrefetchCount` | every receiver below |
| `LoadTest:{Host}:MaxConcurrentSessions`, `:SessionIdleTimeout`, `:PrefetchCount` | one host: `CrmAdapter`, `Hubs`, `ErpAdapter`, `DataPlatformAdapter` or `Resolver` |
| `LoadTest:Outbox:BatchSize`, `LoadTest:Outbox:PollingInterval` | erp-api's outbox dispatcher |
| `LoadTest:EmulatorPort` | the emulator's fixed port (default 17672) |

```bash
# tuned, but the Resolver with 128 sessions and every receiver with prefetch 20:
NIMBUS_LOADTEST=true LoadTest__Resolver__MaxConcurrentSessions=128 LoadTest__Receivers__PrefetchCount=20 \
  aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
```

Each host gets the values a different way:

| Host | Settings it reads | Set as |
|---|---|---|
| erp-adapter, dataplatform-adapter, resolver (Functions) | sessions, idle timeout, prefetch | `AzureFunctionsJobHost__extensions__serviceBus__*`, which overrides `host.json` |
| crm-adapter, hub-nordic, hub-dach, hub-unrouted (SDK receivers, `AddNimBusReceiver`) | sessions, idle timeout, prefetch | `Receiver__MaxConcurrentSessions`, `Receiver__SessionIdleTimeout`, `Receiver__PrefetchCount` |
| erp-api | outbox batch size, poll interval | `Outbox__BatchSize`, `Outbox__PollingInterval` |

crm-adapter, the hubs and erp-api fall back to their hard-coded values when a setting is absent. The
report's **Settings** section shows the values that applied, as the target reported them.

### What the shipped settings predict

A session receiver handles at most about
`MaxConcurrentSessions / (handler time + SessionIdleTimeout)` single-message sessions per second
([the formula](../../../docs/throughput-tuning.md#sessionidletimeout)). Every account is its own
session, so at the shipped settings:

| Host | Sessions | Idle timeout | Predicted ceiling |
|---|---|---|---|
| dataplatform-adapter (`host.json`) | 1 | 30 s | about 0.03 msg/s |
| hub-nordic, hub-dach (SDK defaults) | 8 | 30 s | about 0.3 msg/s each |
| crm-adapter (`Program.cs`) | 32 | 5 s | about 6 msg/s |
| erp-adapter (`host.json`) | 32 | 5 s | about 6 msg/s |
| Resolver (`host.json`) | 16 | 1 s | about 16 sessions/s |

These are predictions. A `shipped` ramp has to start below them:
`--rates 0.01,0.02,0.05,0.1,0.25,0.5,1`. Measured values go in
[load-test-results.md](load-test-results.md).

## Scenarios

| Scenario | Shape | Options |
|---|---|---|
| `smoke` (default) | 1/s for 1 minute | none |
| `steady` | a fixed rate | `--rate` (required), `--duration` (default `10m`) |
| `ramp` | rising steps until one is not sustained | `--rates` (default `1,2,4,6,8,12,16,24,32,48,64`), `--step-duration` (default `3m`), `--warmup` (default `1m`) |
| `burst` | N transactions as fast as possible | `--count` (default 500) |

Options every scenario takes:

| Option | Default | Meaning |
|---|---|---|
| `--profile` | `local` | the target: `local` or `azure` |
| `--countries` | the seven the hubs claim (DK, SE, NO, FI, DE, AT, CH) | the account countries, rotated. Add another to send accounts to the unrouted hub, which dead-letters them |
| `--connections` | 64 | most connections to crm-api |
| `--lag-tolerance` | `50ms` | how late a request may be issued and still count as on time |
| `--sample-interval` | `5s` | time between samples |
| `--drain-timeout` | `15m` | how long to wait for every queue to empty after sending |
| `--output` | `loadtest-results` | where runs are written |
| `--run-id` | the UTC time and four random hex digits | 1 to 32 letters or digits |

The first Ctrl+C stops sending, and the run still drains and reports. A second Ctrl+C aborts.

## How a run works

1. **Preflight.** The tool reads the nimbus-ops Monitor feed and refuses an environment named
   `prod`, `production`, `prd` or `live`. It refuses a target whose load-test routes answer 404.
   It reads the broker and the outbox once, and the report notes anything already waiting.
2. **Send, open loop.** Requests go out at their scheduled times whether or not earlier ones have
   finished, so an overloaded target shows up as growing backlog and latency, not as a lower send
   rate. A request issued more than the lag tolerance after its due time counts as **send lag**.
   A run with 1% send lag or more is marked **invalid**, because the tool was the limit.
3. **Sample every 5 s.** Each sample holds the active and dead-letter count of every subscription
   of every topic, including the `Resolver` topic, whose backlog is the Resolver's lag. It also holds
   erp-api's pending outbox rows (the one queue the broker cannot show) and the Monitor feed's
   Failed, Deferred and Pending counts per endpoint.
4. **Drain.** The run waits for every subscription and the outbox to be empty in two samples in a
   row, or for the drain timeout.
5. **Read back.** crm-api reports how many of the run's accounts (named `lt-{runId}-{n}`) it
   created and linked, with `UpdatedAt - CreatedAt` for each: the round trip on crm-api's own clock.
   erp-api reports ERP customers per CRM account. The Monitor feed gives messages published and
   handled per transaction.

### The ramp's stop rule

Each step lasts 3 minutes, and the first minute is warm-up. A step is **sustained** when, over the
last 2 minutes:

- no subscription's backlog and not the outbox grew by more than 5 seconds' worth of the injected
  rate (at 8/s, 40 messages);
- fewer than 0.1% of requests failed; and
- send lag stayed under 1%.

The first step that is not sustained ends the ramp. The report names the last sustained rate, the
series that grew most, and how long the backlog took to drain.

Two details of the implementation:

- **Growth is a trend.** It is the least-squares slope of the series over the judged window, times
  the window's length, so a burst caught in one sample decides nothing.
- **The limit is at least one message.** Below 0.2/s, 5 seconds' worth is less than one message,
  and a single message being handled at the end of the window would fail the step.

## Reading a report

`summary.md` has these sections:

- **Header.** Scenario, profile, preset, broker (`emulator`, or the Service Bus tier), message
  store, git commit, host CPU count and the tool's CPU time. Locally the tool, the SQL container
  and a dozen services share one machine, so compare local numbers with each other, not with Azure.
- **Result.** Valid or invalid, requests sent and accepted, the achieved rate, the last sustained
  rate (ramp), drain time, and NimBus messages published and handled per transaction.
- **Latency.** p50, p95, p99 and max, computed exactly from every sample, for the round trip and
  for crm-api's response to the POST.
- **Steps.** Per step: rate, requests, send lag, achieved rate, round-trip p95 and the verdict.
- **Queues.** Every subscription that held a message: peak backlog, backlog when sending stopped,
  and the **drain rate**, which is how fast that backlog fell afterwards. For a subscription
  nothing feeds any more, the drain rate is its measured ceiling. For one still fed from upstream,
  it is a lower bound. Compare it with the predictions above.
- **Correctness.** The checks below.
- **Unresolved at the end.** Endpoints with Failed, Deferred, Pending or dead-lettered messages,
  from the Monitor feed.
- **Settings.** The receiver and outbox settings the target reported.

`samples.csv` holds the 5-second series, one column pair (active, dead-letter) per subscription,
ready for a spreadsheet. The latency meters NimBus already emits (`nimbus.message.queue_wait`,
`process.duration`, `e2e_latency`, `nimbus.resolver.write.duration`,
`nimbus.store.operation.duration`, `nimbus.outbox.dispatch.duration`) are in the Aspire dashboard
for the same period.

### Correctness checks

Load that loses or duplicates messages is not capacity, so every report carries these checks:

| Check | Passes when |
|---|---|
| drained | every subscription and the outbox emptied before the drain timeout |
| every accepted request created an account | crm-api created as many accounts as it accepted requests |
| created = linked | every account came back linked to an ERP customer |
| exactly one ERP customer per CRM account | no CRM account has two ERP customers, and none is missing |
| no dead-lettered messages | no subscription's dead-letter count rose, and the Monitor feed recorded none |
| no Failed messages | the Monitor feed recorded no new Failed message |

The tool exits with 0 when the run is valid and every check passes, with 2 when it is not, and
with 1 on an error.

### Comparing runs

```bash
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- report <runId>
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- report --compare <runA> <runB>
```

A run is named by its id (under `--output`) or by its directory. Copy baselines worth keeping into
[load-test-results.md](load-test-results.md).

## Resetting

```bash
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- reset --yes
```

This calls the demo's own reset, `DELETE /api/admin/data`, on crm-api and erp-api. Every account,
contact, customer and audit row goes, and the target must have the load-test switch on. The
NimBus message store is not touched. To start it empty locally, stop the AppHost and delete the
SQL Server container's data volume.

## The azure profile

The `azure` profile reads its target from user-secrets or environment variables:

```bash
cd samples/CrmErpDemo/CrmErpDemo.LoadTest
dotnet user-secrets set LoadTest:Profiles:azure:CrmApiUrl https://crm-api.<env>.azurecontainerapps.io
dotnet user-secrets set LoadTest:Profiles:azure:ErpApiUrl https://erp-api.<env>.azurecontainerapps.io
dotnet user-secrets set LoadTest:Profiles:azure:NimbusOpsUrl https://nimbus-ops.<env>.azurecontainerapps.io
dotnet user-secrets set LoadTest:Profiles:azure:ServiceBusNamespace <namespace>.servicebus.windows.net
dotnet user-secrets set LoadTest:Profiles:azure:ServiceKey <the demo-service-key parameter>
dotnet user-secrets set LoadTest:Profiles:azure:DashboardToken <a nimbus-ops dashboard token>
```

It signs in to Service Bus with `DefaultAzureCredential`, and that identity needs Azure Service
Bus Data Owner to read runtime counts. The `local` profile takes the same keys under
`LoadTest:Profiles:local:*` to override its defaults.

Azure runs need the deployment's load-test parameters, which arrive in a later pull request.
Until then the AppHost refuses to publish with the switch on, so Azure targets have no load-test
routes and the tool refuses them.
