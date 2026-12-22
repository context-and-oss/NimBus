# Load-test results

Baselines from [CrmErpDemo.LoadTest](load-testing.md), copied by hand from each run's
`summary.md`. Emulator results describe the emulator on one machine: use them to compare settings
with each other, not as Azure capacity. Azure numbers come from a later pull request.

## Baseline 1: round trip on the emulator, `shipped` and `tuned`

**Status: measured on 2026-12-01 and 2026-12-02.** Smoke, ramp and burst were run at both presets,
and all six runs passed all nine checks. The cells still empty need a run this baseline does not
include; the text under the ceilings table says which.

### How to make the runs

```bash
# shipped: start below the slowest predicted ceiling (dataplatform-adapter, about 0.025 msg/s)
# The hubs inherited the SDK's idle timeout, 30 s at the time and 1 s now, so set it to repeat these runs.
NIMBUS_LOADTEST=true NIMBUS_LOADTEST_PRESET=shipped LoadTest__Hubs__SessionIdleTimeout=00:00:30 \
  aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
# The smoke test's 60 accounts take dataplatform-adapter about 40 minutes to work through.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario smoke \
  --drain-timeout 50m
# Long steps: at these rates the stop rule's one-message minimum needs a long judged window.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario ramp \
  --rates 0.01,0.02,0.05,0.1,0.25,0.5,1 --step-duration 10m --warmup 2m --drain-timeout 60m
# A small burst, for a drain rate on the subscriptions the ramp did not stop at.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario burst \
  --count 40 --drain-timeout 40m

# tuned (stop the AppHost first; the default preset)
NIMBUS_LOADTEST=true aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario smoke
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario ramp
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario burst --count 2000

dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- report --compare <shipped run> <tuned run>
```

The `shipped` ramp's `samples.csv` is kept as
`tests/CrmErpDemo.LoadTest.Tests/RecordedSeries/emulator-shipped-ramp.csv`, and the stop rule is
tested against it.

### Machine

| | |
|---|---|
| Host CPUs | 4 |
| Memory | 16 GB, shared with other work on the machine |
| Code | the pull-request branch as it stood at commit `1f68db08`, before its last rebase onto `master`, plus the fixes described under "What the first runs found" |
| Builds | the demo's hosts as Debug builds (what `aspire run` starts), the tool as a Release build |
| Message store | sqlserver (local container) |
| Broker | NimBus Service Bus emulator |

### Messages per transaction

The smoke run estimates how many NimBus messages one account creation causes, from the Monitor
feed's per-minute totals. It is an estimate, not an exact count: it includes any other traffic in
the run's minutes. Run the smoke test on an otherwise idle demo.

| Preset | Published per transaction | Handled per transaction |
|---|---|---|
| shipped | 4 | 4 |
| tuned | 4 | 4 |

### Ceilings: predicted against observed

