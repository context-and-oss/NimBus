# Plan — Health probes that touch the dependency, and `nb` exit codes on partial failure

## Context

A review found four correctness gaps, confirmed against master (747c9092):

1. `ServiceBusHealthCheck` only checks `ServiceBusClient.IsClosed`. The client is closed only when
   the app disposes it, so `/ready` stays Healthy through a broker outage, a DNS or network
   failure, or revoked RBAC.
2. `SqlServerMessageStoreHealthCheck` opens a connection and runs a query on every `/health` and
   `/ready` hit. `CosmosDbHealthCheck` already caches its result for 30 seconds, but its probe has
   no timeout (`CosmosClient.ReadAccountAsync` takes no cancellation token) and the TTL is fixed.
3. The bulk `nb` commands exit 0 when items fail. `container skip` catches each failure and still
   exits 0; the others either abort on the first failure or ignore a `false` result.
4. `endpoint purge` and `endpoint topics removeDeprecated` call `AnsiConsole.Confirm` with no way
   to skip it, so they can't be automated, and with redirected input they hang or fail with an
   unclear Spectre error.

Out of scope: new commands, `--dry-run`, Resolver HTTP health endpoints, liveness checks.

## 1. Service Bus readiness probe

**Probe choice.** `deploy/bicep/templates/roleAssignments.bicep` grants both the WebApp and the
Resolver `Azure Service Bus Data Owner` on the namespace, which would allow
`ServiceBusAdministrationClient.GetNamespacePropertiesAsync`. But the check ships in the published
`NimBus.ServiceBus` package, and other hosts run with `Azure Service Bus Data Receiver` or a SAS
policy holding only `Listen`, where an administration call is denied. So the probe peeks one
message (`ServiceBusReceiver.PeekMessageAsync`) on an entity the app can already read:

- Peek needs only the `Listen` claim (Data Receiver or Data Owner).
- It opens the AMQP connection and a receiver link and makes a management round trip, so DNS,
  network, TLS, authentication, authorization and a missing entity all surface as a failure.
- It doesn't lock, settle or change a message; an empty entity returns `null`, which is healthy.
- Peek works on session-enabled entities without accepting a session; the WebApp already peeks
  endpoint subscriptions this way (`AdminService.Purge.cs`).

The default entity is the Resolver's subscription (`Resolver`/`Resolver`), which every NimBus
deployment provisions. A host that wants another entity sets `EntityPath` (and
`SubscriptionName`, or `null` for a queue). The receiver is created once and reused, so a
probe after the first is a single management request on the existing link.

**API (additive, `docs/versioning.md`):**

- New `ServiceBusHealthCheckOptions`: `EntityPath` (default `Resolver`), `SubscriptionName`
  (default `Resolver`), `CacheDuration` (default 30 s), `Timeout` (default 5 s).
- `ServiceBusHealthCheck(ServiceBusClient)` keeps working and uses the default options. New
  constructor `ServiceBusHealthCheck(ServiceBusClient, ServiceBusHealthCheckOptions, TimeProvider)`.
  The class now implements `IAsyncDisposable` to close the cached receiver.
- `AddServiceBusHealthCheck()` keeps its signature. New overload
  `AddServiceBusHealthCheck(Action<ServiceBusHealthCheckOptions>)`. Both register the check as a
  singleton so the cache and receiver survive across probes (as `AddCosmosDbHealthCheck` does).
- A closed client is still reported Unhealthy at once, without a probe.

## 2. Cached store health checks

A small internal helper, `CachedHealthProbe`, is shared by the three checks as a linked source
file (`src/Shared/CachedHealthProbe.cs`, compiled into each assembly as `internal`). Linking
avoids new public API in `NimBus.Core` and avoids `InternalsVisibleTo` across separately
versioned packages.

- Caches the last result, healthy or unhealthy, for `CacheDuration` (measured with
  `TimeProvider`, so tests use `FakeTimeProvider` and no delays). A zero duration disables it.
- Single-flight: concurrent probes wait for one refresh.
- Bounds the probe with `Timeout` through a `CancellationTokenSource` on the same
  `TimeProvider`, and stops waiting even when the probe ignores its token (Cosmos
  `ReadAccountAsync`). A timeout is cached as Unhealthy ("did not respond within …").
