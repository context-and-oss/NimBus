# Resolver store pause: hold the backlog in order while the store is unavailable

Owner decision of 2 December 2026: when the message store is unavailable, the Resolver holds
the backlog in its subscription, in order, pauses, and alerts. This plan designs that pause for
both Resolver hosts. It changes no code itself; the last section splits the work into pull
requests.

**Code as it stands.** `ResolverService.Handle` (`src/NimBus.Resolver/Services/ResolverService.cs`)
catches `RequestLimitException` and `StorageProviderTransientException` and sends both to
`HandleStoreFailure`. That method re-sends a scheduled copy (`ScheduleRedelivery`) with a 5 s
to 300 s backoff, abandons heartbeats in place, and dead-letters once the logical attempt
reaches `Constants.ServiceBusMaxDeliveryCount`. Every outcome increments
`nimbus.resolver.store_retry` (tags `StoreRetryReason` and `RetryAction`); a reschedule also
records `nimbus.resolver.retry.delay`. Since `docs/plan/2026-11-27-transient-failure-session-order.md`,
`MessageContext.Abandon` returns a session message to the head of its session: the session waits
a short backoff, abandons the message and releases the session (`ServiceBusSession.AbandonAsync`).
An abandon keeps order; a scheduled copy does not.

**Assumptions about Maturity 2a and 2b.** They are not merged when this plan is written. The
plan assumes only that they keep `HandleStoreFailure` as the single settlement path for a store
failure while the pause is closed, and that they stop it from dead-lettering. It does not depend
on how they do that and does not change them. Where this plan says "the 2a/2b path", it means
`HandleStoreFailure` as 2a and 2b leave it.

## Mechanism

Both hosts share one in-process component, `ResolverStorePause` (new, `src/NimBus.Resolver/StorePause/`),
registered as a singleton by `AddResolver()`. It holds the pause state (Closed or Open), counts
store failures, runs the closing probe (next section), and exposes
`WaitUntilClosedAsync(TimeSpan limit, CancellationToken)` and a state-change signal. The state
is per process: every Functions instance and every plain-host replica pauses on its own failures.
The hosts differ only in how the state stops intake.

### Azure Functions Resolver (`src/NimBus.Resolver`)

**Chosen: an intake gate at the start of `ResolverService.Handle`.** Before anything else, and
before the heartbeat diversion, `Handle` awaits `ResolverStorePause.WaitUntilClosedAsync(HoldLimit, cancellationToken)`.
While the pause is open the function invocation does not return, so the message stays unsettled
and its session stays locked to this instance. The Functions Service Bus extension renews the
session lock while the invocation runs, up to `maxAutoLockRenewalDuration`. With
`maxConcurrentSessions: 16` and `prefetchCount: 0` in `host.json`, each instance holds at most 16
messages, each the head of its session, and receives nothing else until the pause closes. The
rest of the backlog stays in the subscription.

- When the pause closes within `HoldLimit`, `Handle` continues with the held message as usual.
- When `HoldLimit` elapses first, `Handle` abandons the message through `MessageContext.Abandon`
  (abandon, then release the session). The message goes back to the head of its session and costs
  one delivery. The next instance that accepts the session meets the gate again.
- When the invocation is cancelled (host shutdown, scale-in), the existing
  `OperationCanceledException` branch rethrows and leaves the message unsettled. The broker
  returns it to the head of its session when the session lock lapses.

`HoldLimit` defaults to 25 minutes. That needs two `host.json` bounds (follow-up task 3):
`maxAutoLockRenewalDuration` goes from `00:05:00` to `00:30:00`, and `functionTimeout` is set
explicitly to `00:30:00`, the Flex Consumption default (`deploy/bicep/deploy.core.bicep` deploys
the Resolver on Flex Consumption by default). The Resolver handles a message in milliseconds, so
the longer renewal cap changes nothing outside a pause.

Delivery budget: a held message spends one delivery per `HoldLimit`. With the topology's
`MaxDeliveryCount` of 10, a message survives an outage of about 4 hours on the Functions host
before the broker dead-letters it with `MaxDeliveryCountExceeded`. Changing that count is out of
scope; the operator alert (Operator view) fires long before.