The observed value is the subscription's **observed drain rate** in a report: how fast its backlog
fell once sending stopped. Record the run it came from. It tests a prediction only for a
subscription nothing upstream still fed during the drain; for the others it is a lower bound, and
this table should say so. [Load testing](load-testing.md#what-the-runs-can-say-about-a-ceiling)
explains what each kind of run can show.

What these runs can test:

- **The ramp** tests the ceiling of the consumer named in its **stopped by** line, and brackets it
  between the last sustained and the failed rate. With `shipped` that is expected to be
  dataplatform-adapter.
- **The burst** gives a drain rate for every subscription that held 10 messages or more. With
  `shipped`, 40 accounts are enough for dataplatform-adapter and hub-nordic, and too few for
  crm-adapter and erp-adapter, which empty within one or two samples at their predicted rates.
- **The crm-adapter, erp-adapter and Resolver ceilings at shipped settings** need a run of their
  own: the `shipped` preset with dataplatform-adapter and the hubs raised by overrides, so those
  two no longer stop the ramp first. Until that run is made, their rows stay empty.

| Host (subscription) | Predicted, `shipped` | Observed, `shipped` | Predicted, `tuned` | Observed, `tuned` |
|---|---|---|---|---|
| dataplatform-adapter (`DataPlatformEndpoint`) | about 0.025 msg/s | 0.025 msg/s (smoke, 58 waiting; ramp, 15; burst, 40) | about 6 msg/s | 5.72 msg/s (ramp, 143 waiting); 5.65 msg/s (burst, 1356 waiting) |
| hub-nordic (`NordicHubEndpoint`) | about 0.3 msg/s | 0.27 msg/s (smoke, 16 waiting; burst, 16) | at most 64 msg/s | at least 37.86 msg/s (burst, 568 waiting) |
| hub-dach (`DachHubEndpoint`) | about 0.3 msg/s | | at most 64 msg/s | at least 29.8 msg/s (burst, 298 waiting) |
| crm-adapter (`CrmEndpoint`) | about 6 msg/s | | at most 64 msg/s | |
| erp-adapter (`ErpEndpoint`) | about 6 msg/s | at least 4 msg/s (burst, 40 waiting) | at most 64 msg/s | at least 39.6 msg/s (burst, 1584 waiting) |
| Resolver (`Resolver`) | about 16 sessions/s | at least 6.4 msg/s (burst, 32 waiting) | at most 64 sessions/s | at least 44.52 msg/s (burst, 5120 waiting) |

At `shipped` the hubs inherit the SDK's receiver defaults. In these runs that was an idle timeout of
30 s. It is 1 s now, so without the override above `shipped` predicts about 7 msg/s for each hub.
`tuned` sets 64 sessions and 1 s itself, so its columns are not affected.

How to read the observed values:

- **dataplatform-adapter and hub-nordic at `shipped`, and dataplatform-adapter at `tuned`, are
  ceilings.** Nothing upstream still fed the subscription for most of its drain.
- **Every value marked "at least" is a lower bound.** Either the consumer before it was still
  delivering, or the backlog emptied within two 5-second samples. In the `tuned` burst all hosts
  also worked at once on four CPUs, so each rate is what that host reached alongside the others.
- **erp-adapter at `shipped`** comes from the first burst of 40, made on a freshly started demo. In
  the second burst the adapter kept up and never held 10 messages.
- **hub-dach at `shipped`** held 8 messages, too few to measure.
- **crm-adapter** never held more than 6 messages at `tuned` or 32 at `shipped`, because
  erp-adapter and the erp-api outbox before it are slower. Its rows need the run described above,
  with the slower hosts raised.

dataplatform-adapter's handler waits 10 seconds on every message, a delay the demo has on purpose,
so its predictions are `1 / (10 s + 30 s)` and `64 / (10 s + 1 s)`. The other `tuned` predictions
assume a handler time well under the 1 s idle timeout: `64 / (handler + 1 s)` is at most 64 per
second. The ERP adapter makes five HTTP calls per message
and both adapters write to SQL, so `tuned` is expected to stop below these figures, at whatever the
APIs, the databases or the machine allow. With the 10-second delay, dataplatform-adapter was
expected to stop the `tuned` ramp near 6 transactions per second, and it did.

### Ramp results

| Preset | Last sustained rate (transactions/s) | Stopped by | Round trip p50 / p95 / p99 at the last sustained step (ms) | Drain time (s) | Checks |
|---|---|---|---|---|---|
| shipped | 0.02 | `DataPlatformEndpoint/DataPlatformEndpoint` at 0.05/s: it grew by 12 messages over the 8 minutes judged | 487 / 1379 / 1379 (12 accounts) | 575 | all 9 pass |
| tuned | 4 | `DataPlatformEndpoint/DataPlatformEndpoint` at 6/s: it grew by 76 messages over the 2 minutes judged, against a limit of 30 | 4567 / 10320 / 11268 (720 accounts) | 30 | all 9 pass |

At `tuned` the round trip slowed as the rate rose, while every queue stayed short:

| `tuned` ramp step (transactions/s) | Round trip p50 / p95 / p99 (ms) | Verdict |
|---|---|---|
| 1 | 2285 / 3453 / 4199 | sustained |
| 2 | 3491 / 6058 / 8217 | sustained |
| 4 | 4567 / 10320 / 11268 | sustained |
| 6 | 7392 / 12953 / 14509 | failed |

The stop rule judges backlog growth, failures and send lag, not latency, so it passed the first
three steps. The runs do not show where the extra seconds went. The latency meters in the Aspire
dashboard are the place to look.

### Smoke and burst results

| Run | Accepted (transactions/s) | Round trip p50 / p95 / p99 (ms) | Drain time (s) | Peak erp-api outbox | Checks |
|---|---|---|---|---|---|
| `shipped` smoke, 60 at 1/s | 1 | 1337 / 3402 / 6358 | 2325 | 2 | all 9 pass |
| `tuned` smoke, 60 at 1/s | 1 | 1370 / 3371 / 6241 | 10 | 2 | all 9 pass |
| `shipped` burst of 40 | 71 | 2224 / 7192 / 7198 | 1580 | 0 | all 9 pass |
| `tuned` burst of 2000 | 205 | 60783 / 92981 / 109831 | 360 | 1302 | all 9 pass |

The drain time is set by dataplatform-adapter in all four runs. The round trip does not wait for
it: an account is linked once crm-adapter has handled the ERP's reply. In the `tuned` burst the
round trip took a minute at the median because 2000 accounts waited for erp-adapter (1584 messages
at its peak) and then in the erp-api outbox (1302 rows at its peak).

`report --compare` on the two ramps gives the short version: last sustained rate 0.02 against 4
transactions per second, and drain time 575 s against 30 s.

### Where the measurements disagree with the predictions

Nowhere, where a prediction could be tested. The session formula in
[docs/throughput-tuning.md](../../../docs/throughput-tuning.md#sessionidletimeout) gave
dataplatform-adapter's ceiling at both presets (0.025 and 5.8 msg/s predicted, 0.025 and 5.7
observed) and hub-nordic's at `shipped`, once the handler time was counted. An earlier version of
this page left the 10-second handler delay out and predicted 0.03 and 64 msg/s for
dataplatform-adapter.

The other `tuned` hosts reached 30 to 45 msg/s in the burst, under the formula's upper limit of 64.
Those figures are lower bounds, so they do not contradict the limit, and the runs do not show what
held each host there.

### What the first runs found

- **The emulator returned no message counts in list responses.** The Service Bus admin client's
  list calls, which the tool samples with, got zero for every subscription, so the first smoke
  run saw empty queues and reported a drain of 5 seconds while 58 messages waited. The emulator
  now includes the counts in its topic and subscription lists, as Service Bus does. Every number
  on this page was measured after that fix.
- **A burst gave no drain rate for a subscription that another consumer feeds.** The rate was
  measured from the backlog at the moment sending stopped, when dataplatform-adapter's
  subscription was still empty; it filled seconds later. The rate is now measured from the largest
  backlog sampled after sending stopped. The `shipped` burst was run again after that change, and
  the erp-adapter figure from the first burst is the same under either rule.
- **`report` broke long table rows** when its output was piped or redirected, because it printed
  through the console library, which wraps at 80 columns. It now prints plain text.
- **The `shipped` smoke test needs a longer drain wait** than the default 15 minutes, because
  dataplatform-adapter takes 40 seconds per message. The commands above pass one.

## Baseline 2: the pipeline path and the stress scenarios on the emulator, `tuned`

**Status: measured on 2026-12-03 and 2026-12-04.** 24 runs on the `tuned` preset, from the
pull-request branch for the pipeline path; the machine is the one described under Baseline 1. The
first 22 ran one after another against one demo instance, begun with an empty message store, so
the later ones ran against a store the earlier ones had filled. The last two repeated a run each
on a fresh instance. 20 of the 24 passed every check. Three failed at 128 sink sessions, and the
first `hot-session` on the round trip was invalid at its rate; both are described where they belong.

On the pipeline path one transaction is one `LoadTestMessage`: published by the tool, handled by
the sink the tool hosts (64 sessions, 1 s idle timeout, prefetch 0 unless a row says otherwise) and
recorded by the Resolver, which gets two messages for it.

### How to make the runs

```bash
NIMBUS_LOADTEST=true aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
run="dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run"

$run --path pipeline --scenario smoke
$run --path pipeline --scenario ramp
$run --path pipeline --scenario burst --count 5000 --drain-timeout 20m
# The sweep: bursts with the sink's settings and handler time from the tables below, for example
$run --path pipeline --scenario burst --count 3000 --handler-ms 200 --sink-sessions 32 --drain-timeout 20m
$run --path pipeline --scenario payload
$run --path pipeline --scenario slow-consumer --sink-sessions 8
$run --path pipeline --scenario hot-session --drain-timeout 30m
$run --path pipeline --scenario soak --duration 20m
$run --path pipeline --scenario data-volume --volumes 10000,30000 --fill-rate 20 --drain-timeout 30m
$run --scenario slow-consumer
$run --scenario hot-session --rate 2 --drain-timeout 30m
$run --scenario failure-storm
```

### Pipeline: smoke, ramp and burst

| Run | Result | End to end p50 / p95 / p99 (ms) | Drain time (s) | Checks |
|---|---|---|---|---|
| smoke, 60 at 1/s | every message handled | 77 / 112 / 468 | 5 | all 8 pass |
| ramp, default ladder | **16 messages/s sustained**; stopped at 24/s by `Resolver/Resolver`, which grew by 171 messages against a limit of 120 | 66 / 116 / 139 | 5 | all 8 pass |
| burst of 5000 | accepted at about 4900/s | 41867 / 79704 / 82964 | 175 | all 8 pass |

- **The Resolver is the first limit, not the sink.** In the ramp the sink never held more than 3
  messages. The Resolver sustained 32 messages/s (two per pipeline message at 16/s) and fell
  behind at 48.
- **In the burst the Resolver did better: 63 messages/s**, as a lower bound, because the sink was
  still feeding it. A message's two Resolver messages share a session. In a burst both are often
  waiting when the Resolver takes the session; at a steady rate the second arrives after the first
  is done. That would explain the difference, but the runs do not show it.
- **Latency does not rise with the rate** until a queue grows: the median stayed between 48 and 88 ms
  from 1 to 24 messages/s. The burst's latency is queueing time: the last message waited for 4999
  others.

### The sink's ceiling: a sweep against profiles A to C

Each row is a burst. Nothing feeds the sink's subscription once the burst is published, so in a
run that passes its checks the observed drain rate is the sink's ceiling. Every message has a session of its own, so the
prediction is `sessions / (handler time + idle timeout)`. The profiles are those of
[docs/throughput-tuning.md](../../../docs/throughput-tuning.md#workload-profiles).

| Profile | Handler | Sink sessions | Idle timeout | Prefetch | Predicted (msg/s) | Observed (msg/s) | Waiting | Checks |
|---|---|---|---|---|---|---|---|---|
| A | none | 64 | 1 s | 0 | 64 | 58.63 | 4690 | all 8 pass |
| A | none | 64 | 1 s | 200 | 64 | 55.61 | 4727 | all 8 pass |
| A | none | 64 | 5 s | 200 | 12.8 | 12.49 | 1436 | all 8 pass |
| A | none | 128 | 1 s | 0 | 128 | not a capacity: the queue emptied at 111.16, with 76 messages dead-lettered | 4446 | **4 of 8** |
| A | none | 128 | 1 s | 500 | 128 | not a capacity: the queue emptied at 111.95, with 63 dead-lettered | 4478 | **4 of 8** |
| B | 200 ms | 32 | 30 s | 0 | 1.06 | 0.99 | 268 | all 8 pass |
| B | 200 ms | 32 | 1 s | 0 | 26.7 | 23.93 | 2872 | all 8 pass |
| B | 200 ms | 32 | 1 s | 50 | 26.7 | 23.93 | 2872 | all 8 pass |
| B | 200 ms | 16 | 1 s | 0 | 13.3 | 11.97 | 1436 | all 8 pass |
| C | 2 s | 16 | 30 s | 0 | 0.5 | 0.44 | 84 | all 8 pass |
| C | 2 s | 16 | 1 s | 0 | 5.33 | 5.08 | 584 | all 8 pass |
| C | 2 s | 4 | 1 s | 0 | 1.33 | 1.31 | 196 | all 8 pass |

- **The formula holds in the ten runs that passed.** Each observed ceiling is within 13% below
  its prediction, from 0.44 to 59 messages per second. The two runs with 128 sessions are not
  evidence for it: they lost messages, and load that loses messages is not capacity.
- **The idle timeout decides, when every message has its own session.** The profile B
  variant with a 30 s idle timeout handles one message per second on 32 sessions; with 1 s it
  handles 24. The profile A variant with 5 s loses four fifths of the ceiling. Timeouts that long
  suit sessions that carry several messages; these carry one.
- **Prefetch changed nothing here.** A prefetched message belongs to the session being read, and
  these sessions hold one message each.
- **128 sessions exhausted the emulator's connection.** Both runs with 128 sink sessions lost 63
  and 76 of their 5000 messages to the dead-letter queue. The broker refused a new AMQP link with
  "Cannot allocate more handles. The maximum number of handles is 255", and NimBus dead-lettered
  the messages it was about to handle, which the handler never saw. The limit is the emulator's;
  Azure Service Bus reports 4999 in the same error. A third run confirmed the cause (71 messages).
  See "What these runs found" below.

### Stress scenarios on the pipeline

| Scenario | Shape | Result | Checks |
|---|---|---|---|
| `payload` | 10/s for 2 minutes at each size | median 89, 88, 91 and 89 ms at 1, 16, 64 and 200 KiB; every step sustained; the largest backlog was the Resolver's and grew with the size: 60, 64, 110 and 390 messages | all 8 pass |
| `slow-consumer` | 5/s for 3 minutes, 2 s handler, 8 sink sessions | the sink fell behind as predicted: 2.58 msg/s against `8 / (2 + 1)` = 2.67; 436 waiting at the peak; drained in 170 s; no message handled twice | all 8 pass |
| `hot-session` | 20/s for 3 minutes over 4 sessions | the sink kept up, median 15 ms, in order; the Resolver did not: 4596 waiting at the peak, drained at 13.84 msg/s, 335 s after the last publish | all 8 pass |
| `soak` | 5/s for 20 minutes | no drift: median 86 to 88 ms in every tenth of the run; the Resolver never held more than 37 | all 8 pass |
| `data-volume` | fill to 10,000 and 30,000 at 20/s, then 10/s for 2 minutes | below | all 8 pass |

`data-volume`, from an instance that already held the earlier runs' messages:

| Messages published by the run | End to end p50 / p95 (ms) | Verdict at 10/s | Monitor feed read, median / largest (ms) |
|---|---|---|---|
| 10,000 | 89 / 134 | sustained | 8 / 4203 |
| 30,000 | 91 / 133 | sustained | 511 / 9183 |

- **A hot session is fast in the sink and slow in the Resolver.** The sink handled 5 messages per
  second per session with a median of 15 ms, six times quicker than with a session per message,
  because it already holds the session. The Resolver handled about 3.5 messages per second per
  session, so it needed five and a half minutes to catch up on three minutes of traffic.
- **Payload size did not change latency on the emulator**, which keeps messages in memory. The
  Resolver's backlog did grow with the size.
- **The Monitor feed slowed down as the store grew**: its median response went from 8 ms to half a
  second between 10,000 and 30,000 messages, and single reads took several seconds at both
  volumes. Latency and the sustained rate did not change. Two volumes are not a trend; the plan's
  100,000 and more would show one.

### Stress scenarios on the round trip

| Scenario | Shape | Result | Checks |
|---|---|---|---|
| `slow-consumer` | 5/s for 3 minutes, ERP processing delay 2 s | round trip 30514 / 39834 / 41930 ms; peak erp-api outbox 195; drained in 50 s | all 9 pass |
| `failure-storm` | 2/s for 6 minutes, ERP error mode on for the middle 2 | below | all 9 pass |
| `hot-session` | 4 accounts, then 2 updates/s over them for 3 minutes | every ERP customer ended at its account's last update (version 90); the Resolver fell behind: 235 waiting at the peak, drained at 5.45 msg/s, 44 s after the last request | all 10 pass |

`failure-storm`:

| Part | Accounts | Round trip p50 / p95 (ms) | What happened |
|---|---|---|---|
| before the storm | 240 | 5642 / 8445 | all linked |
| storm | 240 | – | 238 failed in the ERP adapter; the other 2 were handled after the storm ended and linked |
| after the storm | 240 | 5929 / 11289 | all linked |

`hot-session` was first run at 4 updates per second, one per account per second. That run was
invalid: 8% of the requests were sent late, because crm-api took 0.42 s at the median and 1.1 s at
the 95th percentile to answer an update, and an account's next update waits for the answer. Its
checks passed, the ordering check included, and the Resolver's backlog reached 1809. At 2 updates
per second the tool kept its schedule.

- **Nothing was lost.** 238 accounts stayed unlinked with no ERP customer, and the Monitor feed
  recorded 238 new Failed messages and 238 blocked sessions on `ErpEndpoint`. They stay Failed
  until someone resubmits them in nimbus-ops.
- **The storm did not spread.** Nothing was parked as Deferred, because every account is its own
  session. The accounts sent after the storm linked with a median of 5.9 s against 5.6 s before it;
  the 95th percentile was higher, 11.3 s against 8.4 s.
- **Ordering held on the round trip too.** After 90 updates per account, each ERP customer carried
  its account's last name. The Resolver was again the consumer that fell behind.

### What these runs found

- **The Resolver limits the pipeline path** at the `tuned` settings: 16 messages per second
  sustained, 24 not. The override to move it is `LoadTest:Resolver:*`.
- **The Resolver handles a hot session at about 3.5 messages per second**, where the sink handles
  the same session in milliseconds. A workload with few, busy sessions will see the Resolver's
  backlog and the Pending count in nimbus-ops grow long before any adapter is busy.
- **The emulator allows 255 AMQP links on a connection; Azure Service Bus allows 4999.** A receiver
  with 128 concurrent sessions reached it. That makes the emulator stricter than Service Bus here,
  which is worth its own change.
- **When the broker refuses a link, NimBus dead-letters the message it was about to handle.** The
  handler never ran for those messages. The broker's refusal is a quota error, not a fault of the
  message, so abandoning it for redelivery would lose nothing. This also is worth its own change;
  on Azure it needs several thousand links on one connection to appear.
- **The session formula predicts a receiver's ceiling** across two orders of magnitude, given the
  handler time, in every sweep run that passed its checks.

The runs were made before a review changed the tool. Four of its changes bear on reading them:

- A run is now drained only on samples taken after the last request was answered, and on the
  pipeline path only when the sink had caught up at those samples. The drain times above were
  measured without that, so a rerun may report a drain a sample or two longer.
- "every published message was handled" now compares message numbers, not counts.
- Latency over the run now leaves out the waits between steps, which changes `data-volume`'s and
  nothing else's here.
- A run that skips a step now fails. None of these skipped one.

Not measured: the plan's volumes of 100,000 messages and more, a soak of hours, and anything on
Azure.
