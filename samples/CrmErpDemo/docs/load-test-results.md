# Load-test results

Baselines from [CrmErpDemo.LoadTest](load-testing.md), copied by hand from each run's
`summary.md`. Emulator results describe the emulator on one machine: use them to compare settings
with each other, not as Azure capacity. Azure numbers come from a later pull request.

## Baseline 1: round trip on the emulator, `shipped` and `tuned`

**Status: not yet measured.** This page was written in an environment without Docker, so the SQL
Server container, and with it the stack, could not start. The predictions below come from the
formula in [docs/throughput-tuning.md](../../../docs/throughput-tuning.md#sessionidletimeout).
Nothing here has been measured, and the measured columns stay empty until the runs are made.

### How to make the runs

```bash
# shipped: start below the slowest predicted ceiling (dataplatform-adapter, about 0.03 msg/s)
NIMBUS_LOADTEST=true NIMBUS_LOADTEST_PRESET=shipped \
  aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario smoke
# Long steps: at these rates the stop rule's one-message minimum needs a long judged window.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario ramp \
  --rates 0.01,0.02,0.05,0.1,0.25,0.5,1 --step-duration 10m --warmup 2m
# A small burst, for a drain rate on the subscriptions the ramp did not stop at.
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario burst \
  --count 40 --drain-timeout 30m

# tuned (stop the AppHost first; the default preset)
NIMBUS_LOADTEST=true aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario smoke
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario ramp
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario burst --count 2000

dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- report --compare <shipped run> <tuned run>
```

Also keep one ramp's `samples.csv`: copy it into `tests/CrmErpDemo.LoadTest.Tests/RecordedSeries/`
and add a stop-rule test against it. The series there now are hand-made, and the plan asks for the
rule to be tested against a recorded one.

### Machine

| | |
|---|---|
| Host CPUs | _from the report_ |
| Commit | _from the report_ |
| Message store | sqlserver (local container) |
| Broker | NimBus Service Bus emulator |

### Messages per transaction

The smoke run estimates how many NimBus messages one account creation causes, from the Monitor
feed's per-minute totals. It is an estimate, not an exact count: it includes any other traffic in
the run's minutes. Run the smoke test on an otherwise idle demo.

| Preset | Published per transaction | Handled per transaction |
|---|---|---|
| shipped | | |
| tuned | | |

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
  `shipped`, 40 accounts are enough for dataplatform-adapter and the hubs, and too few for
  crm-adapter, erp-adapter and the Resolver, which empty within one or two samples at their
  predicted rates.
- **The crm-adapter, erp-adapter and Resolver ceilings at shipped settings** need a run of their
  own: the `shipped` preset with dataplatform-adapter and the hubs raised by overrides, so those
  two no longer stop the ramp first. Until that run is made, their rows stay empty.

| Host (subscription) | Predicted, `shipped` | Observed, `shipped` | Predicted, `tuned` | Observed, `tuned` |
|---|---|---|---|---|
| dataplatform-adapter (`DataPlatformEndpoint`) | about 0.03 msg/s | | about 64 msg/s | |
| hub-nordic (`NordicHubEndpoint`) | about 0.3 msg/s | | about 64 msg/s | |
| hub-dach (`DachHubEndpoint`) | about 0.3 msg/s | | about 64 msg/s | |
| crm-adapter (`CrmEndpoint`) | about 6 msg/s | | about 64 msg/s | |
| erp-adapter (`ErpEndpoint`) | about 6 msg/s | | about 64 msg/s | |
| Resolver (`Resolver`) | about 16 sessions/s | | about 64 sessions/s | |

The `tuned` predictions assume a handler time well under the 1 s idle timeout:
`64 / (handler + 1 s)` is at most 64 per second. The ERP adapter makes five HTTP calls per message
and both adapters write to SQL, so `tuned` is expected to stop below these figures, at whatever the
APIs, the databases or the machine allow. The ramp shows where.

### Ramp results

| Preset | Last sustained rate (transactions/s) | Stopped by | Round trip p50 / p95 / p99 at the last sustained step (ms) | Drain time (s) | Checks |
|---|---|---|---|---|---|
| shipped | | | | | |
| tuned | | | | | |

### Where the measurements disagree with the predictions

_To be filled in from the runs above. If a ceiling differs from its prediction by more than the
sampling error, record it here and in docs/throughput-tuning.md._
