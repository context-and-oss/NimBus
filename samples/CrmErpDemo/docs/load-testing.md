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
| dataplatform-adapter (`host.json`) | 1 | 30 s | about 0.025 msg/s: its handler waits 10 s on every message, on purpose |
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
| `--connections` | 64 | most requests in flight to crm-api at once, one connection each |
| `--lag-tolerance` | `50ms` | how late a request may be issued and still count as on time |
| `--sample-interval` | `5s` | time between samples |
| `--drain-timeout` | `15m` | how long to wait for every queue to empty after sending |
| `--output` | `loadtest-results` | where runs are written |
| `--run-id` | the UTC time and four random hex digits | 1 to 32 lowercase letters or digits, and not `outbox` |

The first Ctrl+C stops sending, and the run still drains and reports. A second Ctrl+C aborts.

## How a run works

1. **Preflight.** The tool reads the nimbus-ops Monitor feed and refuses an environment named
   `prod`, `production`, `prd` or `live`. It refuses a target whose load-test routes answer 404.
   It reads the broker and the outbox once, and the report notes anything already waiting.
2. **Send, open loop.** Requests are issued at their scheduled times whether or not earlier ones
   have finished, so an overloaded target shows up as growing backlog and latency, not as a lower
   send rate. At most `--connections` requests are in flight at once. A request issued while all of
   them are busy waits for a free connection, and it is **sent** only when it gets one. A request
   sent more than the lag tolerance after its due time counts as **send lag**, whether the scheduler
   or the wait for a connection made it late. A run with 1% send lag or more is marked **invalid**,
   because the scheduled rate was not offered. The report says which of the two caused it: if it
   was the wait for a connection, crm-api's response time set the rate, and a higher
   `--connections` keeps the load coming. A request that gets no connection within 30 seconds is
   given up and counts as failed.
3. **Sample every 5 s.** Each sample holds the active and dead-letter count of every subscription
   of every topic, including the `Resolver` topic, whose backlog is the Resolver's lag, and the
   scheduled count of every topic. Service Bus counts scheduled messages (retries waiting to be
   enqueued) per topic, not per subscription. The sample also holds erp-api's pending and parked
   outbox rows (the one queue the broker cannot show) and the Monitor feed's Failed, Deferred,
   Pending, dead-lettered and blocked-session counts per endpoint.
4. **Drain.** The run waits for every subscription, every topic's scheduled messages and the
   outbox's pending rows to be empty in two samples in a row, or for the drain timeout. Parked
   outbox rows never drain by themselves, so the run does not wait for them; a correctness check
   fails the run for them instead.
5. **Read back.** crm-api reports the run's accounts (named `lt-{runId}-{n}`): how many it created
   and linked, `UpdatedAt - CreatedAt` for each, which is the round trip on crm-api's own clock, and
   the ERP customer each account is linked to. erp-api reports the run's ERP customers and the CRM
   account each one names. The tool matches the two lists account by account. The Monitor feed
   gives an estimate of messages published and handled per transaction.

### The ramp's stop rule

Each step lasts 3 minutes, and the first minute is warm-up. A step is **sustained** when, over the
last 2 minutes:

- no subscription's backlog and not the outbox grew by more than 5 seconds' worth of the injected
  rate (at 8/s, 40 messages);
- fewer than 0.1% of the requests due in those 2 minutes failed; and
- send lag of those requests stayed under 1%.

The first step that is not sustained ends the ramp. The report names the last sustained rate, the
series that grew most, and how long the backlog took to drain.

A step is judged only on evidence:

- **Every request has an outcome first.** When a step ends, the tool waits for the responses still
  outstanding before it judges the step and starts the next one. A request answers, fails or times
  out within a minute, so no step is called sustained while requests that may still fail are in
  flight.
- **The queues must have been observed.** The broker and the outbox must each have been read in at
  least 80% of the window's samples. If not, and nothing that was seen failed a rule, the step is
  **not judged**. A ramp stops there and reports that it stopped without a verdict; the target did
  not fail the step. The run then fails the check "every step could be judged".

Two details of the implementation:

- **Growth is a trend.** It is the least-squares slope of the series over the judged window, times
  the window's length, so a burst caught in one sample decides nothing.
- **The limit is at least one message.** Backlogs are whole messages. Below 0.2/s, 5 seconds'
  worth is less than one message, and a single message being handled at the end of the window
  would fail the step. A step judged against this minimum is marked `one-message minimum limit` in
  the report.

The minimum makes the rule looser at low rates. It lets a consumer fall behind by one message per
judged window. Over the default 2 minutes that is 0.008 messages per second, which is 17% of a
0.05/s step, where 5 seconds' worth would allow about 4%. A longer judged window tightens it
again: `24 / rate` seconds after the warm-up give the same 4%, which is 8 minutes at 0.05/s. A ramp
at these rates, such as the `shipped` baseline, should therefore use longer steps, for example
`--step-duration 10m --warmup 2m`. The report's notes say when a run used the minimum.

