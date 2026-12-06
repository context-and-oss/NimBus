# CrmErpDemo load and stress testing

Status: PR 1 is merged (#526). PR 2 is on branch `feat/crmerp-load-test-pipeline`. PR 3 has not
started. The addenda at the end record where the work departed from the text below.

## Goal

A repeatable way to put NimBus under load and stress, built on the CrmErpDemo sample, that
answers five questions with measured numbers:

1. **Capacity.** How many messages per second does the NimBus pipeline sustain (publish,
   deliver, handle, record in the Resolver) before backlog grows without bound?
2. **Latency.** What are p50, p95 and p99 from publish to handler completion at a given rate?
3. **Bottleneck.** Which component saturates first, and which setting moves it?
4. **Stress.** What happens under bursts, failure storms, slow consumers and hot sessions:
   does ordering hold, is anything lost or duplicated, and how long does recovery take?
5. **Data.** How do payload size and message-store size (millions of rows) change the answers?

[docs/throughput-tuning.md](../throughput-tuning.md) gives settings per workload and calls
them "starting points, not benchmarks". This work produces the benchmarks.

## What the research found

These facts about the sample shape the plan. Line references are to the current `master`.

**One account creation is more than one message.** `POST /api/accounts` on crm-api with a
country a regional hub claims sets off:

- `CrmAccountCreated` on the CRM topic, forwarded to `ErpEndpoint` and to one regional hub
  (the country is the routing key);
- the ERP Functions adapter handling it: four reads of demo switches on erp-api (service
  mode, processing delay, handoff mode, error mode) and one upsert;
- erp-api writing the customer and an outbox row, and the dispatcher publishing
  `ErpCustomerCreated`;
- that event forwarded to `CrmEndpoint`, `DataPlatformEndpoint` and the plain
  `PartnerPortalCapture` subscription;
- crm-adapter handling it (SQL inbox, then `link-erp` on crm-api, which sets `ErpCustomerId`
  and `UpdatedAt`);
- a copy of every request and response forwarded to the single `Resolver` topic.

The exact message count per transaction is measured in the first smoke run and printed in
every report; it is not assumed.

**The shipped demo settings cap it at a few messages per second.** A session receiver
handles about `MaxConcurrentSessions / (handler time + SessionIdleTimeout)` single-message
sessions per second (the formula in `docs/throughput-tuning.md`). These are predictions the
first ramp must confirm:

| Host | Sessions | Idle timeout | Predicted ceiling |
|---|---|---|---|
| dataplatform-adapter (`host.json`) | 1 | 30 s | about 0.03 msg/s |
| hub-nordic, hub-dach (SDK defaults) | 8 | 30 s | about 0.3 msg/s |
| crm-adapter (`Program.cs:125`) | 32 | 5 s | about 6 msg/s |
| erp-adapter (`host.json`) | 32 | 5 s | about 6 msg/s |
| Resolver (`host.json`) | 16 | 1 s | about 16 sessions/s |

So a test at shipped settings mostly measures idle timeouts. The plan needs a way to
override settings per host without editing code (Decision 6).

**The round trip measures the sample as much as NimBus.** Five HTTP calls per message in
the ERP adapter, EF Core writes in two APIs, and single-replica APIs in Azure (they keep
demo switches in memory) all sit on the path. A second, platform-only path is needed to
state what NimBus itself can do (Decision 2).

**Other constraints.**

- The emulator keeps messages in memory with a 512 MiB budget
  (`NIMBUS_SBEMULATOR_MAX_STORED_BYTES`) and a 256 KiB message limit. Its numbers describe
  the emulator, not Azure.
- In Azure, crm-api and erp-api require sign-in; services present `X-Demo-Service-Key`.
  Service Bus has SAS disabled, and nimbus-ops requires sign-in or a dashboard token.
- The Azure deployment puts all three databases on Basic (5 DTU) and pins crm-api, erp-api,
  crm-adapter and the hubs to one replica.
- partner-portal publishes recurring leads; `PARTNER_PUBLISH_LEADS=false` turns them off.
- `CrmContactCreated` parks in the Agent Zone as Pending until an agent settles it, so
  contact load measures the agent, not the platform. Contacts are out of scope.

## Decisions

1. **A .NET console tool**, `samples/CrmErpDemo/CrmErpDemo.LoadTest`, run from a terminal
   (`dotnet run --project ... -- run --profile local --scenario ramp`). It references
   `CrmErpDemo.Contracts` and `NimBus.SDK`, parses its command line with
   `McMaster.Extensions.CommandLineUtils` and prints with `Spectre.Console`, as `nb` does.
   Not k6 (it cannot publish or receive NimBus messages) and not NBomber (its licence
   restricts commercial use). It is not an Aspire resource: it has to work the same against
   a local stack and an Azure deployment.

2. **Two load paths.**

   | Path | What it drives | What the number means |
   |---|---|---|
   | `roundtrip` | `POST /api/accounts` on crm-api, through ERP and back to the CRM link | a realistic integration: NimBus plus two APIs, two databases, an outbox and an inbox |
   | `pipeline` | the tool publishes `LoadTestMessage` with `IPublisherClient` and hosts a no-op subscriber for it | NimBus alone: SDK publish, broker, receiver, pipeline, response, Resolver, message store |

   The `pipeline` path uses a catalog that exists only for load tests:
   `CrmErpLoadTestPlatformConfiguration : CrmErpPlatformConfiguration` adds
   `LoadSourceEndpoint` (produces `LoadTestMessage`) and `LoadSinkEndpoint` (consumes it).
   The provisioner and nimbus-ops use it only when the load-test switch is on, so the demo
   catalog, its tests and its UI are unchanged. The tool controls the session key
   (`--sessions`, from one hot session to one per message), the payload size
   (`--payload-bytes`) and the handler delay (`--handler-ms`), which lets it reproduce
   workload profiles A to C of the tuning guide.

   The draft's idea of publishing `CrmAccountCreated` straight to the bus is dropped: with
   no CRM row, `link-erp` answers 404 and every transaction ends as a failed message.

3. **Open-loop load.** The tool issues requests at the target rate whether or not earlier
   ones have finished, so an overloaded system shows growing backlog and latency instead of
   a quietly lower send rate. Requests it could not issue on time are counted as send lag;
   a run with more than 1% send lag is marked invalid, because then the tool was the limit.

4. **Measure from the outside; add nothing to NimBus.**
   - **Backlog, every 5 s:** active, dead-letter and scheduled counts for every subscription
     of every endpoint topic and of the `Resolver` topic, read with
     `ServiceBusAdministrationClient`. The emulator serves the same API. The `Resolver`
     subscription's depth is the Resolver's lag.
   - **Outbox depth, every 5 s:** from the ERP load-test endpoint below. The outbox is the
     one queue the broker cannot show.
   - **Round-trip latency, once after the run has drained:** every load-test account's
     `LegalName` starts with `lt-{runId}-`. A new crm-api endpoint returns, for a run id,
     the number created, the number linked and `UpdatedAt - CreatedAt` in milliseconds for
     each linked account. Both timestamps come from crm-api's clock. It is one table scan,
     so it is not polled during the run.
   - **Pipeline latency:** the sink handler records `now - SentAtUtc`. Publisher and sink
     run in the same process, so there is no clock skew.
   - **Outcomes:** Failed, Deferred and Pending per endpoint and blocked sessions, from the
     nimbus-ops Monitor feed (`/api/v1/monitor/feed/status`). It accepts the local sign-in
     bypass and, in Azure, a dashboard token, so one code path serves both.
   - **Inside each process:** the meters NimBus already emits (`nimbus.message.queue_wait`,
     `process.duration`, `e2e_latency`, `nimbus.resolver.write.duration`,
     `nimbus.store.operation.duration`, `nimbus.outbox.dispatch.duration`), read in the
     Aspire dashboard or Application Insights. The tool does not scrape them.

5. **Correctness is part of every report.** Load that loses or reorders messages is not
   capacity. After the drain the tool checks: created = linked; exactly one ERP customer per
   CRM account; no dead-lettered messages; no Failed messages (except in the failure
   scenarios, where the count must match the injected failures); and, in `hot-session`,
   that every ERP customer ends at the last version published for it, which proves
   per-session ordering held.

6. **Settings are overridden by the AppHost, under one switch.** `NIMBUS_LOADTEST=true`:
   - applies a preset, `NIMBUS_LOADTEST_PRESET=shipped|tuned` (default `tuned`), and any
     individual `LoadTest:*` override on top of it;
   - sets `LoadTest__Enabled=true` on crm-api and erp-api, which maps their load-test
     endpoints (the pattern `E2eSettings` uses for the E2E controls);
   - switches the provisioner and nimbus-ops to the load-test catalog;
   - turns partner leads off, pins the emulator to a fixed port so the tool's `local`
     profile can find it, and raises the emulator's memory budget;
   - refuses to start together with `E2E:Enabled`.

   | Host | Settings | How |
   |---|---|---|
   | erp-adapter, dataplatform-adapter, resolver | sessions, idle timeout, prefetch | `AzureFunctionsJobHost__extensions__serviceBus__*`, as the E2E profile already does; no code change |
   | crm-adapter, hubs | the same three | new `Receiver:*` configuration reads in their `Program.cs`; defaults unchanged |
   | erp-api | outbox batch size and poll interval | new `Outbox:*` configuration reads; defaults unchanged |

   `shipped` applies nothing, so the baseline shows the demo as it is. `tuned` starts from
   profile B of the tuning guide: 64 sessions, 1 s idle timeout, prefetch 0 on every
   receiver, and an outbox batch of 250.

7. **Scenarios.**

   | Scenario | Path | Shape | Answers |
   |---|---|---|---|
   | `smoke` | both | 1/s for 1 min | the target works; messages per transaction |
   | `steady` | both | fixed rate for N min | latency and stability at a known rate |
   | `ramp` | both | raise the rate in steps until a step fails | **maximum sustainable throughput** and the component that stopped it |
   | `burst` | both | N messages as fast as possible | peak intake and drain time |
   | `soak` | both | moderate rate for hours | memory, store growth, latency drift |
   | `hot-session` | both | many messages over few session keys | ordering under contention; the session-cardinality ceiling |
   | `payload` | pipeline | `steady` at 1, 16, 64 and 200 KiB | throughput and latency against message size |
   | `failure-storm` | roundtrip | steady load; ERP error mode on for a window | blocked sessions, deferred parking, recovery time |
   | `slow-consumer` | both | steady load with a handler delay | backlog and lock renewal under a slow handler |
   | `data-volume` | pipeline | grow the store to 100k, 1M and 5M rows, then `steady` | Resolver write time and Monitor feed query time against store size |

   `failure-storm` and `slow-consumer` on the round trip use the ERP switches that exist
   (`PUT /api/admin/error-mode`, `PUT /api/admin/processing-delay`).

   **The ramp's stop rule.** Each step lasts 3 minutes; the first minute is warm-up. A step
   is sustained when, over the last 2 minutes, no NimBus subscription's backlog and not the
   outbox grew by more than 5 seconds' worth of the injected rate, fewer than 0.1% of
   requests failed, and send lag stayed under 1%. The first failing step ends the ramp. The
   report names the last sustained rate, the queue that grew, and the time to drain.

8. **Targets are named profiles.** `local` uses the pinned ports (crm-api 5080, erp-api
   5090, nimbus-ops 18080, the pinned emulator port). `azure` takes URLs, the demo service
   key, a dashboard token and the Service Bus namespace from user-secrets or environment
   variables, and signs in to Service Bus with `DefaultAzureCredential` (the identity needs
   Azure Service Bus Data Owner to read runtime counts). The tool refuses to run when the
   Monitor feed reports an environment named `prod`, `production`, `prd` or `live`, the
   set `SimulationEnvironmentPolicy` uses, and when the target's load-test endpoints
   answer 404, which means the switch is off.

9. **Results.** Each run writes `summary.json`, `summary.md` and `samples.csv` (the 5 s
   series) to `loadtest-results/{runId}/`, which is git-ignored. The summary records the
   profile, preset and overrides, broker (emulator, Standard or Premium), store provider,
   git commit, achieved rate, send lag, latency percentiles, peak backlog per subscription,
   the correctness checks and the drain time. `report --compare A B` prints two runs side
   by side. Baselines worth keeping are copied by hand into
   `samples/CrmErpDemo/docs/load-test-results.md`.

10. **Resetting.** `reset` calls the existing `DELETE /api/admin/data` on both APIs after a
    `--yes` confirmation. The message store is not reset by the tool: locally the SQL
    volume is dropped, and `data-volume` needs the store to keep growing anyway.

## Non-goals

- No changes to the libraries under `src/`. If a run shows a missing metric or a real
  defect, that becomes its own plan.
- No CI job. A nightly `pipeline` smoke on the emulator can follow once numbers are stable.
- No distributed load generation and no multi-process sink. If the tool becomes the limit
  (send lag), that is the trigger to add them.
- No contact flows (Agent Zone), request/reply or commands. Request/reply is documented as
  not built for throughput.
- No batch publishing in the `pipeline` path at first; it measures single
  `IPublisherClient.Publish` calls, which is what adapters do.

## Work, in three pull requests

### PR 1: the harness and the round trip, locally

1. **Tool skeleton.** Project, `run` / `report` / `reset` commands, profiles, the
   production guard. Added to `src/NimBus.slnx` under `/Samples/CrmErpDemo/`.
2. **Load engine.** Rate schedule (constant, steps, burst), open-loop scheduler with
   send-lag accounting, exact percentiles from raw samples.
3. **Round-trip injector.** Typed `HttpClient` with a bounded connection pool; payloads
   tagged `lt-{runId}-{n}`; countries rotate over the seven a hub claims, so nothing lands
   on the unrouted hub unless `--countries` asks for it.
4. **Observers.** Broker backlog, Monitor feed, outbox depth.
5. **Load-test endpoints**, mapped only with `LoadTest:Enabled`:
   `GET /api/admin/load-test/{runId}` on crm-api (created, linked, latencies) and on
   erp-api (customers per CRM account, version per customer, outbox depth).
6. **Configuration reads** for receiver settings in `Crm.Adapter` and `RegionalHub`, and
   for the outbox dispatcher in `Erp.Api`.
7. **AppHost switch** (Decision 6), without the catalog part.
8. **Scenarios** `smoke`, `steady`, `ramp`, `burst`; the stop rule; the correctness checks.
9. **Reports** and `report --compare`.
10. **Docs.** `samples/CrmErpDemo/docs/load-testing.md` (how to run, how to read a report,
    the settings table), linked from the sample README.
11. **First baseline.** `ramp` on the emulator with `shipped` and with `tuned`, recorded in
    `load-test-results.md` and checked against the predictions above.

### PR 2: the platform-only path and the stress scenarios

1. **Load-test catalog** in `CrmErpDemo.Contracts/LoadTest/`: `LoadTestMessage`, the two
   endpoints, the derived platform configuration. Provisioner and AppHost select it under
   the switch.
2. **Pipeline injector and sink** in the tool: publisher on `LoadSourceEndpoint`, a
   subscriber and receiver on `LoadSinkEndpoint` built with the normal SDK registrations,
   separate `ServiceBusClient`s, sink settings on the command line (`--sink-sessions`,
   `--sink-prefetch`, `--sink-idle-ms`, `--handler-ms`).
3. **Scenarios** `hot-session`, `payload`, `failure-storm`, `slow-consumer`, `soak`,
   `data-volume`, with their correctness checks.
4. **Baselines** on the emulator for the pipeline path, and a first sweep of sessions and
   prefetch against profiles A to C of the tuning guide.

### PR 3: Azure numbers

1. **Deploy parameters** in the AppHost's publish mode, used only with the switch: SQL SKU
   (default stays Basic), replica counts for crm-adapter and the hubs, and the scale range
   of the three Functions apps after checking how Aspire deploys them. crm-api and erp-api
   stay at one replica; their size becomes a parameter instead.
2. **Azure profile** end to end: demo service key, dashboard token, Entra sign-in to
   Service Bus, run from a VM in the deployment's region.
3. **Runs.** `ramp`, `burst` and `payload` on the pipeline path, and `ramp` on the round
   trip, on Service Bus Standard and Premium (1 messaging unit), with SQL Server as the
   store. Cosmos DB is a rerun with `NIMBUS_STORAGE_PROVIDER=cosmos` against a local stack;
   it needs no new code.
4. **Publish the numbers**: `load-test-results.md`, and measured values next to the
   starting points in `docs/throughput-tuning.md`.

PR 3 costs money (Premium is billed by the hour, and the SQL tier is raised for the test)
and needs a subscription and region. It does not start without a go-ahead.

## Tests

- `tests/CrmErpDemo.LoadTest.Tests` (MSTest, new): rate schedule and scheduler with fake
  time (rate accuracy, send-lag counting), percentiles, the ramp stop rule against recorded
  series, the correctness checks, the production guard, report writing and comparison.
- `tests/CrmErpDemo.AppHost.Tests`: with the switch off, no resource gets a load-test
  setting; with it on, each preset's values reach the right resources, partner leads are
  off and the emulator port is pinned; the switch and `E2E:Enabled` together fail; the
  load-test catalog passes platform validation and leaves the demo catalog's endpoints
  unchanged; the load-test endpoints answer 404 without `LoadTest:Enabled`.
- The Playwright e2e suite is untouched and must stay green: every default is unchanged
  when the switch is off.

## Verification before each PR

- `dotnet build src/NimBus.slnx -c Release` and `dotnet test src/NimBus.slnx -c Release --no-build`.
- A local run with `NIMBUS_LOADTEST=true`: `smoke`, then the PR's scenarios. The
  `summary.md` of each goes in the PR description.
- A normal local run without the switch, to confirm the demo starts as before.

## Risks

- **The emulator distorts.** It is in-memory and single-process. Its results are good for
  comparing two settings on the same machine and for proving the harness; the reports say
  which broker ran, and only Azure runs are published as capacity.
- **Everything shares one machine locally.** The tool, the SQL container and a dozen
  services compete for CPU. The report records host CPU count, and the docs say to read
  local numbers as relative.
- **The tool as the bottleneck.** Covered by the send-lag rule; the pipeline sink shares a
  process with the publisher, so the report also records the tool's own CPU time.
- **Side consumers falling behind** fill the emulator's memory budget on long runs. The
  `tuned` preset raises them, and the stop rule watches every NimBus subscription.
- **Predictions may be wrong.** The ceilings above come from a formula. If the first ramp
  disagrees, the finding goes into `load-test-results.md` and the tuning guide.

## Open questions

None of these block PR 1 or PR 2.

1. **A target to prove.** Is there a volume NimBus must demonstrate, for example
   "2 million messages a day with p95 under 5 s"? Without one, the reports state the
   measured maximum and no pass or fail.
2. **Azure.** Subscription, region and a budget for PR 3.
3. **Cosmos DB.** Is a Cosmos account available for the store comparison, and at what
   RU/s?

## Addendum, 2026-12-01: changes after the first review

A review of PR 1 against this plan found places where the implementation and the plan disagreed.
Where the implementation was right, the plan changes here; this addendum overrides the text above.

1. **The stop rule has a one-message minimum (Decision 7).** Backlogs are whole messages. Below
   0.2 transactions per second, 5 seconds' worth of the rate is less than one message, and a single
   message being handled at the end of the window would fail a healthy step. The growth limit is
   therefore the larger of 5 seconds' worth of the injected rate and one message. The minimum is
   looser at low rates: it lets a consumer fall behind by one message per judged window. A judged
   window of `24 / rate` seconds restores the precision of the 5-second rule, so a low-rate ramp
   uses longer steps (`--step-duration`, `--warmup`). Every verdict records whether the minimum
   applied, and the report says so.
2. **Messages per transaction is an estimate, not an exact count ("The exact message count per
   transaction…", under "What the research found").** The tool measures from the outside, and the
   Monitor feed does not attribute messages to a run. The figure is the feed's per-minute totals
   over the run's minutes divided by the accepted requests. It includes any other traffic in those
   minutes and is missing when the run is longer than the feed's hour. Every report labels it as
   an estimate.
3. **Ceilings are observed as drain rates, and a ramp tests one of them ("First baseline", PR 1).**
   A drain rate is net of what still arrived, so it is a ceiling only for a subscription nothing
   upstream still fed, and a lower bound otherwise. A ramp stops at the first consumer that falls
   behind and brackets that consumer's ceiling only. The other predictions are tested with a
   burst, or with a ramp in which the slower hosts are raised by overrides.
   `load-test-results.md` records which run each observed figure came from.
4. **Scheduled counts are per topic (Decision 4).** Service Bus reports scheduled messages on the
   topic, not on a subscription. `samples.csv` holds, per sample, the active and dead-letter count
   of every subscription, the scheduled count of every topic, the outbox's pending and parked rows,
   and the Monitor feed's counts per endpoint.
5. **The customer check matches by id, and parked outbox rows fail a run (Decision 5).** "Exactly
   one ERP customer per CRM account" compares crm-api's links with erp-api's customers account by
   account, because equal counts also fit two accounts linked to each other's customers. A new
   check fails the run when the outbox dispatcher parked a row during it; a parked row never
   reaches the broker, so an empty pending count alone does not mean the outbox drained.
6. **Run ids are lowercase (Decision 4).** A run id is 1 to 32 lowercase letters or digits, and
   not `outbox`. The databases match the `lt-{runId}-` prefix by their collation, which may ignore
   case, and erp-api serves its outbox depth at the path a run id of `outbox` would take.

7. **Send lag counts from when a request is sent (Decision 3).** The tool admits at most
   `--connections` requests at a time and a request waits in the tool, not in the HTTP client's
   connection pool, for a free connection. It is sent when it is admitted, and send lag is the time
   from its due time to then. Lag therefore includes the wait for a connection, and the report
   separates that from requests the scheduler itself issued late. A request with no connection
   after the request timeout is given up as failed.
8. **A step is judged on evidence (Decision 7).** The rule applies to the requests due after the
   warm-up, and only once every one of them has an outcome: the tool waits for a step's outstanding
   responses before judging it. The broker and the outbox must each have been read in at least 80%
   of the judged window's samples. A step that fails no rule but lacks that evidence is not judged;
   it is not sustained, the ramp stops, and the report says the target did not fail it.
9. **Missing evidence fails a check (Decision 5).** A dead-letter or Failed count that could not
   be read at the end of a run is unknown, not zero, and its check fails; a stale Monitor feed
   counts as no read. A run must have had requests accepted, and `smoke` must have had every
   request accepted. A step that could not be judged fails the run.

## Addendum, 2026-12-01: what the first runs changed

The first runs against the demo added these:

1. **The emulator's list responses carry message counts.** The Service Bus admin client's list
   calls send no `enrich` flag, and the emulator answered them without counts, so the tool read
   zero for every subscription. `GET $Resources/topics` and `GET {topic}/subscriptions` now always
   include the counts, as Service Bus does. This is a change in `src/NimBus.ServiceBusEmulator`,
   outside the sample, with its own test.
2. **dataplatform-adapter's predicted ceiling is 0.025 msg/s at `shipped` and about 6 msg/s at
   `tuned`**, not the 0.03 and 64 the context table and the first results page gave: its handler
   waits 10 seconds on every message. The measured ceilings are 0.025 and 5.7 msg/s.
3. **The stop rule is tested against a captured series.** The `shipped` ramp's `samples.csv` is
   `tests/CrmErpDemo.LoadTest.Tests/RecordedSeries/emulator-shipped-ramp.csv`. The three hand-made
   series stay, for the cases that run did not produce (a growing outbox, a wobbling backlog).
4. **Rates below one per second are reported with two significant digits**, so 0.025 is not
   printed as 0.03.
5. **The drain rate is measured from the largest backlog after sending stopped**, not from the
   backlog at that moment. In a burst, a subscription that another consumer feeds is still empty
   when sending stops, so the first `shipped` burst gave dataplatform-adapter no rate.
6. **`report` prints plain text.** Printed through the console library, a table row longer than 80
   columns was broken in two whenever the output was piped or redirected.

The required local runs for PR 1 are made: smoke, ramp and burst at `shipped` and at `tuned`, all
passing all nine checks, and a start with the switch off, where both APIs answer 404 on the
load-test routes and the tool refuses to run. The numbers are in
`samples/CrmErpDemo/docs/load-test-results.md`. Two things they leave open:

- crm-adapter's ceiling was not observed at either preset, and erp-adapter's and the Resolver's
  only as lower bounds. That needs the run the results page describes, with the slower hosts
  raised by overrides.
- At `tuned` the round trip slowed from 2.3 s to 4.6 s at the median between 1 and 4 transactions
  per second, with no queue growing. The stop rule does not judge latency, and the runs do not
  show where the time went.

## Addendum, 2026-12-03: PR 2 as built

PR 2 follows "Work, in three pull requests" above. These points settle what that text left open,
or change it.

1. **The pipeline path keeps the demo running (Decision 2).** The tool still reads the preset from
   crm-api's load-test route and samples erp-api's outbox, which stays at zero. The stop rule
   needs every series it knows observed, and the Resolver, nimbus-ops and the broker are the
   demo's in any case.
2. **Latency on the pipeline path ends when the handler returns (Decision 4).** With
   `--handler-ms` the wait is part of it. The Resolver is not: its lag is the `Resolver/Resolver`
   backlog.
3. **The sink is the SDK's subscriber and receiver with no pipeline behaviours and no deferred
   processor (PR 2, item 2).** A logging behaviour would add a console write to every message, and
   the sink's handler never fails, so nothing is ever parked for a deferred processor.
4. **One session's messages are sent one after another (Decision 5).** With a fixed number of
   sessions, on either path, the tool does not send two messages of one session at the same time:
   they could reach the broker in either order, and the ordering check would report the tool's own
   race. A session therefore takes at most one message per publish or request time, and a higher
   rate shows up as send lag.
5. **`hot-session` on the round trip is a few accounts updated in turn (Decision 7).** The run
   creates `--sessions` accounts, waits until they are linked, and then sends
   `PUT /api/accounts/{id}` at the rate, each update naming the account `lt-{runId}-{n}-v{version}`.
   The check is the one Decision 5 asks for: every ERP customer ends with the name of the last
   update crm-api accepted for its account. The round trip reports no latency in this scenario,
   because crm-api measures it to an account's last change.
6. **`failure-storm` is three equal parts with ERP error mode on in the middle one (Decision 7).**
   A message the storm fails leaves its account unlinked, with no ERP customer, until someone
   resubmits it. The run does not resubmit. Its checks are: every unlinked account has no ERP
   customer, and the Monitor feed recorded as many new Failed messages as there are such accounts.
   That is what Decision 5's "the count must match the injected failures" can mean from the
   outside: the tool cannot know which messages the adapter drew a failure for. Recovery is
   reported as the third part's latency and verdict next to the first part's, and as the largest
   Failed, Deferred and blocked-session counts sampled. The tool turns error mode off again when
   the run ends, also when it is aborted; `slow-consumer` does the same with the processing delay.
7. **`data-volume` counts the messages the run published, and fills at a rate (Decision 7).** The
   tool cannot read the store's row count from the outside, so `--volumes` are message counts, and
   they are the store's size only from an empty store. A fill is a rate step (`--fill-rate`), not a
   burst: a burst of a million would hold a million pending publishes in the tool and put the
   backlog in the emulator's memory. `--volumes` has no default; the plan's 100k, 1M and 5M are
   hours to days at local rates. Each measured step reports its latency, its verdict and the
   Monitor feed's response time. The Resolver's write time is NimBus's own meter; from the outside
   it shows as the Resolver's backlog growing in a measured step.
8. **`soak` is `steady` with a two-hour default (Decision 7).** Every run that sends for two
   minutes or more reports latency in ten parts of the sending time, which is where drift shows.
   The tool does not read the hosts' memory or the store's size; those are in the Aspire dashboard.
9. **Every rate step gets a verdict, and only a ramp stops at one (Decision 7).** In `payload`,
   `failure-storm` and `data-volume` the verdict says whether that step kept up. Steps that only
   prepare (a fill, creating the hot accounts) are not judged.
10. **The sweep uses bursts (PR 2, item 4).** A burst gives the sink's drain rate with nothing
    feeding it, which is its ceiling. A ramp on the pipeline path stops at the Resolver first.

PR 2 changes nothing under `src/`.

The runs are in `samples/CrmErpDemo/docs/load-test-results.md`, Baseline 2: 24 runs on the
emulator at the `tuned` preset. What they found:

- The Resolver, not the sink, limits the pipeline path: 16 messages per second sustained, 24 not.
- The session formula predicted the sink's ceiling within 13% in the ten sweep cases that passed
  their checks, from 0.44 to 59 messages per second. The two cases with 128 sessions lost
  messages and are not capacity.
- The Resolver handles a hot session at about 3.5 messages per second; the sink handles the same
  session in milliseconds.
- Two things for plans of their own, as the non-goals say. The emulator allows 255 AMQP links on a
  connection where Azure Service Bus allows 4999, which a receiver with 128 concurrent sessions
  reached. And when the broker refuses a link, NimBus dead-letters the message it was about to
  handle, although the handler never ran.

A review of PR 2 against this plan then changed these points:

1. **A run that does not do what it planned fails (Decision 5).** A step skipped because the
   queues did not empty before it, a fill that ended short of its volume, hot accounts not all
   created and linked before their updates, and a switch that could not be turned off again each
   fail the run, under the check "the run did everything it planned".
2. **Drained is judged on samples taken after the last request was answered**, and on the
   pipeline path only on samples at which the sink had handled everything accepted. An earlier
   sample can show empty queues because a request, or a handler, was still on its way.
3. **"Every published message was handled" compares message numbers (Decision 5).** Equal counts
   hide one accepted message lost behind one delivered after its publish timed out.
4. **A message's wait behind its session counts against one deadline (item 4 above).** The 30
   seconds a request may wait for a connection now run from when it was issued and include the
   wait for the earlier messages of its session.
5. **Fills issue an exact count, and a run of one step reports its verdict (Decision 7).**
6. **`hot-session` asks crm-api whether its accounts are linked** before the updates start; empty
   queues alone are not taken as proof.
7. **Latency over the run is over the sending time**; waits between steps are left out.

The baseline was measured before these changes. The results page says how that bears on reading
it.

Not done: `data-volume` at the 100,000 messages and more that Decision 7 names (the run made
stopped at 30,000), and a `soak` of hours (the run made lasted 20 minutes). Both are a matter of
machine time, not of code.