- Cancellation by the caller (request aborted) is rethrown and not cached.

Default TTL is 30 s for all three (Cosmos's current value) and the default timeout 5 s, below
the usual probe interval (10 s for Kubernetes, 60 s for App Service health checks).

- **SQL Server:** `SqlServerMessageStoreOptions` gains `HealthCheckCacheDuration` and
  `HealthCheckTimeout`. The check is already registered as a singleton by
  `AddSqlServerMessageStore`. A new constructor takes a `TimeProvider`; an internal one takes a
  probe delegate for tests.
- **Cosmos DB:** switch `CosmosDbHealthCheck` to the helper. New `CosmosDbHealthCheckOptions`
  (`CacheDuration`, `Timeout`), a constructor that takes them, and an
  `AddCosmosDbHealthCheck(Action<CosmosDbHealthCheckOptions>)` overload. Existing constructors and
  the parameterless extension keep their behaviour (30 s), now with the timeout.

## 3. `nb` exit codes on partial failure

Exit codes, documented in `docs/cli.md`:

| Code | Meaning |
|---|---|
| 0 | Every item succeeded (or nothing matched, or the operator declined the prompt). |
| 1 | The command did not run: invalid arguments, a missing connection, a confirmation that can't be asked (see §4), or an error before or outside the item loop. |
| 2 | The command ran to the end, but one or more items failed. |

A small internal `BulkOutcome` counts succeeded, failed and kept items, runs each item through a
`try`/`catch` so the rest still run, and prints `N of M <items> failed.` at the end. Each command
returns its `ExitCode`. Commands audited:

| Command | Today | Change |
|---|---|---|
| `container skip` | catches, exits 0 | count failures, exit 2 |
| `container delete`, `container event delete` | first throw aborts; `false` ignored | per item; `false` counts as failed; kept (blocking) events are reported, not failed |
| `container message delete` | first throw aborts | per item |
| `container resubmit` | first throw aborts; `false` ignored | per item |
| `container copy` | first throw aborts | per document; a message is copied only for an event that copied |
| `endpoint session delete` | first throw aborts; prints "ready" | per message and per store row; "ready" only when nothing failed |
| `endpoint purge` | session accept failure skipped silently, a complete failure aborts | per message; a session that can't be accepted fails its messages |
| `endpoint topics removeDeprecated` | first throw aborts; progress loop can spin when increments don't sum to 100 | per rule/subscription, one pass, no progress loop |

`CommandRunner.Run` overloads used by these commands return the delegate's exit code.

## 4. `--yes` for confirmations

`endpoint purge` and `endpoint topics removeDeprecated` get `-y|--yes`. A shared
`Confirmation` helper:

- `--yes` → proceed without prompting.
- Otherwise, when input is redirected or the console isn't interactive → fail before connecting
  with exit 1: "`nb endpoint purge` asks for confirmation, but input is not interactive. Pass
  --yes (-y) to run it without prompting."
- Otherwise prompt; a "no" exits 0 with "Cancelled."

## Tests (MSTest)

- `NimBus.ServiceBus.Tests`: probe healthy (empty and non-empty peek), unhealthy (peek throws,
  client closed), timeout (peek never completes, `FakeTimeProvider` advanced past the timeout),
  TTL caching (second call within TTL doesn't peek, after TTL it does), legacy constructor and
  extension registrations.
- `NimBus.MessageStore.SqlServer.Tests` and `NimBus.MessageStore.CosmosDb.Tests`: caching, expiry
  and timeout through the shared helper, with `FakeTimeProvider`.
- `NimBus.CommandLine.Tests`: exit code 2 and summary on partial failure for skip, delete,
  resubmit, session store cleanup, purge and removeDeprecated; 0 when all succeed; `--yes`
  skips the prompt; non-interactive without `--yes` refuses with exit 1.

## Verification

- `dotnet build src/NimBus.slnx -c Release`
- `dotnet test src/NimBus.slnx -c Release --no-build` (live SQL, Cosmos and Service Bus suites
  skip locally; CI runs them)
- `npm --prefix website ci && npm --prefix website run build` (docs changed)
