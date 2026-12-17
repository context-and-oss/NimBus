# Load testing the CRM + ERP demo

`CrmErpDemo.LoadTest` puts the demo under load and reports what it sustained, how long a
transaction took, which queue grew first, and whether anything was lost, duplicated or
dead-lettered on the way. It is a .NET console tool rather than k6, which cannot publish or
receive NimBus messages, or NBomber, whose licence restricts commercial use, and it is not an
Aspire resource, so it works the same against a local stack and an Azure deployment.
[docs/throughput-tuning.md](../../../docs/throughput-tuning.md) gives starting points for the
settings involved. These runs measure them.

The tool drives one of two **paths**:

| Path | What one transaction is | What the numbers describe |
|---|---|---|
| `roundtrip` (default) | `POST /api/accounts` on crm-api, through the ERP adapter, erp-api and its outbox, and back to the CRM link | a realistic integration: NimBus plus two APIs, two databases, an outbox and an inbox |
| `pipeline` | the tool publishes one `LoadTestMessage` and handles it itself in a subscriber it hosts | NimBus alone: the SDK's publish, the broker, the SDK's receiver and handler pipeline, the response, the Resolver and the message store |

[The pipeline path](#the-pipeline-path) has its own section.

## Quick start

```bash
# 1. Start the demo with the load-test switch (from the repository root; needs Docker for SQL Server).
NIMBUS_LOADTEST=true aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj

# 2. When every resource is green, run the smoke test in a second terminal.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --profile local --scenario smoke

# 3. Find the maximum sustainable rate.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario ramp

# The same two on the pipeline path, which leaves the demo's APIs and databases out.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --path pipeline --scenario smoke
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --path pipeline --scenario ramp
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
- makes the provisioner and nimbus-ops use the **load-test catalog**: the demo catalog plus
  `LoadSourceEndpoint` and `LoadSinkEndpoint`, the two endpoints of the pipeline path. Their topics
  exist, and nimbus-ops lists them, only while the switch is on;
- turns partner-portal's recurring leads off, so the tool's traffic is the only traffic;
- pins the Service Bus emulator to port **17672**, where the tool's `local` profile finds it, and
  raises the emulator's memory budget from 512 MiB to 2 GiB for backlogs;
- refuses to start with `E2E:Enabled`, which changes receiver settings itself.

On `aspire deploy` the switch makes a load-test deployment in Azure. That is a deployment of its
own, never the demo's: see [Load testing on Azure](#load-testing-on-azure).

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

| Scenario | Path | Shape | Options |
|---|---|---|---|
| `smoke` (default) | both | 1/s for 1 minute | none |
| `steady` | both | a fixed rate | `--rate` (required), `--duration` (default `10m`) |
| `ramp` | both | rising steps until one is not sustained | `--rates` (default `1,2,4,6,8,12,16,24,32,48,64`), `--step-duration` (default `3m`), `--warmup` (default `1m`) |
| `burst` | both | N transactions as fast as possible | `--count` (default 500) |
| `soak` | both | a moderate rate for hours | `--rate` (default 5), `--duration` (default `2h`) |
| `hot-session` | both | a fixed rate over a few sessions | `--rate` (default 20), `--duration` (default `3m`), `--sessions` (default 4) |
| `slow-consumer` | both | a fixed rate into a handler that waits | `--rate` (default 5), `--duration` (default `3m`), `--handler-ms` (default 2000) |
| `payload` | pipeline | one step per message size, all at one rate | `--payload-sizes` in KiB (default `1,16,64,200`), `--rate` (default 10), `--duration` per size (default `2m`) |
| `failure-storm` | roundtrip | a fixed rate in three equal parts, with ERP error mode on in the middle one | `--rate` (default 2), `--duration` in total (default `6m`), `--failure-rate` (default 1), `--failure-reason` |
| `data-volume` | pipeline | for each volume: fill to it, then measure | `--volumes` (required), `--fill-rate` (default 50), `--rate` (default 10), `--duration` per measured step (default `2m`) |

What the stress scenarios do:

- **`soak`** is `steady` with a long default. Its report's
  [latency over the run](#reading-a-report) shows drift. Watch the hosts' memory in the Aspire
  dashboard; the tool does not read it.
- **`hot-session`** puts many messages on few sessions, which NimBus must handle in order.
  On the pipeline path the messages rotate over `--sessions` session keys, and the sink checks that
  each session arrived in order. On the round trip the run creates `--sessions` accounts, waits
  until they are linked, and then updates them in turn (`PUT /api/accounts/{id}`); an account is
  one session, and afterwards each ERP customer must carry the name of its account's last update.
  One session's messages are sent one after another, so a session takes at most one message per
  publish (or request) time. A rate above that shows up as send lag, and the run is invalid. A
  message that has waited 30 seconds behind the earlier ones of its session is given up and counts
  as failed, like a request that got no connection. The round trip reports no
  latency here: crm-api measures it to an account's last change, and every update is one.
- **`slow-consumer`** makes a handler slow. On the pipeline path the sink's handler waits
  `--handler-ms` on every message. On the round trip the tool turns on erp-api's processing delay
  (`PUT /api/admin/processing-delay`, the switch behind erp-web's toggle; 100 ms at least) for the
  run and turns it off afterwards.
- **`payload`** pads the message to each size in turn. The largest is 200 KiB, under the 256 KiB a
  message may have on the emulator and on Service Bus Standard. Every size is run, whatever the
  one before it did.
- **`failure-storm`** turns on erp-api's error mode (`PUT /api/admin/error-mode`) for the middle
  third of the run, so the ERP adapter fails that share of the messages it handles then. The
  report shows the three parts side by side and the largest Failed, Deferred and blocked-session
  counts the Monitor feed saw. A failed account stays unlinked until someone resubmits its message
  in nimbus-ops; the run's checks expect that, and fail only when an unlinked account is not a
  Failed message. The switch is turned off again when the run ends, also when it is aborted.
- **`data-volume`** grows the message store and measures against its size. For each volume it
  publishes at `--fill-rate` until the run has published that many messages, waits for the queues
  to empty, and then runs a measured step at `--rate`. The report shows, per measured step, the
  latency, whether the step was sustained (the Resolver's backlog is what grows when the store
  slows it down) and how long the Monitor feed took to answer. A fill that ends with fewer
  publishes accepted than its volume stops the run: the step after it would be measured below the
  volume it is labelled with. The volumes count the messages this
  run published; start from an empty store to make them the store's size. Filling takes
  `volume / fill rate` seconds, so 1,000,000 messages at 50/s is five and a half hours.

Options every scenario takes:

| Option | Default | Meaning |
|---|---|---|
| `--profile` | `local` | the target: `local` or `azure` |
| `--path` | `roundtrip` | the load path: `roundtrip` or `pipeline` |
| `--countries` | the seven the hubs claim (DK, SE, NO, FI, DE, AT, CH) | round trip: the account countries, rotated. Add another to send accounts to the unrouted hub, which dead-letters them |
| `--connections` | 64 | most requests in flight to crm-api at once, one connection each; on the pipeline path, most publishes in flight |
| `--lag-tolerance` | `50ms` | how late a request may be issued and still count as on time |
| `--sample-interval` | `5s` | time between samples |
| `--drain-timeout` | `15m` | how long to wait for every queue to empty after sending |
| `--output` | `loadtest-results` | where runs are written |
| `--run-id` | the UTC time and four random hex digits | 1 to 32 lowercase letters or digits, and not `outbox` |

The first Ctrl+C stops sending, and the run still drains and reports. A second Ctrl+C aborts.

## The pipeline path

`--path pipeline` measures NimBus without the demo's APIs and databases. The tool publishes
`LoadTestMessage` on `LoadSourceEndpoint` with the SDK's publisher, single `Publish` calls as an
adapter makes them. The topology forwards the message to `LoadSinkEndpoint`, where the tool hosts
a subscriber and a receiver, registered with `AddNimBusSubscriber` and `AddNimBusReceiver` as an
adapter registers them. The sink's handler does nothing, or waits `--handler-ms`. The sink's
response goes to the Resolver, which records it in the message store, as for any endpoint.

| Option | Default | Meaning |
|---|---|---|
| `--sessions` | 0 | session keys the messages rotate over. 0 gives every message a session of its own, which is what the demo's adapters do (one session per account) |
| `--payload-bytes` | 0 | the size each message is padded to; 0 for no padding, 204800 at most |
| `--handler-ms` | 0 | how long the sink's handler waits before it returns |
| `--sink-sessions` | 64 | the sink receiver's `MaxConcurrentSessions` |
| `--sink-prefetch` | 0 | the sink receiver's `PrefetchCount` |
| `--sink-idle-ms` | 1000 | the sink receiver's `SessionIdleTimeout` |

The sink's defaults are the `tuned` preset's receiver settings. The preset and the `LoadTest:*`
overrides still apply to the Resolver, which every pipeline message passes: two Resolver messages
per message, the request's copy and the sink's response.

What differs from the round trip:

- **Latency is end to end on one clock.** The sink's handler records the time since the publish.
  Publisher and sink run in the tool's process, so there is no clock skew. The Resolver is not
  part of this latency; its lag is the `Resolver/Resolver` backlog.
- **The tool does part of the work being measured.** The sink runs inside the tool, so a busy tool
  slows the run. The report's header gives the tool's CPU time next to the host's CPU count.
- **Which consumer limits a run.** A ramp stops at the first backlog that grows, and that may be
  the Resolver's, not the sink's. A `burst` gives each its own drain rate: the sink's is its
  ceiling, since nothing feeds it after the publishes; the Resolver's is a lower bound while the
  sink still feeds it.
- **No accounts and no outbox.** The checks are the pipeline's own; see
  [correctness checks](#correctness-checks). erp-api's outbox is still sampled, because the stop
  rule needs every series it knows observed, and stays at zero.
- **The demo must still run.** The tool reads the preset from crm-api's load-test route, and the
  Resolver, nimbus-ops and the broker are the demo's.

```bash
# The sink's ceiling at profile B of the tuning guide: 32 sessions, a 200 ms handler.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --path pipeline \
  --scenario burst --count 3000 --handler-ms 200 --sink-sessions 32
```

## How a run works

1. **Preflight.** The tool reads the nimbus-ops Monitor feed and refuses an environment named
   `prod`, `production`, `prd` or `live`. It refuses a target whose load-test routes answer 404.
   It reads the broker and the outbox once, and the report notes anything already waiting.
   On the pipeline path it also checks that the broker has the `LoadSinkEndpoint` topic, and
   starts the sink.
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
   fails the run for them instead. Only samples taken after the last request was answered count:
   an earlier one can show empty queues because a request has not arrived yet. On the pipeline
   path the sink must also have handled, at each of the two samples, every message accepted: a
   message being handled is on no queue. `data-volume` and `hot-session` on the round trip drain
   like this between their steps too. If the queues do not empty in time there, the run stops and
   fails the check "the run did everything it planned".
5. **Read back.** crm-api reports the run's accounts (named `lt-{runId}-{n}`): how many it created
   and linked, `UpdatedAt - CreatedAt` for each, which is the round trip on crm-api's own clock, and
   the ERP customer each account is linked to. erp-api reports the run's ERP customers and the CRM
   account each one names. The tool matches the two lists account by account. The Monitor feed
   gives an estimate of messages published and handled per transaction. On the pipeline path there
   is nothing to read back from the APIs: the sink has counted what it handled, in which order,
   and how long each message took.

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
  rate (ramp), whether the rate was sustained (a run of one step, which has no steps table), drain
  time, and an estimate of NimBus messages published and handled per transaction. The estimate divides the Monitor feed's per-minute totals, from the minute the run
  started in to the minute it ended in, by the accepted requests. The feed does not attribute
  messages to a run, so the figure includes any other traffic in those minutes; the switch turns
  the recurring partner leads off for that reason. It is missing when the run is longer than the
  feed's hour.
- **Latency.** p50, p95, p99 and max, computed exactly from every sample, for the transaction
  (the round trip, or on the pipeline path publish to handled) and for the target taking it in
  (crm-api's response, or the publish call). A run that sent for two minutes or more also shows
  the transaction latency **over the run**, in ten equal parts of the sending time by when each
  transaction was due; waits between steps are left out. A value that keeps rising from part to
  part is drift; the overall percentiles hide it.
- **Steps.** Per step: what it was for when the steps differ (`storm`, `64 KiB`, `fill to 100000`),
  rate, requests, send lag, achieved rate, latency p50 and p95, the largest total backlog sampled,
  and the verdict. `data-volume` adds how long the Monitor feed took to answer during the step.
  Every rate step gets a verdict; only a ramp stops at one that is not sustained.
- **Queues.** Every subscription that held a message: peak backlog, backlog when sending stopped,
  and the **observed drain rate**, which is how fast the backlog fell from its largest value after
  that. See
  [what the runs can say about a ceiling](#what-the-runs-can-say-about-a-ceiling).
- **Correctness.** The checks below.
- **Peak unresolved during the run.** Per endpoint, the largest Failed, Deferred, Pending,
  dead-lettered and blocked-session counts any sample saw, from the Monitor feed. Pending is
  usually the Resolver's lag: a message the endpoint has taken and the Resolver has not yet
  recorded as done.
- **Unresolved at the end.** Endpoints with Failed, Deferred, Pending or dead-lettered messages,
  from the Monitor feed.
- **Settings.** The receiver and outbox settings the target reported.

`samples.csv` holds the 5-second series, ready for a spreadsheet. Each row starts with the run's
counters and totals (`outbox_pending`, `outbox_parked`, `total_active`, `total_scheduled`). Then
come a column pair (active, dead-letter) per subscription, a scheduled column per topic, and the
Monitor feed's five counts per endpoint, the time the Monitor feed took to answer
(`monitor_read_ms`) and, on the pipeline path, the messages the sink has handled (`sink_handled`).
The `phase` column is `send`, `drain`, or `settle` while `data-volume` waits between two steps. A
cell is empty when that read gave no answer for the sample. The latency meters NimBus already emits (`nimbus.message.queue_wait`,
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

Some runs replace or add checks:

| Run | Check | Passes when |
|---|---|---|
| pipeline | the broker accepted publishes | at least one publish was accepted; in `smoke`, every one |
| pipeline | every published message was handled | the sink handled every message whose publish the broker accepted, compared number by number: equal counts would hide one accepted message lost behind one delivered after its publish timed out. It replaces the account checks and the outbox check |
| pipeline | no message was handled twice | the sink saw no message a second time. NimBus delivers at least once, so a repeat is not a loss; with a slow handler it usually means a message lock expired |
| pipeline | every session was handled in order | no message was handled after a later message of its session |
| `hot-session`, round trip | every ERP customer ended at the last version published for it | each account's ERP customer carries the name of the last update crm-api accepted for it |
| `failure-storm` | every account is linked, or failed before it reached ERP | each unlinked account has no ERP customer. It replaces "created = linked" |
| `failure-storm` | every failed account is a Failed message | the Monitor feed recorded as many new Failed messages as there are such accounts. It replaces "no Failed messages" |
| any, shown only when it fails | the run did everything it planned | no step was skipped because the queues did not empty before it, no fill ended short of its volume, the hot accounts were all created and linked before their updates, and every switch the run turned on in erp-api was turned off again |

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

## Load testing on Azure

`aspire deploy` with the switch on publishes a **load-test deployment**: the demo in Azure
Container Apps as the [README](../README.md#deploy-to-azure) describes it, plus the load-test
routes, the preset, the load-test catalog and the parameters below.

> **Deploy it to a resource group of its own, and delete that group when the runs are done.**
> Never turn the switch on for a demo deployment somebody uses. It changes the catalog and the
> receiver settings, a run fills the databases and the message store, and `reset` deletes every
> business row. A load-test deployment also costs more than the demo: about $2 an hour with S3
> databases, for as long as it exists.

### Deploy parameters

Each is an environment variable on the `aspire deploy` process (`LoadTest__Sql__Sku=S3`) and is
read only with the switch on. With none set, the deployment has the demo's shape. A local run
checks the values and applies none of them.

| Parameter | Default | What it sets |
|---|---|---|
| `LoadTest:Sql:Sku` | `Basic` | the service objective of the `crm` and `erp` databases: `Basic`, `S0` to `S12`, `P1` to `P15` |
| `LoadTest:Sql:NimbusSku` | the value above | the `nimbus` database's, where the Resolver writes the message store |
| `LoadTest:<App>:Replicas` | 1; the Functions apps scale by themselves | replicas, as a number (`2`) or a range (`1-4`), for `CrmAdapter`, `Hubs`, `ErpAdapter`, `DataPlatformAdapter` and `Resolver` |
| `LoadTest:<App>:Cpu` | 0.5 | vCPUs per replica, 0.25 to 4 in steps of 0.25, for the five apps above and `CrmApi`, `ErpApi` and `NimbusOps`. Memory follows at 2 GiB per vCPU |
| `LoadTest:Apps:Cpu` | 0.5 | the same for every app; a `LoadTest:<App>:Cpu` overrides it |
| `LoadTest:Telemetry:DailyCapGb` | 5 | the daily ingestion cap of the telemetry workspace. Past it, telemetry is dropped until the next day; no message is lost and no report depends on it |

The Service Bus namespace has no parameter: it is the demo's, on the Standard tier.

Three things about the demo's shape matter for a run:

- **The databases are Basic: 5 DTU and 2 GB each.** Every message costs the Resolver writes to
  `nimbus`, so on Basic a run measures the database tier. Use `S3` or larger to measure anything
  else, and keep one run on Basic to see what the demo sustains as shipped.
- **The Functions apps scale by themselves.** resolver, erp-adapter and dataplatform-adapter are
  deployed with at least one replica and no ceiling of their own, so Container Apps scales them up
  to 10. A run then measures a moving target. Pin them with `LoadTest:<App>:Replicas`.
- **crm-api, erp-api and nimbus-ops run exactly one replica.** They keep state in memory, so they
  take a `Cpu` and refuse a `Replicas`.

The reports show what was deployed: the `Settings` section of every `summary.md` lists the
database objectives and each app's replicas and size.

### Deploy

Everything in the README's [prerequisites](../README.md#prerequisites-1) applies. The command adds
the switch, the parameters, a resource group of its own and an environment name of its own (`-e`).
Aspire keeps its deployment state per AppHost and environment name, so the name keeps this
deployment's state apart from a demo deployed from the same machine.

```bash
NIMBUS_LOADTEST=true LoadTest__Sql__Sku=S3 LoadTest__Resolver__Replicas=2 \
Azure__SubscriptionId=<subscription-id> Azure__Location=swedencentral Azure__ResourceGroup=rg-crmerp-loadtest \
Parameters__ops_admin_email=admin@example.com Parameters__ops_admin_password='<a strong password>' \
Parameters__demo_service_key='<at least 32 letters and digits>' \
aspire deploy -e loadtest --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
```

The same settings can go after `--` as arguments (`-- --NIMBUS_LOADTEST=true --LoadTest:Sql:Sku=S3`),
which reads the same in every shell. If your account can see more than one tenant, also set
`Azure__TenantId` (or `--Azure:TenantId=<tenant-id>`).

`demo-service-key` is the key the tool presents to crm-api and erp-api. The demo generates it;
here you choose it, so that you have it for the tool's profile. Leave the enrichment agent's keys
out: the agent then logs 401s and does nothing else.

Before the first deploy, put a budget with an alert on the subscription, filtered to the resource
group. A deployment forgotten with S3 databases costs about $50 a day.

Then start the provisioner job, which creates the topology including the two load-test endpoints:

```bash
az containerapp job start -g rg-crmerp-loadtest -n provisioner
```

To change the preset, an override or a parameter, run the same command again with the new values.
It updates the apps in place; a database changes tier without losing data.

### Point the tool at it

The tool reads the target from user-secrets or environment variables:

```bash
cd samples/CrmErpDemo/CrmErpDemo.LoadTest
dotnet user-secrets set LoadTest:Profiles:azure:CrmApiUrl https://crm-api.<env>.azurecontainerapps.io
dotnet user-secrets set LoadTest:Profiles:azure:ErpApiUrl https://erp-api.<env>.azurecontainerapps.io
dotnet user-secrets set LoadTest:Profiles:azure:NimbusOpsUrl https://nimbus-ops.<env>.azurecontainerapps.io
dotnet user-secrets set LoadTest:Profiles:azure:ServiceBusNamespace <namespace>.servicebus.windows.net
dotnet user-secrets set LoadTest:Profiles:azure:ServiceKey <the demo-service-key you chose>
dotnet user-secrets set LoadTest:Profiles:azure:DashboardToken <a nimbus-ops dashboard token>
```

- The URLs: `az containerapp list -g <group> --query "[?properties.configuration.ingress.external].properties.configuration.ingress.fqdn" -o tsv`.
- The namespace: `az servicebus namespace list -g <group> --query "[0].serviceBusEndpoint" -o tsv`, without the scheme and port.
- The dashboard token: sign in to nimbus-ops as the bootstrap admin and issue one in
  **Settings → Dashboard tokens**. The tool reads the Monitor feed with it.
- The identity: the namespace has no keys. The tool signs in with `DefaultAzureCredential`, so
  the account from `az login`, or the managed identity of the VM it runs on, needs **Azure
  Service Bus Data Owner** on the namespace. It reads the queues' counts with it and, on the
  pipeline path, publishes and receives.

  ```bash
  az role assignment create --role "Azure Service Bus Data Owner" --assignee <principal id> \
    --scope $(az servicebus namespace list -g <group> --query "[0].id" -o tsv)
  ```

Where the tool runs matters for one number. On the pipeline path the latency is measured in the
tool, so it includes the network between the tool and the namespace, twice. A machine in the
deployment's region keeps that small; from anywhere else, say where the tool ran next to the
latency. The sustained rates and drain rates do not depend on it.

Outside Azure, a network may block AMQP's port 5671, and a pipeline run then fails to connect.
Set `LoadTest:Profiles:azure:ServiceBusTransport` to `websockets` to use port 443 instead.

```bash
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --profile azure --path pipeline --scenario smoke
```

The tool refuses a target whose Monitor feed reports a production environment name. A load-test
deployment reports `loadtest`.

### What the tool does not read

The database's load is not in the report. Read it for a run's time window, and note it next to the
run:

```bash
az monitor metrics list --resource <database resource id> --metric dtu_consumption_percent \
  --start-time <run start> --end-time <run end> --interval PT1M --aggregation Maximum -o table
```

A run that stops while a database sits at 100% measured the database.

### Tear down

```bash
az group delete -n rg-crmerp-loadtest --yes
az group exists -n rg-crmerp-loadtest
```

Delete the group the same day. Turning the apps off with `scripts/demo-power.ps1 off
-ResourceGroup <group>` stops the Container Apps charge only: the databases bill whether or not
anything runs.

The `local` profile takes the same `LoadTest:Profiles:local:*` keys to override its defaults.
