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
records `nimbus.resolver.retry.delay`. Since the transient-failure
session-order fix (`TransientFailureSessionOrderTests`), `MessageContext.Abandon` returns a session message to the head of its session: the session waits
a short backoff, abandons the message and releases the session (`ServiceBusSession.AbandonAsync`).
An abandon keeps order; a scheduled copy does not.

**Assumptions about Maturity 2a and 2b.** They are not merged when this plan is written. The
plan assumes only that they keep `HandleStoreFailure` as the single settlement path for a store
failure while the pause is closed, and that they stop it from dead-lettering. It does not depend
on how they do that and does not change them. Where this plan says "the 2a/2b path", it means
`HandleStoreFailure` as 2a and 2b leave it.

## Mechanism

Both hosts share one in-process component, `ResolverStorePause` (new, `src/NimBus.Resolver/StorePause/`),
registered as a singleton by `AddResolver()`. It holds the pause state, counts store failures,
runs the closing probe and the trial (next section), and exposes a state-change signal and
`WaitUntilClosedAsync(TimeSpan remaining, CancellationToken)`. That method returns a
`StorePauseGateResult`, not a bool, with one of three outcomes:

- `Closed`: the pause is closed; handle the message as usual.
- `TimedOut`: `remaining` elapsed while the pause was open.
- `Trial`: this invocation is the trial. The result carries a `StorePauseTrialLease`
  (`IDisposable`), the only handle that can end the trial: `lease.Succeeded()` closes the pause,
  `lease.Failed(reason)` sends it back to Open. Disposing a lease that was neither marks the trial
  *released* (Open and close conditions, step 2).

It has three states:

- **Closed**: intake runs normally.
- **Open**: intake is paused; the probe runs.
- **Trial**: the probe has succeeded; exactly one message (the trial message) is let through to
  test the store's real writes, everything else stays paused. The trial either closes the pause
  or sends it back to Open (Open and close conditions).

The state is per process: every Functions instance and every plain-host replica pauses on its own
failures. The hosts differ only in how the state stops intake.

### Azure Functions Resolver (`src/NimBus.Resolver`)

**Chosen: an intake gate at the start of `ResolverService.Handle`.** Before anything else, and
before the heartbeat diversion, `Handle` records a hold deadline, `holdDeadline = start + HoldLimit`
(from a `TimeProvider` that follow-up task 2 injects into `ResolverService`), and runs this loop:

1. `remaining = holdDeadline - now`. If `remaining <= 0`, abandon at the hold limit (below).
2. Await `ResolverStorePause.WaitUntilClosedAsync(remaining, cancellationToken)`.
3. `Closed`: handle the message as usual, without a lease.
4. `TimedOut`: abandon at the hold limit.
5. `Trial`: handle the message inside `using (lease)`. At the path's success point (Open and close
   conditions) call `lease.Succeeded()` and settle as usual. On a counted store failure call
   `lease.Failed(reason)`, do not settle, and go back to step 1. Any other exit leaves the lease
   unresolved, and the `using` block's `Dispose` releases the trial.

The deadline is cumulative for the invocation: each pass through the gate waits only for what is
left of the one `HoldLimit`, so a trial message that fails trial after trial is still abandoned
`HoldLimit` after the invocation started, inside the lock renewal and function timeout bounds below.

While the pause is open the function invocation does not return, so the message stays unsettled
and its session stays locked to this instance. The Functions Service Bus extension renews the
session lock while the invocation runs, up to `maxAutoLockRenewalDuration`. With
`maxConcurrentSessions: 16` and `prefetchCount: 0` in `host.json`, each instance holds at most 16
messages, each the head of its session, and receives nothing else until the pause closes. The
rest of the backlog stays in the subscription.

