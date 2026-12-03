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
NIMBUS_LOADTEST=true NIMBUS_LOADTEST_PRESET=shipped \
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