Alternatives considered for the Functions host:

- **The endpoint circuit breaker** (`IEndpointCircuitBreaker`, `EndpointCircuitBreaker`,
  `CircuitBreakerOptions` in `src/NimBus.Core/CircuitBreaker`). Rejected here: it pauses intake
  only through `NimBusReceiverHostedService`, which stops and restarts its own
  `ServiceBusSessionProcessor`. A `ServiceBusTrigger` has no processor the app can stop, so a
  breaker would only track state, which `ResolverStorePause` already does.
- **The `host.json` settings** (`src/NimBus.Resolver/host.json`). Rejected as the pause switch:
  the host reads them once at start-up, `maxConcurrentSessions` cannot be zero, and nothing
  changes them at run time. They are kept as the bounds of the gate (lock renewal and function
  timeout above, session count and zero prefetch unchanged).
- **Disabling the function** (`AzureWebJobs.Resolver.Disabled` app setting). Rejected: it needs a
  control-plane identity with write access to the site, restarts the host, and is driven from
  outside the process, so the in-process probe could not lift it.
- **Abandoning straight away while paused.** Rejected: every abandon spends a delivery, and the
  session comes straight back, so the ten-delivery budget would be gone in minutes.
- **Deferring messages.** Rejected: a deferred message leaves the session sequence and has to be
  fetched by sequence number, which is the order loss the pause exists to prevent.
- **A cross-instance pause flag** (for example a table on the Functions storage account).
  Rejected for this iteration: it adds a storage dependency on the hot path and does not change
  how a paused instance holds its messages. It is the remedy if the per-instance onset loss
  described under In-flight messages proves too large; set `--resolver-max-instances` (Spec 031
  §3.2) to bound it meanwhile.

Spec 031 §8 rejected a post-receive semaphore because it leaves messages locked while they wait.
That reasoning was about throughput under load. During a store outage, keeping exactly the
session heads locked is the point: no later message of a held session can be delivered anywhere.

### Plain host (`src/NimBus.Resolver.Host`)

**Chosen: the receiver's existing circuit-breaker hook, fed by the store pause.** A new
`StorePauseCircuitBreaker : IEndpointCircuitBreaker` (in `src/NimBus.Resolver/StorePause/`) maps
`ResolverStorePause` to circuit states: Closed to `CircuitState.Closed`, Open to
`CircuitState.Open`. It never reports `HalfOpen`. `Program.cs` passes it to
`NimBusReceiverHostedService` through the constructor's `circuitBreaker` parameter, which the
Resolver host leaves `null` today. On Closed to Open the receiver logs its existing pause line,
stops and disposes the processor, and waits on `WaitForStateChangeAsync` without receiving. On
Open to Closed it starts a new processor at `Resolver:MaxConcurrentSessions`. Nothing is received
while the pause is open, so the backlog stays in the subscription in session order and no
delivery is spent on it.

The gate in `ResolverService.Handle` runs on this host too. It covers the moment between the
pause opening and the processor stopping: a handler that waits there sees its token
(`ProcessSessionMessageEventArgs.CancellationToken`) cancelled when the processor stops, and the
message is left to the broker, which returns it to the head of its session.

Alternatives considered for the plain host:

- **`EndpointCircuitBreaker` with `CircuitBreakerRecorderBehavior`, as subscribers use it.**
  Rejected: the recorder is a pipeline behaviour, and the Resolver is an `IMessageHandler` behind
  `ServiceBusAdapter`, so nothing would record outcomes. `ResolverService` settles store failures
  itself, so no `EventContextHandlerException` or `TransientException` escapes for
  `CircuitBreakerOptions` to count. The breaker opens on a failure rate (50 % of at least 10
  outcomes in 2 minutes) and closes after a fixed `BreakDuration` followed by `HalfOpen` probes
  that are live messages at one session. A failing probe message would go down the 2a/2b path and
  lose its place, so the probe would cost order. The adapter keeps the breaker's interface, which
  the receiver already understands, and replaces its policy.