- The gate orders waiters by hold start (the invocation's start time), not by when they last
  entered the gate. When the pause enters Trial, it hands the lease to exactly one waiter, the one
  with the earliest hold start; the others keep waiting. If no message is waiting, the next one to
  arrive gets it.
- When the pause closes, every waiter continues with its held message as usual.
- When the trial message's store write fails, `Handle` does not settle it: it goes back to the
  gate in the same invocation, still locked, with its original hold start. It therefore stays
  first in line and is the trial message of the next trial, until its cumulative `HoldLimit`
  expires. A failed trial spends no delivery and moves no message.
- When the hold deadline passes first, `Handle` abandons the message through
  `MessageContext.Abandon` (abandon, then release the session). The message goes back to the head
  of its session and costs one delivery. The next waiter by hold start becomes first in line, and
  the next instance that accepts the abandoned session meets the gate again.
- When the invocation is cancelled (host shutdown, scale-in), the existing
  `OperationCanceledException` branch rethrows and leaves the message unsettled; if it held the
  lease, disposing it releases the trial. The broker returns the message to the head of its
  session when the session lock lapses.

`HoldLimit` defaults to 25 minutes. That needs two `host.json` bounds (follow-up task 3):
`maxAutoLockRenewalDuration` goes from `00:05:00` to `00:30:00`, and `functionTimeout` is set
explicitly to `00:30:00`, the Flex Consumption default (`deploy/bicep/deploy.core.bicep` deploys
the Resolver on Flex Consumption by default). Because the hold deadline is cumulative, the gate
never holds an invocation past 25 minutes; the 5-minute margin covers the abandon and a trial
write that started just before the deadline. The Resolver handles a message in milliseconds, so
the longer renewal cap changes nothing outside a pause.

Delivery budget: a held message, including the trial message, spends one delivery per
`HoldLimit` and nothing per failed trial. With the topology's `MaxDeliveryCount` of 10, a message
survives an outage of about 4 hours on the Functions host before the broker dead-letters it with
`MaxDeliveryCountExceeded`. Changing that count is out of scope; the operator alert (Operator
view) fires long before.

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
  described under In-flight messages proves too large; set `--resolver-max-instances` (the
  Resolver's instance limit, docs/cli.md) to bound it meanwhile.

The Resolver capacity controls rejected a post-receive semaphore because it leaves messages locked while they wait.
That reasoning was about throughput under load. During a store outage, keeping exactly the
session heads locked is the point: no later message of a held session can be delivered anywhere.

### Plain host (`src/NimBus.Resolver.Host`)

**Chosen: the receiver's existing circuit-breaker hook, fed by the store pause.** A new
`StorePauseCircuitBreaker : IEndpointCircuitBreaker` (in `src/NimBus.Resolver/StorePause/`) maps
`ResolverStorePause` to circuit states:

| Store pause | Reported circuit state | Receiver behaviour |
| --- | --- | --- |
| Closed | `CircuitState.Closed` | processor at `Resolver:MaxConcurrentSessions` |
| Open, no trial run yet in this pause | `CircuitState.Open` | processor stopped |
| Trial | `CircuitState.HalfOpen` | processor at one session (the receiver's existing `HalfOpen` behaviour) |
| Open after a failed or released trial | `CircuitState.HalfOpen` (unchanged) | processor stays at one session, holding the trial message (or the next message it receives) at the gate |

`Program.cs` passes the adapter to `NimBusReceiverHostedService` through the constructor's
`circuitBreaker` parameter, which the Resolver host leaves `null` today. On Closed to Open the
receiver logs its existing pause line, stops and disposes the processor, and waits on
`WaitForStateChangeAsync` without receiving. On Open to `HalfOpen` it starts a processor at one
session; that session's first message is the trial message. On `HalfOpen` to Closed it restarts
at `Resolver:MaxConcurrentSessions`. A failed trial reports no transition, so the one-session
processor keeps running and the trial message waits at the gate in its handler, still locked, for
the next trial. Nothing else is received while the pause is open, so the backlog stays in the
subscription in session order and no delivery is spent on it. `Program.cs` also sets
`NimBusReceiverOptions.MaxAutoLockRenewalDuration` to 30 minutes (default 5), so the held trial
message's lock is renewed for the whole `HoldLimit`. This host has no function timeout, so the
cumulative hold deadline in `Handle` is what stops a repeatedly failing trial message from
outliving its lock: at 25 minutes it is abandoned to the head of its session while the lock is
still valid, and the one-session processor accepts the next available session.

The gate in `ResolverService.Handle` runs on this host too. It holds the trial message between
trials, and it covers the moment between the pause opening and the processor stopping: a handler
that waits there sees its token (`ProcessSessionMessageEventArgs.CancellationToken`) cancelled
when the processor stops, and the message is left to the broker, which returns it to the head of
its session.

Alternatives considered for the plain host:

- **`EndpointCircuitBreaker` with `CircuitBreakerRecorderBehavior`, as subscribers use it.**
  Rejected: the recorder is a pipeline behaviour, and the Resolver is an `IMessageHandler` behind
  `ServiceBusAdapter`, so nothing would record outcomes. `ResolverService` settles store failures
  itself, so no `EventContextHandlerException` or `TransientException` escapes for
  `CircuitBreakerOptions` to count. The breaker opens on a failure rate (50 % of at least 10
  outcomes in 2 minutes) and closes after a fixed `BreakDuration` followed by `HalfOpen` probes
  that are live messages at one session. A failing probe message would go down the 2a/2b path and
  lose its place, so the probe would cost order, and its `BreakDuration` does not back off. The
  adapter keeps the breaker's interface, including the one-session `HalfOpen` processor the
  receiver already runs, and replaces its policy: the trial message is held at the gate instead of
  being rescheduled.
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
default 5). Only a handling path that completes **all** its store writes counts as a success and
resets the count; a single write that succeeds on its own, such as `StoreMessage` before a failing
`UpdateState`, does not. The success is recorded once per message at these points:

- Main path: after the last store write, which is `UpdateState`, or the retry audit
  (`InstrumentAuditWrite`) when the message is a `RetryRequest`; before settlement.
- `HandleHeartbeatMessage` and `HandleSelfProbe`: after their store write returns.

So a failure confined to one write, for example a hot state partition while history writes still
succeed, adds one failure per message and opens the pause after five messages. A consecutive count was chosen over a failure rate because escaped throttling already
means the SDK's retries are spent, and with 16 sessions in flight five failures in a row with no
success in between mean the store is failing every caller, not one partition.

**Closes:** in two steps, a bounded probe and then one trial message.

Step 1, the probe. While the pause is Open, `ResolverStorePauseProbeService` (a
`BackgroundService`) probes the store:

- The probe is one point read, `IMessageTrackingStore.GetMessage("nimbus-resolver-store-probe", "nimbus-resolver-store-probe")`.
  It normally returns `null`. On Cosmos DB it is a single `ReadItemAsync` (about 1 RU); on SQL
  Server, a keyed `SELECT`.
- One probe is in flight at a time. Each attempt is bounded by `ProbeTimeout` (default 5
  seconds); a timeout counts as a failed probe.
- Attempts run every `ProbeInterval` (default 15 seconds) for as long as the pause is Open.
- The first probe that returns without an exception within the timeout moves the pause to Trial.
  Any exception keeps it Open, and its type is logged.

Step 2, the trial. A read can succeed while writes still fail: a read-only SQL Server replica, or
Cosmos DB throttling where a 1 RU point read passes and heavier writes still throw
`RequestLimitException`. The probe therefore never resumes intake by itself. In Trial, exactly one
message is handled (Mechanism, per host) and does the real writes. Only the invocation holding the
trial lease can end the trial:

- When the trial message completes all its store writes (the success point above), it calls
  `lease.Succeeded()`; the pause closes and full intake resumes.
- When any of its store writes throws a counted store failure, it calls `lease.Failed(reason)`;
  the pause goes back to Open. The trial message is not settled; it waits at the gate for the next
  trial, so it keeps its place and spends no delivery. Repeating its writes on the next trial is
  safe for the same reason a redelivery is (In-flight messages, last paragraph).
- When the trial invocation exits without either, the lease's `Dispose` **releases** the trial
  and the pause goes back to Open with the probe running again at the current interval (not
  doubled, since the store did not fail). The exits that release a trial are the ones that reach
  no success point and throw no counted failure: `OperationCanceledException` (shutdown,
  scale-in), an unexpected exception (the dead-letter branch), a source-mismatch rejection, a
  stale-outcome skip, and a `TransientException` from settlement. Without this, the pause would
  stay in Trial with no probe running and no way out.
- Each failed trial doubles the probe interval, from `ProbeInterval` up to `MaxProbeInterval`
  (default 5 minutes). The interval goes back to `ProbeInterval` when the pause closes. A failed
  probe (step 1) and a released trial do not double it.

While the pause is Open or in Trial, success and failure reports from invocations that do not hold
the lease change no state. That covers a message that was already in flight when the pause opened
and whose store call finishes during a trial: its counted failure takes the paused-abandon path
(In-flight messages) and does not end the trial; its success does not close the pause. The
consecutive-failure count applies only while the pause is Closed.

The trial bounds the cost of a write-only outage: at most one message per process is exposed to a
failing write per trial, no message is settled because of it, and trials thin out to one per 5
minutes.

A write probe was considered instead of the trial and rejected. `IMessageTrackingStore` has no
write without a visible side effect: a sentinel `StoreMessage` would appear in message history
and in the WebApp, and a sentinel `SetServiceHealth` row would appear in the platform services
card. A dedicated probe write would be a new storage interface member in every provider, in the
conformance suite and in `InstrumentingMessageTrackingStoreDecorator`. And a sentinel write still
would not hit the partition or table the real messages hit, which the trial message does.

The settings are bound from configuration section `Resolver:StorePause` (`Enabled`, default
`true`; `ConsecutiveFailureThreshold`; `ProbeInterval`; `MaxProbeInterval`; `ProbeTimeout`;
`HoldLimit`, default 25 minutes) and validated at start-up (`ProbeInterval` ≤ `MaxProbeInterval` <
`HoldLimit`).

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
- **It is the trial message and its write fails.** It is not settled. It goes back to the gate,
  still locked and at the head of its session, and is the next trial message until its cumulative
  `HoldLimit` expires, when it is abandoned to the head of its session. Order is kept, and no
  delivery is spent before that abandon.
- **It is the trial message and it exits another way** (cancellation, unexpected exception,
  rejection, stale-outcome skip). It is settled exactly as that path settles it today, the lease
  releases the trial, and the pause returns to Open.
- **The abandon itself fails** (lost session lock). Service Bus returns the message to the head
  of its session by itself, as `MessageContext.Abandon` already documents. Same position as above.
- **The message is waiting at the gate.** See Mechanism: it is held, abandoned when `HoldLimit`
  expires, or left unsettled on cancellation; it stays at the head of its session in all three
  cases.

A message whose `StoreMessage` succeeded but whose `UpdateState` failed is redelivered with the
same `MessageId`. The history write is repeated for that `MessageId` and the outcome write is
guarded by the stale-write check (`StaleWriteGuard`), as for any redelivery today. The retry audit is written
only after both succeed, so it is not duplicated.

## Operator view

Metrics, on the existing `NimBusMeters.Resolver` meter:

| Name | Kind | Tags | Meaning |
| --- | --- | --- | --- |
| `nimbus.resolver.store_pause.state` | observable gauge | none (one series per process) | 1 while the pause is Open or in Trial, 0 while Closed. **This marks the paused state.** |
| `nimbus.resolver.store_pause.transitions` | counter | `nimbus.store_pause.to` = `open`, `trial` or `closed` | One per transition. |
| `nimbus.resolver.store_pause.trials` | counter | `nimbus.store_pause.trial_outcome` = `success`, `failure` or `released` | One per trial lease. |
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
| Information | `Resolver: Store probe succeeded; admitting one trial message.` |
| Warning | `Resolver: Store pause trial failed ({Reason}); paused again, next probe in {ProbeInterval}.` |
| Warning | `Resolver: Store pause trial released without a store result; paused again, next probe in {ProbeInterval}.` |
| Information | `Resolver: Store pause closed after a successful trial. Paused for {PausedSeconds}s.` |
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
its liveness probe. Showing the pause would need a store-independent channel (a capacity table
outside the message store is one), which is not built.

## Follow-up tasks

Each task is one pull request, in this order. None pauses subscriber endpoints or changes 2a or 2b.

1. **Store pause state, options, probe and metrics.**
   Files: new `src/NimBus.Resolver/StorePause/ResolverStorePause.cs`,
   `ResolverStorePauseOptions.cs`, `ResolverStorePauseProbeService.cs`,
   `StorePauseGateResult.cs`, `StorePauseTrialLease.cs`;
   `src/NimBus.Core/Diagnostics/NimBusMeters.cs` (the five `store_pause` instruments);
   `src/NimBus.Resolver/ServiceExtensions.cs` (register the singleton, bind `Resolver:StorePause`,
   add the probe service). Not yet wired into message handling.
   Tests (`tests/NimBus.Resolver.Tests`, new `ResolverStorePauseTests` and
   `ResolverStorePauseProbeServiceTests`, `FakeTimeProvider`): five consecutive failures open the
   pause and four do not; a recorded path success resets the count, and alternating
   "write succeeded" and failure on one message without a path success does not; a successful
   probe moves Open to Trial, not to Closed; in Trial exactly one waiter gets a `Trial` result
   with a lease, the one with the earliest hold start, and the others stay blocked; a waiter that
   re-enters with an earlier hold start than the others gets the next lease; `lease.Succeeded()`
   closes the pause and returns `Closed` to all waiters; `lease.Failed(reason)` returns to Open and
   doubles the probe interval up to `MaxProbeInterval`; disposing an unresolved lease returns to
   Open, resumes probing at the current interval without doubling, and counts `released`; a
   lease resolved twice, or disposed after being resolved, changes nothing further; while Open or
   in Trial, failures and successes reported without the lease change neither the state nor the
   interval; closing resets the interval; a failed probe does not double it;
   `WaitUntilClosedAsync` returns `Closed` on close and `TimedOut` at `remaining`, and throws on
   cancellation; a probe that times out after `ProbeTimeout` keeps the pause Open and counts
   `timeout`; no probe runs while Closed or while a lease is outstanding; invalid options fail
   validation; the gauge reports 1 while Open or in Trial and 0 while Closed (asserted with a
   `MeterListener`).

2. **Wire the pause into `ResolverService`.**
   Files: `src/NimBus.Resolver/Services/ResolverService.cs` (gate loop at the start of `Handle`
   with the cumulative hold deadline; record failures at the three catch sites and one path
   success at the success points named in Open and close conditions, through the lease when the
   invocation holds one; abandon with `RetryAction.Paused` when Open; send a failed trial
   message back to the gate instead of settling it; dispose the lease on every exit; the two
   `ResolverService` log lines); `src/NimBus.Core/Diagnostics/RetryAction.cs`
   (`Paused`); `src/NimBus.Resolver/ServiceExtensions.cs` (pass the pause and the registered `TimeProvider` to the constructor).
   Tests (`tests/NimBus.Resolver.Tests`, new `ResolverStorePauseHandlingTests`): with the pause
   open a message waits at the gate and is handled once it closes; at `HoldLimit` it is abandoned,
   not completed, rescheduled or dead-lettered; the failure that opens the pause abandons instead
   of calling `ScheduleRedelivery`; a failure below the threshold still takes the 2a/2b path;
   with `StoreMessage` succeeding and `UpdateState` failing on every message, the fifth message
   opens the pause; a trial message whose write fails is neither completed, abandoned nor
   rescheduled and is handled again on the next trial, and one whose writes succeed closes the
   pause; a trial message that fails across several trials (`FakeTimeProvider`, probe interval
   doubling) is abandoned once the total time since the invocation started reaches `HoldLimit`,
   not `HoldLimit` after its last return to the gate; a trial invocation that ends in
   `OperationCanceledException`, an unexpected exception, a source-mismatch rejection or a
   stale-outcome skip releases the trial (pause back to Open, probe resumes) instead of leaving it
   in Trial; a message already in flight when the pause opened whose store call fails during a
   trial is abandoned with `paused` and does not end the trial, and one whose writes succeed does
   not close the pause;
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
   `src/NimBus.Resolver.Host/Program.cs` (pass it to `NimBusReceiverHostedService`; set
   `MaxAutoLockRenewalDuration` to 30 minutes);
   `tests/NimBus.ServiceBusEmulator.Tests/NimBus.ServiceBusEmulator.Tests.csproj` (reference
   `NimBus.Resolver`).
   Tests: `tests/NimBus.Resolver.Tests/StorePauseCircuitBreakerTests` asserts the mapping table
   in Mechanism (Closed, Open before any trial, Trial as `HalfOpen`, a failed trial reporting no
   transition) and that `WaitForStateChangeAsync` completes on the next reported transition after
   it is armed. An emulator test in `tests/NimBus.ServiceBusEmulator.Tests` runs
   `NimBusReceiverHostedService` with the adapter, `ResolverService` and an in-memory store that
   fails on demand, with `ConsecutiveFailureThreshold = 1` so that E1's failure is the one that
   opens the pause and nothing takes the 2a/2b reschedule path. With E1, E2 and E3 in one session
   and the store failing, it asserts the pause opens, the processor stops receiving, E2 and E3
   stay in the subscription, and nothing is dead-lettered or scheduled. It then lets the probe
   succeed while writes still fail and asserts one trial fails, the pause reopens and E1 is still
   not completed. Once writes recover it asserts the store records E1, E2, E3 in that order.

5. **Operator documentation.**
   Files: `docs/slos.md` (the paused-state signal and a suggested alert next to the existing
   `nimbus.resolver.store_retry` guidance); `docs/error-handling.md` (how the Resolver behaves
   during a store outage, the delivery budget on each host, and the onset limitation).
   Tests: none; `npm --prefix website ci && npm --prefix website run build` passes.
