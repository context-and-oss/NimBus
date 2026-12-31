# Testing Guide

NimBus uses a layered test strategy. Fast unit tests protect core message
semantics, provider conformance tests protect pluggable storage behavior, and
end-to-end tests exercise the in-memory publish/receive workflow without
requiring Azure Service Bus.

This page covers NimBus's own test suite. For testing an adapter you build on
NimBus (handlers, failure mapping, retry rules, the circuit breaker and the
catalog), see
[building-adapters.md#adapter-testing](building-adapters.md#adapter-testing).

## Test Suite Map

```mermaid
flowchart TD
    Dev[Developer change] --> Unit[Fast unit tests]
    Dev --> OTel[OpenTelemetry tests]
    Dev --> E2E[In-memory end-to-end tests]
    Dev --> Store[Storage conformance tests]

    Unit --> Core[NimBus.Core.Tests]
    Unit --> ServiceBus[NimBus.ServiceBus.Tests]
    Unit --> Resolver[NimBus.Resolver.Tests]
    Unit --> CLI[NimBus.CommandLine.Tests]

    OTel --> OTelProj[NimBus.OpenTelemetry.Tests]

    E2E --> Harness[EndToEndFixture + InMemoryBus]

    Store --> InMemory[NimBus.MessageStore.InMemory.Tests]
    Store --> SQL[NimBus.MessageStore.SqlServer.Tests]
    Store --> Cosmos[NimBus.MessageStore.CosmosDb.Tests]

    SQL -. requires env .-> SqlEnv[NIMBUS_SQL_TEST_CONNECTION]
    Cosmos -. requires env .-> CosmosEnv[NIMBUS_COSMOS_TEST_CONNECTION or endpoint/key]
```

## Projects

| Project | Layer | Purpose |
|---|---|---|
| `tests/NimBus.Core.Tests` | Unit / component | Message handlers, retry policies, pipeline behaviors, outbox core logic, extension registration. |
| `tests/NimBus.ServiceBus.Tests` | Unit / adapter | Service Bus message conversion, session behavior, deferred processor, SDK-facing Service Bus behavior. |
| `tests/NimBus.OpenTelemetry.Tests` | Unit / integration | Instrumentation registration, W3C propagation, spans, metrics, metric-cardinality guardrails, DI wiring. |
| `tests/NimBus.EndToEnd.Tests` | End-to-end in memory | Full publish -> receive -> handler -> response workflows using `EndToEndFixture`. |
| `tests/NimBus.Resolver.Tests` | Unit / component | Resolver state transitions, audit writes, retry/dead-letter behavior. |
| `tests/NimBus.MessageStore.InMemory.Tests` | Conformance | Always-on provider conformance for the in-memory message store. |
| `tests/NimBus.MessageStore.SqlServer.Tests` | Live integration / conformance | Same storage conformance suite against SQL Server; skipped when no SQL connection env var is set. |
| `tests/NimBus.MessageStore.CosmosDb.Tests` | Live integration / conformance | Same storage conformance suite against Cosmos DB; skipped when no Cosmos env vars are set. |
| `tests/NimBus.CommandLine.Tests` | Unit / integration-light | CLI naming, command context, topology provisioner behavior with fakes. |

## Running Tests

Build the full solution in Release with analyzers once before running tests
(a standalone `NimBus.Core.Tests` run can skip the SC009 guard without built
host assemblies), then run the test projects for what you changed. CI runs the
full test suite on every draft pull request, including the live SQL Server and
Cosmos DB suites that skip locally when no connection is configured; mark the
pull request ready only when `ci` is green:

```powershell
dotnet build .\src\NimBus.slnx -c Release
dotnet test .\tests\NimBus.Core.Tests\NimBus.Core.Tests.csproj -c Release --no-build
dotnet test .\tests\NimBus.ServiceBus.Tests\NimBus.ServiceBus.Tests.csproj -c Release --no-build
dotnet test .\tests\NimBus.OpenTelemetry.Tests\NimBus.OpenTelemetry.Tests.csproj -c Release --no-build
dotnet test .\tests\NimBus.EndToEnd.Tests\NimBus.EndToEnd.Tests.csproj -c Release --no-build
```

To run the full solution locally (for example, from a fork while waiting for a
maintainer to approve CI):

```powershell
dotnet test .\src\NimBus.slnx -c Release --no-build
```

Live provider tests are environment-gated:

```powershell
$env:NIMBUS_SQL_TEST_CONNECTION = "Server=...;Database=...;User Id=...;Password=...;TrustServerCertificate=True"
dotnet test .\tests\NimBus.MessageStore.SqlServer.Tests\NimBus.MessageStore.SqlServer.Tests.csproj

$env:NIMBUS_COSMOS_TEST_CONNECTION = "AccountEndpoint=...;AccountKey=..."
dotnet test .\tests\NimBus.MessageStore.CosmosDb.Tests\NimBus.MessageStore.CosmosDb.Tests.csproj
```

When the env vars are missing, the live provider tests call `Assert.Inconclusive`
locally and run against service containers in CI.

### Outbox Cleanup Load Harness (Manual)

`tests/NimBus.Outbox.SqlServer.Tests/CleanupLoad` includes a short live SQL
correctness check (run automatically in CI's `sql-tests` job with a few hundred
rows and no timing assertions) plus an opt-in manual load test for
`SqlServerOutbox.PurgeDispatchedAsync`. In ordinary CI the manual entry point
runs a fast fake self-check so the zero-skip gate stays green; set
`NIMBUS_OUTBOX_CLEANUP_LOAD=1` to run the full ABBA (`without, with, with,
without`) benchmark against a **disposable user database** (avoid `master`):

```powershell
# Create a disposable database once (test both READ_COMMITTED_SNAPSHOT OFF and ON if desired):
# CREATE DATABASE NimBusOutboxCleanupLoad;
# ALTER DATABASE NimBusOutboxCleanupLoad SET READ_COMMITTED_SNAPSHOT ON;
$env:NIMBUS_SQL_TEST_CONNECTION = "Server=localhost,1433;Database=NimBusOutboxCleanupLoad;User Id=sa;Password=...;TrustServerCertificate=True"
$env:NIMBUS_OUTBOX_CLEANUP_LOAD = "1"
$env:NIMBUS_OUTBOX_CLEANUP_LOAD_ROWS = "200000"   # also 20000 or 1000000
dotnet test .\tests\NimBus.Outbox.SqlServer.Tests\NimBus.Outbox.SqlServer.Tests.csproj -c Release `
  --filter "FullyQualifiedName~OutboxCleanupLoadHarness_fake_self_check_or_live_sql_server_when_enabled" `
  --logger "console;verbosity=detailed"
```

Optional settings: `NIMBUS_OUTBOX_CLEANUP_LOAD_ROUNDS` (default `1`),
`NIMBUS_OUTBOX_CLEANUP_LOAD_MEASURED_SECONDS` (`10` post-warmup seconds), `NIMBUS_OUTBOX_CLEANUP_LOAD_WARMUP_SECONDS` (`2`),
`NIMBUS_OUTBOX_CLEANUP_LOAD_PURGE_BATCH` (`1000`), `NIMBUS_OUTBOX_CLEANUP_LOAD_SENDER_MS` (`5`),
`NIMBUS_OUTBOX_CLEANUP_LOAD_MAX_RUN_MINUTES` (`20`, up to the 24-minute held-sender ceiling),
`NIMBUS_OUTBOX_CLEANUP_LOAD_JSON_PATH` (write JSON report), and
`NIMBUS_OUTBOX_CLEANUP_LOAD_ALLOW_AZURE=1` (required to override the default refusal of
`*.database.windows.net` on either `Server` or `Failover Partner`). The harness creates and
drops only its own random schema (leaving it intact and printing its name if a task fails to
stop during shutdown) and reports the database's `READ_COMMITTED_SNAPSHOT` state without modifying it.

**Outcomes, scope, and limits:**

- Every run ends `PASSED`, `FAILED` (a correctness invariant failed), or `INVALID` (boundary
  sentinels were stamped >= 30 s before purge, hard cancellation was needed during shutdown, a
  first timeout happened including observer stop, or `MaxRunDuration` expired during any database
  work up to and including post-arm verification — post-verification in-memory metric arithmetic
  touches nothing and cannot alter the verdict; unclean shutdown, timeout, or expiry skips
  verification, reports deleted count as `not available`, and leaves the schema intact with its
  name printed). `INVALID` never passes green in a manual run.
- Calls `IOutboxCleanup.PurgeDispatchedAsync` directly once per cleanup arm; any hosted cleanup timer,
  its options, and its error handling are not tested here.
- Runs on a single machine against a local or container SQL Server, not Azure SQL (which has
  different transaction log speed, I/O ceilings, and tier limits).
- Uses a simulated sender delay and synthetic rows; correctness (preserving every non-eligible
  sentinel by ID across all 20 columns, exact returned deletion count, all non-dispatch live-row
  columns including `ParkedAtUtc`/`TraceParent`/`TraceState`, live-row `SequenceNumber`, and
  sent/confirmed/table agreement with cleared leases) decides pass/fail. `SequenceNumber` is a
  `DEFAULT (NEXT VALUE FOR ...)` sequence (not `IDENTITY`): rows read before cleanup match that
  readback, and every sequential writer's rows (`StoreAsync` / `StoreBatchAsync` `ORDER BY [Ordinal]`)
  must remain positive, unique, and strictly rising in store order (a changed number that still fits
  the rising order is not detected for rows stored after the pre-cleanup readback, including rows
  stored between that readback and purge start). Missing strict during-cleanup insert/confirmation
  overlap fails only the short CI check; in the manual run it is reported at the top beside the
  outcome as `Point 4: NOT PROVEN`.
- All valid arms compare the same matched slice `[mark, mark + L]` (starting right after observer
  startup, with `L` equal to the shortest cleanup across valid cleanup arms, capped at
  `MeasuredDuration`); sends without a known store timestamp are excluded from percentiles and
  counted separately, and percentiles with no known samples print `not available`. Matched-window
  timings and advisory cost marks are reported only.
- DMV polling (`sys.dm_tran_locks`, `sys.dm_os_waiting_tasks`, and `log space in use, highest seen`
  from `sys.dm_db_log_space_usage`) sleeps 25 ms after each query completes (shorter locks or waits
  can be missed, and any failed opening, closing, or sampled reading marks that metric
  `not available` for the whole window); batch durations come from `SqlClientDiagnosticListener`
  and table lock escalations from `sys.dm_db_index_operational_stats`.
- No throughput numbers or performance claims are published here until a live SQL Server run is recorded.

## End-To-End Harness

The E2E tests do not require Azure Service Bus. They use an in-memory sender and
Service Bus message conversion to exercise the same message contracts that the
real adapter sees.

```mermaid
sequenceDiagram
    participant Test as Test
    participant Publisher as PublisherClient
    participant Bus as InMemoryBus
    participant Handler as MessageHandler
    participant User as IEventHandler<T>
    participant Responses as ResponseBus

    Test->>Publisher: Publish(event)
    Publisher->>Bus: ISender.Send(IMessage)
    Test->>Bus: DeliverAll(handler)
    Bus->>Handler: MessageContext
    Handler->>User: Handle(event, context)
    User-->>Handler: complete / throw / mark pending
    Handler->>Responses: resolution, retry, error, or deferred request
    Handler-->>Bus: settle message
```

Use E2E tests for behavior that depends on multiple framework pieces working
together: routing, retries, session blocking, pending handoff, deferred replay,
operator skip/resubmit, and lifecycle observer ordering.

Avoid using E2E tests for small pure decisions. Prefer unit tests for retry
policy selection, message conversion, validation behavior, and individual
middleware outcomes.

## Storage Conformance

Storage providers must satisfy the same provider-neutral behavior. The abstract
suite lives in `src/NimBus.Testing/Conformance`; each provider test project only
supplies a concrete store instance.

```mermaid
flowchart LR
    Contract[IMessageTrackingStore / IMetricsStore / metadata contracts]
    Suite[Conformance base classes]
    InMem[InMemory provider]
    Sql[SQL Server provider]
    Cosmos[Cosmos DB provider]

    Contract --> Suite
    Suite --> InMem
    Suite --> Sql
    Suite --> Cosmos
```

When adding storage behavior, add the assertion to the conformance base class
first. That forces every provider to prove the same public contract and keeps
provider-specific tests focused on setup, schema, and operational edge cases.

## OpenTelemetry Tests

`tests/NimBus.OpenTelemetry.Tests` uses OpenTelemetry in-memory exporters to
inspect spans and metrics directly.

```mermaid
sequenceDiagram
    participant Producer as InstrumentingSenderDecorator
    participant Wire as MessageHelper / W3C headers
    participant Adapter as ServiceBusAdapter
    participant Consumer as MetricsMiddleware
    participant Exporter as InMemoryExporter

    Producer->>Exporter: publish span + publisher metrics
    Producer->>Wire: traceparent / tracestate
    Adapter->>Consumer: ParentTraceContext
    Consumer->>Exporter: process span + consumer metrics
```

The suite should protect these invariants:

- `AddNimBusInstrumentation()` registers every public meter/source and is idempotent.
- W3C `traceparent` and `tracestate` round-trip through transport headers.
- Publish and process spans share a trace id and have the correct parent-child relationship.
- `Activity.Current` inside the pipeline is the framework-managed `NimBus.Process` span.
- Error paths set `ActivityStatusCode.Error`, `error.type`, and an `exception` event.
- Metric tags never include per-message identifiers such as message id, conversation id, or session key.

## Choosing The Right Test Level

```mermaid
flowchart TD
    Change[What changed?]
    Change --> Pure{Pure logic?}
    Pure -- yes --> Unit[Unit test]
    Pure -- no --> Boundary{Adapter or external boundary?}
    Boundary -- yes --> Integration[Integration / adapter test with fakes]
    Boundary -- no --> Workflow{Multiple NimBus components?}
    Workflow -- yes --> E2E[In-memory E2E test]
    Workflow -- no --> Unit
    Integration --> Provider{Provider contract?}
    Provider -- yes --> Conformance[Conformance suite]
    Provider -- no --> Integration
```

Use the lowest test level that catches the regression:

- Unit test: deterministic logic, pipeline behavior, message shape, retry policy.
- Adapter/integration test: Service Bus conversion, DI wiring, telemetry exporter behavior.
- Conformance test: provider-neutral storage or future transport behavior.
- E2E test: user-visible workflow across publish, receive, handler, response, and session state.

## Current Observability Coverage Boundaries

The OpenTelemetry tests (`tests/NimBus.OpenTelemetry.Tests`) cover the publisher,
consumer, W3C propagation, the Service Bus receive boundary, DI publisher wiring, the
outbox, the store decorators and the observable gauges.

The outbox, deferred processor, Resolver and store decorators all have production
instrumentation call sites. When you change one, add a behavior test that asserts the
emitted span or metric; a test that only asserts the meter or source constants is not
sufficient.