- **A gate in the handler only, with the processor running.** Rejected: unlike the Functions
  trigger, this host can stop receiving entirely, which holds the backlog without locking any
  message or spending deliveries.
- **Stopping the application** (`IHostApplicationLifetime.StopApplication`). Rejected: the
  orchestrator restarts the process into the same outage, with no probe to decide when to resume.

## Open and close conditions

**Store failures** are exceptions the store throws for a condition that clears with time:

- `RequestLimitException`: Cosmos DB throttling that outlasted the SDK's own retries
  (`StoreRetryReason.Throttled`).
- `StorageProviderTransientException`: connectivity loss, 5xx responses, SQL Server transient
  errors (`StoreRetryReason.Transient`).

They count wherever `ResolverService` catches them today: the main message path, the heartbeat
path (`HandleHeartbeatMessage`) and the liveness-probe path (`HandleSelfProbe`). These do not
count: `TransientException` from Service Bus or settlement, `OperationCanceledException`,
unexpected exceptions (the dead-letter branch), stale outcomes and source-mismatch rejections.

**Opens:** 5 consecutive store failures in one process (`ResolverStorePauseOptions.ConsecutiveFailureThreshold`,
default 5). Any store write that completes, such as `StoreMessage` on the main path, resets the
count. A consecutive count was chosen over a failure rate because escaped throttling already
means the SDK's retries are spent, and with 16 sessions in flight five failures in a row with no
success in between mean the store is failing every caller, not one partition.

**Closes:** while the pause is open, `ResolverStorePauseProbeService` (a `BackgroundService`)
probes the store:

- The probe is one point read, `IMessageTrackingStore.GetMessage("nimbus-resolver-store-probe", "nimbus-resolver-store-probe")`.
  It normally returns `null`. On Cosmos DB it is a single `ReadItemAsync` (about 1 RU); on SQL
  Server, a keyed `SELECT`.
- One probe is in flight at a time. Each attempt is bounded by `ProbeTimeout` (default 5
  seconds); a timeout counts as a failed probe.
- Attempts run every `ProbeInterval` (default 15 seconds) for as long as the pause is open.
- The first probe that returns without an exception within the timeout closes the pause. Any
  exception keeps it open, and its type is logged.

A read can succeed while writes still fail, for example on a read-only SQL Server replica. After
a probe closes the pause, the threshold is therefore 1 until the next store write succeeds, so
the first failing write reopens the pause straight away.

The settings are bound from configuration section `Resolver:StorePause` (`Enabled`, default
`true`; `ConsecutiveFailureThreshold`; `ProbeInterval`; `ProbeTimeout`; `HoldLimit`, default 25
minutes) and validated at start-up.

## In-flight messages

A message that is being handled when the pause opens ends in one of these ways:

- **Its store calls succeed.** It completes normally. It was the head of its session, so order
  is unaffected.
- **A store call fails after the pause has opened, or the failure is the one that opens it.**
  `ResolverService` does not call `HandleStoreFailure`. It returns the message with
  `MessageContext.Abandon` (abandon, then release the session), counts it as
  `nimbus.resolver.store_retry` with the new action `RetryAction.Paused`, and returns. The
  message is at the head of its session, ahead of every later message of that session, and costs
  one delivery. On the Functions host the gate holds it when the session is next accepted; on the
  plain host it is not received until the processor restarts. Order is kept.
- **A store call failed before the pause opened** (failures one to four of the opening run).
  The 2a/2b path has already re-sent a scheduled copy. That copy lands behind later messages of
  its session. **Order is not kept for these messages.** Per process, up to
  `ConsecutiveFailureThreshold - 1` messages are affected at the start of each outage, including
  on every Functions instance that scales out during the pause. Changing the path below the
  threshold would redesign 2a/2b and is out of scope.
- **The abandon itself fails** (lost session lock). Service Bus returns the message to the head
  of its session by itself, as `MessageContext.Abandon` already documents. Same position as above.
- **The message is waiting at the gate.** See Mechanism: it is held, abandoned when `HoldLimit`
  expires, or left unsettled on cancellation; it stays at the head of its session in all three
  cases.