## Reading a report

`summary.md` has these sections:

- **Header.** Scenario, profile, preset, broker (`emulator`, or the Service Bus tier), message
  store, git commit, host CPU count and the tool's CPU time. Locally the tool, the SQL container
  and a dozen services share one machine, so compare local numbers with each other, not with Azure.
- **Result.** Valid or invalid, requests sent and accepted, the achieved rate, the last sustained
  rate (ramp), drain time, and an estimate of NimBus messages published and handled per
  transaction. The estimate divides the Monitor feed's per-minute totals, from the minute the run
  started in to the minute it ended in, by the accepted requests. The feed does not attribute
  messages to a run, so the figure includes any other traffic in those minutes; the switch turns
  the recurring partner leads off for that reason. It is missing when the run is longer than the
  feed's hour.
- **Latency.** p50, p95, p99 and max, computed exactly from every sample, for the round trip and
  for crm-api's response to the POST.
- **Steps.** Per step: rate, requests, send lag, achieved rate, round-trip p95 and the verdict.
- **Queues.** Every subscription that held a message: peak backlog, backlog when sending stopped,
  and the **observed drain rate**, which is how fast the backlog fell from its largest value after
  that. See
  [what the runs can say about a ceiling](#what-the-runs-can-say-about-a-ceiling).
- **Correctness.** The checks below.
- **Unresolved at the end.** Endpoints with Failed, Deferred, Pending or dead-lettered messages,
  from the Monitor feed.
- **Settings.** The receiver and outbox settings the target reported.

`samples.csv` holds the 5-second series, ready for a spreadsheet. Each row starts with the run's
counters and totals (`outbox_pending`, `outbox_parked`, `total_active`, `total_scheduled`). Then
come a column pair (active, dead-letter) per subscription, a scheduled column per topic, and the
Monitor feed's five counts per endpoint. A cell is empty when that read gave no answer for the
sample. The latency meters NimBus already emits (`nimbus.message.queue_wait`,
`process.duration`, `e2e_latency`, `nimbus.resolver.write.duration`,
`nimbus.store.operation.duration`, `nimbus.outbox.dispatch.duration`) are in the Aspire dashboard
for the same period.

### What the runs can say about a ceiling

The observed drain rate is net: messages handled less messages that still arrived. It equals the
subscription's ceiling only when nothing upstream fed it during the drain. Where upstream was still
delivering, it is a lower bound. The rate is measured from the largest backlog sampled after
sending stopped, because a subscription that another consumer feeds is still empty when a burst
ends and fills afterwards. A dash means that backlog was under 10 messages, which is too few to
measure.

A ramp stops at the first step that is not sustained, so it tests one ceiling: that of the consumer
named in **stopped by**. That ceiling lies between the last sustained rate and the failed rate,
each times the messages that consumer receives per transaction. The faster consumers usually have
too little backlog at that point for a drain rate.

To observe the others:

- run a `burst`, which gives a drain rate for every subscription it leaves 10 or more messages
  on (a consumer behind a slower one may never see that many); or
- raise the slowest host with an override (for example `LoadTest__DataPlatformAdapter__*` on the
  `shipped` preset) and ramp again, so the next consumer becomes the limit.

### Correctness checks

Load that loses or duplicates messages is not capacity, so every report carries these checks:

| Check | Passes when |
|---|---|
| crm-api accepted requests | at least one request was accepted. In `smoke` the check is "crm-api accepted every request" and one refusal fails it. Without it, a target that refused everything would pass, because nothing created means nothing lost |
| drained | every subscription and the outbox emptied before the drain timeout |
| every accepted request created an account | crm-api created as many accounts as it accepted requests |
| created = linked | every account came back linked to an ERP customer |
| exactly one ERP customer per CRM account, and the link names it | matched by id: every CRM account has one ERP customer that names it, the account's link is that customer, and no ERP customer of the run names another account or none |
| no parked outbox rows | the outbox dispatcher gave up on no row during the run |
| no dead-lettered messages | no subscription's dead-letter count rose, and the Monitor feed recorded none |
| no Failed messages | the Monitor feed recorded no new Failed message |
| every step could be judged | the broker and the outbox were observed for long enough in every step |

The dead-letter and Failed checks compare a read at the start with a read at the end. A count that
could not be read is not treated as zero. If the broker cannot be read at the end, or the Monitor
feed answers only with a stale value (its own read of the message store failed), the check fails
and says why. The tool also refuses to start while the Monitor feed is stale.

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