A message whose `StoreMessage` succeeded but whose `UpdateState` failed is redelivered with the
same `MessageId`. The history write is repeated for that `MessageId` and the outcome write is
guarded by the Spec 030 stale-copy check, as for any redelivery today. The retry audit is written
only after both succeed, so it is not duplicated.

## Operator view

Metrics, on the existing `NimBusMeters.Resolver` meter:

| Name | Kind | Tags | Meaning |
| --- | --- | --- | --- |
| `nimbus.resolver.store_pause.state` | observable gauge | none (one series per process) | 1 while the pause is open, 0 while closed. **This marks the paused state.** |
| `nimbus.resolver.store_pause.transitions` | counter | `nimbus.store_pause.to` = `open` or `closed` | One per transition. |
| `nimbus.resolver.store_pause.probes` | counter | `nimbus.store_pause.probe_outcome` = `success`, `failure` or `timeout` | One per closing probe. |
| `nimbus.resolver.store_pause.held` | counter | none | Messages that waited at the gate. |
| `nimbus.resolver.store_retry` (existing) | counter | existing tags; new `nimbus.retry.action` value `paused` | In-flight messages abandoned because the pause was open (and, with `abandoned`, messages released when `HoldLimit` expired). |

On the plain host the receiver's breaker hook adds no metric of its own: the
`nimbus.circuit_breaker.*` instruments are emitted by `EndpointCircuitBreaker` and by
`NimBusGaugeBackgroundService` for a breaker registered in DI, and the adapter is not registered
there. The gauge above is the single signal on both hosts.

Log lines (category `NimBus.Resolver.StorePause.ResolverStorePause` unless stated):

| Level | Message text |
| --- | --- |
| Warning | `Resolver: Store pause opened after {FailureCount} consecutive store failures; last reason {Reason}. Message intake is paused.` |
| Warning | `Resolver: Store pause still open after {PausedSeconds}s; probe failed ({ProbeOutcome}).` (once per failed probe) |
| Error | `Resolver: Store pause open for {PausedMinutes} minutes; held messages spend one delivery per {HoldLimit}.` (once, after 15 minutes) |
| Information | `Resolver: Store pause closed after a successful probe. Paused for {PausedSeconds}s.` |
| Information | `Resolver: Holding EventId:{EventId}, SessionId:{SessionId} while the store pause is open.` (category `ResolverService`) |
| Warning | `Resolver: Store pause hold limit {HoldLimit} reached; returning EventId:{EventId}, SessionId:{SessionId} to the head of its session. DeliveryCount:{DeliveryCount}` (category `ResolverService`) |
| Warning | `Pausing NimBus receiver for {Topic}/{Subscription}; endpoint circuit {Endpoint} opened. Reason: {Reason}` (existing, `NimBusReceiverHostedService`, plain host only) |
| Information | `Reconfiguring NimBus receiver for {Topic}/{Subscription}; endpoint circuit {Endpoint} changed from {FromState} to {ToState}` (existing, plain host only) |

An alert should be built on `nimbus.resolver.store_pause.state` equal to 1 (for example, for
more than 5 minutes on any instance). The "opened" Warning line is the event-based alternative
for log-only setups. Alert rules are not designed here.

**Does the WebApp show the state? No.** The WebApp reads Resolver state from the message store,
which is the component that is down, and the pause lives in each Resolver process's memory, which
the WebApp cannot reach. The existing platform services card
(`src/NimBus.WebApp/ClientApp/src/components/admin/platform-services-card.tsx`), fed by
`IServiceHealthStore`, already goes stale during the outage because the Resolver cannot record
its liveness probe. Showing the pause would need a store-independent channel (the capacity table
of Spec 031 §3.4 is one), which is not built.

## Follow-up tasks

Each task is one pull request, in this order. None pauses subscriber endpoints or changes 2a or 2b.

1. **Store pause state, options, probe and metrics.**
   Files: new `src/NimBus.Resolver/StorePause/ResolverStorePause.cs`,
   `ResolverStorePauseOptions.cs`, `ResolverStorePauseProbeService.cs`;
   `src/NimBus.Core/Diagnostics/NimBusMeters.cs` (the four `store_pause` instruments);
   `src/NimBus.Resolver/ServiceExtensions.cs` (register the singleton, bind `Resolver:StorePause`,
   add the probe service). Not yet wired into message handling.
   Tests (`tests/NimBus.Resolver.Tests`, new `ResolverStorePauseTests` and
   `ResolverStorePauseProbeServiceTests`, `FakeTimeProvider`): five consecutive failures open the
   pause and four do not; a success resets the count; after a probe closes the pause one failure
   reopens it until a write succeeds; `WaitUntilClosedAsync` returns `true` on close, `false` at
   the limit, and throws on cancellation; a probe that times out after `ProbeTimeout` keeps the
   pause open and counts `timeout`; a successful probe closes it; no probe runs while closed;
   invalid options fail validation; the gauge reports 1 while open (asserted with a `MeterListener`).

2. **Wire the pause into `ResolverService`.**
   Files: `src/NimBus.Resolver/Services/ResolverService.cs` (gate at the start of `Handle`;
   record failures and successes at the three catch sites; abandon with `RetryAction.Paused` when
   open; the two `ResolverService` log lines); `src/NimBus.Core/Diagnostics/RetryAction.cs`
   (`Paused`); `src/NimBus.Resolver/ServiceExtensions.cs` (pass the pause to the constructor).
   Tests (`tests/NimBus.Resolver.Tests`, new `ResolverStorePauseHandlingTests`): with the pause
   open a message waits at the gate and is handled once it closes; at `HoldLimit` it is abandoned,
   not completed, rescheduled or dead-lettered; the failure that opens the pause abandons instead
   of calling `ScheduleRedelivery`; a failure below the threshold still takes the 2a/2b path;
   heartbeat and liveness-probe failures count; a `TransientException` from settlement does not;
   `store_retry` is tagged `paused`. Existing `ResolverServiceTests` and
   `ResolverFailurePathTests` stay green with the pause closed.

3. **Functions host bounds.**
   Files: `src/NimBus.Resolver/host.json` (`maxAutoLockRenewalDuration` `00:30:00`,
   `functionTimeout` `00:30:00`); `tests/NimBus.Resolver.Tests/ResolverHostConfigurationTests.cs`.
   Tests: the pin test asserts the new values; a new test asserts that the default `HoldLimit` is
   shorter than both `maxAutoLockRenewalDuration` and `functionTimeout` read from `host.json`.

4. **Plain host pause through the receiver.**
   Files: new `src/NimBus.Resolver/StorePause/StorePauseCircuitBreaker.cs`;
   `src/NimBus.Resolver.Host/Program.cs` (pass it to `NimBusReceiverHostedService`);
   `tests/NimBus.ServiceBusEmulator.Tests/NimBus.ServiceBusEmulator.Tests.csproj` (reference
   `NimBus.Resolver`).
   Tests: `tests/NimBus.Resolver.Tests/StorePauseCircuitBreakerTests` asserts the state mapping,
   that `HalfOpen` is never reported, and that `WaitForStateChangeAsync` completes on the next
   transition after it is armed. An emulator test in `tests/NimBus.ServiceBusEmulator.Tests`
   runs `NimBusReceiverHostedService` with the adapter, `ResolverService` and an in-memory store
   that fails on demand. With E1, E2 and E3 in one session and the store failing, it asserts the
   pause opens, the processor stops receiving, E2 and E3 stay in the subscription, and nothing is
   dead-lettered or scheduled; once the store recovers it asserts the store records E1, E2, E3 in
   that order.

5. **Operator documentation.**
   Files: `docs/slos.md` (the paused-state signal and a suggested alert next to the existing
   `nimbus.resolver.store_retry` guidance); `docs/error-handling.md` (how the Resolver behaves
   during a store outage, the delivery budget on each host, and the onset limitation).
   Tests: none; `npm --prefix website ci && npm --prefix website run build` passes.
