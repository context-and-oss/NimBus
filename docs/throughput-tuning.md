# Throughput Tuning

Which Azure Service Bus and NimBus parameters actually control throughput, what
NimBus sets today, and what to set them to for different workload shapes.

Read this when an endpoint is falling behind, when you are sizing a new adapter,
or before upgrading a namespace tier in the hope that it helps (often it does
not — the ceiling is usually client-side concurrency or session-key design).

- [The four layers](#the-four-layers)
- [What NimBus sets today](#what-nimbus-sets-today)
- [Layer 1 — Consumer concurrency](#layer-1--consumer-concurrency)
- [Layer 2 — Publisher](#layer-2--publisher)
- [Layer 3 — Entity and topology](#layer-3--entity-and-topology)
- [Layer 4 — Namespace tier](#layer-4--namespace-tier)
- [Workload profiles](#workload-profiles)
- [A tuning procedure that works](#a-tuning-procedure-that-works)
- [Symptoms and their causes](#symptoms-and-their-causes)
- [Full parameter reference](#full-parameter-reference)

---

## The four layers

Throughput is bounded by the *lowest* of these. Tune in this order — the cheap
layers are also the ones that usually bind.

| Layer | Dial | Change cost |
| --- | --- | --- |
| 1. Consumer concurrency | `MaxConcurrentSessions`, prefetch, replica count | Config / restart |
| 2. Publisher | Batching, client reuse, outbox dispatch rate | Code |
| 3. Entity + topology | Session-key cardinality, lock duration, filter type, partitioning | Re-provision (some are create-time only) |
| 4. Namespace tier | Standard → Premium, Messaging Units | Cost + migration |

The single most common real ceiling in NimBus is **session-key cardinality**,
not any of the numbers below. See
[Session cardinality is the real ceiling](#session-cardinality-is-the-real-ceiling).

---

## What NimBus sets today

### Consumer (Worker receiver)

`NimBusReceiverHostedService` builds a `ServiceBusSessionProcessor` from
[`NimBusReceiverOptions`](../src/NimBus.SDK/Hosting/NimBusReceiverOptions.cs):

| Setting | NimBus value | Notes |
| --- | --- | --- |
| `MaxConcurrentSessions` | `8` | The main throughput dial. Configurable. |
| `MaxAutoLockRenewalDuration` | `5 min` | Configurable. |
| `SessionIdleTimeout` | `1 s` | Configurable. Raise it only for [long-lived sessions](#sessionidletimeout). |
| `AutoCompleteMessages` | `false` | Fixed — NimBus settles explicitly. |
| `MaxConcurrentCallsPerSession` | *not set* → **1** | Deliberate: it is what makes per-session ordering hold ([ADR-001](adr/001-session-based-ordering.md)). Do not raise it. |
| `PrefetchCount` | `0` | Configurable. Opt-in — off by default because prefetch hurts slow-handler workloads. |

### Consumer (Azure Functions)

Concurrency comes from `host.json`, not from NimBus — see
[azure-functions-hosting.md](azure-functions-hosting.md). The same dials are
available there under different names: `maxConcurrentSessions`,
`prefetchCount`, `sessionIdleTimeout`, `maxAutoLockRenewalDuration`.

### Deferred processor

[`DeferredMessageProcessorHostedServiceOptions`](../src/NimBus.SDK/Hosting/DeferredMessageProcessorHostedServiceOptions.cs)
pins `MaxConcurrentCalls = 1`. That is the replay path's *only* ordering
mechanism. Raising it trades ordered replay for throughput — a real option for
endpoints that do not need ordered replay, but make it a conscious decision.

#### Hosting it yourself

`AddNimBusDeferredProcessorHostedService` registers one deferred processor per
process. A host that runs several endpoints in one process (the WebApp traffic
simulator does) can construct `DeferredMessageProcessorHostedService` directly,
one instance per endpoint, and call `StartAsync` / `StopAsync` itself:

```csharp
var deferred = new DeferredMessageProcessorHostedService(
    serviceBusClient,
    new DeferredMessageProcessor(serviceBusClient),
    new DeferredMessageProcessorHostedServiceOptions(TopicName: endpoint, SubscriptionName: "deferredprocessor"),
    loggerFactory.CreateLogger<DeferredMessageProcessorHostedService>());
await deferred.StartAsync(cancellationToken);
```

The constructor rejects a blank topic or subscription and a
`MaxConcurrentCalls` below 1. Leave `MaxConcurrentCalls` at 1 unless the
endpoint tolerates out-of-order replay: the trigger subscription is
non-session, so single concurrency is its only ordering mechanism.

### Topology (`ServiceBusTopologyProvisioner`)

| Entity | Setting | Value |
| --- | --- | --- |
| Topic | `SupportOrdering` | `true` |
| Topic | `EnableBatchedOperations` | `true` |
| Topic | `MaxSizeInMegabytes` | `5120` (omitted on the emulator) |
| Topic | `DuplicateDetectionHistoryTimeWindow` | `10 min` — **inert**: `RequiresDuplicateDetection` is never set, so duplicate detection is off. No write-path cost, and no dedup either. Idempotent handlers or the [inbox pattern](inbox-pattern.md) remain your dedup story. **Leave it off**: a rescheduled or replayed copy keeps its original `MessageId`, and the broker would drop it. Check brownfield namespaces before deploying ([Prerequisites](deployment.md#prerequisites-all-paths)). |
| Subscription | `MaxDeliveryCount` | `10` — keep it: NimBus counts transient retries against its own fixed limit of 10 ([Lock duration and max delivery count](#lock-duration-and-max-delivery-count)) |
| Subscription | `LockDuration` | `30 s` — no NimBus option; change it on the subscription ([Lock duration and max delivery count](#lock-duration-and-max-delivery-count)) |
| Subscription | `EnableBatchedOperations` | `true` |
| Subscription | `EnableDeadLetteringOnFilterEvaluationExceptions` | `true` |
| Subscription | `RequiresSession` | Per endpoint definition |
| Topic | `EnablePartitioning` | **Never set** → non-partitioned |

Topics are created **non-partitioned**. On Standard that caps a single topic at
one broker's throughput. Partitioning is create-time only, so a partitioned
topic means a new entity, not an update.

### Client options

NimBus does **not** construct the `ServiceBusClient` for adapters — your host
registers it (`AddNimBusPublisher`/`AddNimBusReceiver` resolve it from DI). So
`ServiceBusClientOptions` — `TransportType`, `RetryOptions.TryTimeout`,
`MaxRetries`, `Mode` — are entirely yours to set, and default if you don't.

---

## Layer 1 — Consumer concurrency

### `MaxConcurrentSessions` (Worker) / `maxConcurrentSessions` (Functions)

The number of *sessions* processed in parallel per host. Per-session ordering is
untouched; this only widens parallelism *across* sessions.

Starting point: `MaxConcurrentSessions ≈ target messages/sec × average handler
seconds`, then round up ~50% for headroom. A handler averaging 200 ms that must
sustain 100 msg/s needs ~20 concurrent sessions.

That holds when sessions stay busy: each slot moves straight to the next
message of its session. When most sessions hold one message, as they do when
events have no session key, a slot is also held for `SessionIdleTimeout` after
each message, so use `target messages/sec × (average handler seconds +
SessionIdleTimeout)`. The same 100 msg/s then needs ~120 sessions at the 1 s
default, before headroom, and ~3,000 with a 30 s `SessionIdleTimeout`.

Raise it until one of these binds, then stop:

- host CPU > ~70%
- the downstream dependency (SQL, ERP API) starts throttling or its p95 climbs
- distinct active sessions run out — the hard ceiling below

```csharp
builder.Services.AddNimBusReceiver(opts =>
{
    opts.TopicName = "CrmEndpoint";
    opts.SubscriptionName = "CrmEndpoint";
    opts.MaxConcurrentSessions = 32;
    opts.MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(5);
});
```

### Session cardinality is the real ceiling

Effective parallelism is `min(MaxConcurrentSessions, distinct active session
IDs)`. `MaxConcurrentSessions = 200` against three session IDs gives you
**three** concurrent messages, and no amount of scale-out or tier upgrade
changes that.

Design the session key for the *narrowest* scope that still preserves the
ordering you actually need:

| Session key | Cardinality | Use when |
| --- | --- | --- |
| Per aggregate/entity (`customerId`, `orderId`) | High — good | The default. Ordering matters per entity, not globally. |
| Per tenant | Medium — often too low | A big tenant becomes a serial hot spot. |
| Per endpoint / constant | 1 — a serial pipe | Only when the endpoint genuinely must be strictly serial. |

A hot session (one entity producing a large share of traffic) serializes that
share regardless of every other setting. Look for it before touching any dial.

### `SessionIdleTimeout`

How long a receiver holds a drained session before it releases it and takes
another. A slot held on a drained session processes nothing, so with short
sessions a receiver handles about `MaxConcurrentSessions / (handler time +
SessionIdleTimeout)` messages per second. Most NimBus sessions are short: an
event without a session key gets a session of its own. The default is therefore
1 s: with a fast handler, 8 sessions come to about 7 messages per second, against
roughly 0.3 at 30 s. Raise it, to 30 s for example, only for long-lived sessions
that often stay drained longer than the timeout before their next message, so the
receiver does not keep accepting the same session again.

A short timeout costs session accepts. With a backlog, slots rotate faster, so the
receiver accepts more sessions per second. The timeout counts from the moment the
receiver has handled the last waiting message. If no new message arrives before it
ends, the session is released, and its next message needs a new accept. Every
accept is a call to Service Bus, and the Standard tier bills by operations and
[throttles under load](#layer-4--namespace-tier). After shortening the timeout,
watch the namespace's operations and [throttled requests](#what-to-watch), and
whether the systems behind the handler keep up with the higher rate.

### `MaxAutoLockRenewalDuration`

Not a throughput dial — it prevents lock loss from causing redelivery. Set above
your p99 handler duration (including retries within the handler). Too low and
slow messages get reprocessed, which costs throughput indirectly.

This, not `LockDuration`, is the setting for slow handlers: the receiver renews
the lock while the handler runs, for up to this long.

| p99 handler time | `MaxAutoLockRenewalDuration` |
| --- | --- |
| Under 1 min | `5 min` (default) |
| 1–5 min | `10 min` |
| Longer | Don't hold a session lock that long: hand the work off with [`MarkPendingHandoff`](adr/012-pending-handoff.md) and settle it when the external system finishes |

On Azure Functions the same setting is `maxAutoLockRenewalDuration` in `host.json`.

### Prefetch

Prefetch pulls messages into memory ahead of processing, removing a broker
round-trip per message. It is the biggest single win for small, fast messages.
It defaults to `0` (off) on both hosts, because on the wrong workload it makes
throughput *worse* — see the lock caveat below.

```csharp
builder.Services.AddNimBusReceiver(opts =>
{
    opts.TopicName = "CrmEndpoint";
    opts.SubscriptionName = "CrmEndpoint";
    opts.MaxConcurrentSessions = 32;
    opts.PrefetchCount = 320;   // ~10x concurrency; fast handlers only
});
```

- Starting point: `PrefetchCount ≈ concurrency × 10–20`, or roughly the number
  of messages consumed in 2–3 × average handler time.
- Set **0** when handlers are slow (> ~1 s). Prefetched messages hold locks and
  their lock timers run while queued locally, so with slow handlers they expire
  and get redelivered — prefetch makes throughput *worse*.
- Set 0 when messages are large; prefetch multiplies memory.

Because prefetch interacts with lock expiry, raise `MaxAutoLockRenewalDuration`
with it, and watch redelivery
(`nimbus.message.received` climbing faster than `nimbus.message.processed`)
after the change. The effective value is logged at receiver startup.

### Scale out vs scale up

One process with 200 concurrent sessions and one CPU core is worse than four
processes with 50 each. Raise concurrency until CPU is the limit, then add
replicas. Both scale the same session pool — sessions are distributed across
competing receivers automatically.

Share **one** `ServiceBusClient` per namespace across all senders, receivers,
and processors in the host. The client multiplexes over one AMQP connection;
constructing several multiplies connections without adding throughput.

---

## Layer 2 — Publisher

- **Batch.** `ISender.Send(IEnumerable<IMessage>)` sends in one call, which is
  worth roughly 5–10× over per-message sends on send-heavy paths. Caveat: NimBus
  passes the whole list to `SendMessagesAsync` without size-chunking
  ([`Sender.cs`](../src/NimBus.ServiceBus/Sender.cs)), so the Service Bus SDK
  throws if the batch exceeds the entity's max message size. Chunk large sets
  yourself (~100 messages, or below 256 KB Standard / 100 MB Premium total).
- **Reuse the client and sender.** Senders are cached per entity; do not create
  one per publish.
- **Payload size dominates.** Above a few hundred KB, use a claim-check (blob
  reference in the message) instead of an inline payload.
- **Outbox.** The [outbox](building-adapters.md) trades publish latency for
  atomicity. `AddNimBusOutboxDispatcher(pollingInterval, batchSize)` defaults to
  **1 s / 100**. The dispatcher drains greedily — a full batch re-polls
  immediately without waiting
  ([`OutboxDispatcherHostedService.cs:46`](../src/NimBus.SDK/Hosting/OutboxDispatcherHostedService.cs)) —
  so the interval only governs *idle* latency, not sustained rate. Raise
  `batchSize` (250–500) for high-volume publishing; lower `pollingInterval`
  (200–500 ms) only if publish latency at low volume matters, and note it costs
  a store query per tick.
  With a claiming outbox (SQL Server) and the Service Bus sender, each session's
  consecutive rows for one destination go out as one `ServiceBusMessageBatch`
  with one checkpoint. Other destinations in between, scheduled rows, and the
  broker's batch size limit split into further batches, as do rows spread over
  many sessions. The harness in
  [`OutboxDispatchThroughputBenchmark.cs`](../tests/NimBus.Core.Tests/OutboxDispatchThroughputBenchmark.cs)
  counts calls for one destination and an unlimited-capacity batch across 100
  and 1,000 rows over 1, 10 and 100 sessions (both interleaved and contiguous
  layouts for 1,000 rows / 100 sessions) and compares per-row and batched
  dispatch:

  ```bash
  # Fast call-count checks (default, no simulated waits in the matrix)
  dotnet test tests/NimBus.Core.Tests -c Release --filter "FullyQualifiedName~OutboxDispatchThroughputBenchmark" --logger "console;verbosity=detailed"

  # Timed matrix run by hand (assumed 5 ms per broker send, 2 ms per store call)
  NIMBUS_OUTBOX_BENCH_TIMED=1 dotnet test tests/NimBus.Core.Tests -c Release --filter "FullyQualifiedName~Batched_dispatch_across_many_sessions" --logger "console;verbosity=detailed"
  ```

  Under that single-destination, unlimited-batch setup at `batchSize = 100`
  with **assumed** per-call delays of 5 ms per broker send and 2 ms per
  database call (not measured from live Service Bus or SQL Server), 100 rows
  across 100 sessions take 1 claim, 100 sends and 100 confirmations (702 ms
  computed), while 1,000 rows across 100 sessions take 10 claims, 1,000 sends
  and 1,000 confirmations when sessions are interleaved (7,020 ms computed)
  versus 10 claims, 100 sends and 100 confirmations when each session's rows
  are contiguous (720 ms computed).

---

## Layer 3 — Entity and topology

| Parameter | Effect | Guidance |
| --- | --- | --- |
| `LockDuration` (30 s) | Too short and renewals can't keep up → locks expire mid-handler → redelivery. Too long and a crashed receiver's sessions stay locked until it expires. | Keep 30 s; slow handlers need `MaxAutoLockRenewalDuration`, not a longer lock. See [below](#lock-duration-and-max-delivery-count). |
| `MaxDeliveryCount` (10) | Every abandoned or lock-expired delivery spends one; at the limit the message is dead-lettered | Keep 10. NimBus's own retry handling assumes it. See [below](#lock-duration-and-max-delivery-count). |
| Filter type | SQL filters are evaluated per message per subscription and cost real CPU | Prefer correlation filters where the routing is an equality match — dramatically cheaper at high volume. |
| `EnablePartitioning` | Spreads one entity across brokers — the main way to lift a *single topic's* ceiling | Create-time only, and not set by the NimBus provisioner. On Premium, use namespace partitions instead. |
| `RequiresDuplicateDetection` | A write-path index on every send | Off today. Leave it off; dedup on the consumer side with the [inbox](inbox-pattern.md). |
| `ForwardTo` (auto-forward) | Each hop adds latency and an operation | Fine for the NimBus handoff paths; avoid deep chains on hot paths. |
| Subscription count per topic | Every subscription gets a copy — throughput cost is per subscription | Fan-out multiplies broker work; watch it when adding subscribers to a hot topic. |

### Lock duration and max delivery count

Both are properties of the subscription. NimBus creates every subscription with
a `LockDuration` of 30 s and a `MaxDeliveryCount` of 10, and has no option for
either.

#### `LockDuration`

When a receiver accepts a session, Service Bus locks it to that receiver for the
lock duration, so no other receiver gets the session's messages. That is what
keeps them in order. On a non-session subscription, such as the deferred
processor's, each message is locked on its own. The receiver renews the lock
while the handler runs, up to `MaxAutoLockRenewalDuration`, so the lock duration
only has to cover the gap between renewals, not the whole handler.

A longer lock has a cost. When a receiver dies (a crash, a scale-in, a
deployment that doesn't shut down cleanly), its sessions stay locked until the
lock expires, and every event queued behind them waits. With 30 s another
receiver takes over quickly; with 5 min the session stalls for up to 5 minutes.

| Situation | `LockDuration` |
| --- | --- |
| Normal adapters, fast or slow handlers | `30 s` (default) |
| Redeliveries with no handler error, on a host whose renewals fail (unreliable network, long GC or CPU stalls) | `1–2 min` |
| A handler that blocks its thread for minutes, so renewals can't run | Up to `5 min`, the Service Bus maximum, while you fix the handler |

#### `MaxDeliveryCount`

Service Bus counts every delivery that isn't settled: an abandon after a
`TransientException`, and an expired lock. At the limit it dead-letters the
message with the reason `MaxDeliveryCountExceeded`. An ordinary handler
exception does not spend deliveries: NimBus completes the message, records it as
`Failed` and schedules a `RetryRequest` if a retry policy matches
([error-handling.md](error-handling.md)).

**Keep it at 10.** NimBus recognises a message's last delivery by comparing its
delivery count with its own fixed limit, `Constants.ServiceBusMaxDeliveryCount`
(10). On that delivery it settles the message itself: it releases a session
block the event holds, notifies the Resolver and dead-letters with the reason
`TransientRetriesExhausted` ([message-flows.md](message-flows.md#11-transient-failure--abandon--redeliver)).
The Resolver uses the same limit for its own subscriptions.

- **Lower** (say 3–5): Service Bus dead-letters with `MaxDeliveryCountExceeded`
  before NimBus reaches its last delivery. The Resolver is never told, so the
  event stays `Pending`, and a session block the event holds is never released.
- **Higher**: no effect. NimBus dead-letters on delivery 10 anyway.

To stop a poison message from spending all 10 deliveries, don't throw
`TransientException` for it: let it fail as an ordinary exception, or classify
it as `DeadLetter` or `Discard` with an `IFailureDispositionClassifier`.

#### Changing them

Change `LockDuration` on the subscription itself, in the Azure portal or with
the Azure CLI:

```bash
az servicebus topic subscription update \
  --resource-group <resource-group> --namespace-name <namespace> \
  --topic-name <endpoint> --name <subscription> \
  --lock-duration PT1M
```

`nb topology apply` leaves the lock duration and max delivery count of an
existing subscription alone, so the change survives later applies. It does not
survive anything that deletes and recreates the subscription, which creates it
with 30 s and 10 again:

- the WebApp endpoint purge (`POST /api/v1/endpoint/{endpointName}/purge`);
- `nb topology apply --recreate-subscription`, when it recreates a subscription
  to change its session setting.

---

## Layer 4 — Namespace tier

- **Standard** shares throughput across tenants and *will* throttle under load —
  the signal is `ServiceBusFailureReason.ServiceBusy` / HTTP 503 with retries in
  the client. No client-side setting fixes sustained throttling.
- **Premium** gives dedicated Messaging Units (1/2/4/8/16), predictable latency,
  no throttling, and a 100 MB message limit. This is the fix for a genuinely
  throughput-bound namespace, and the only tier worth benchmarking against.
- Premium scales two ways: **Messaging Units** (vertical) and **namespace
  partitions** (horizontal, set at namespace creation).
- Geo-replication and zone redundancy add resilience, not throughput.

The NimBus topology is tier-agnostic
([azure-requirements.md](azure-requirements.md)) — moving to Premium needs no
code change.

---

## Workload profiles

Starting points, not benchmarks. Measure, then adjust — see
[the tuning procedure](#a-tuning-procedure-that-works).

### A. High-volume ingest — fast handler, ordering per entity

Telemetry, change feeds, IoT-shaped events. Handler < 50 ms, small payloads,
high session cardinality.

| Parameter | Value |
| --- | --- |
| `MaxConcurrentSessions` | 100–200 (Functions), 64–128 (Worker) |
| `PrefetchCount` | 200–500 |
| `SessionIdleTimeout` | 1 s |
| `LockDuration` | 30 s (default) |
| `MaxAutoLockRenewalDuration` | 1–2 min |
| `MaxDeliveryCount` | 10 (default) — classify poison data as permanent instead of lowering it |
| Session key | Per entity — cardinality in the thousands |
| Tier | Premium; partition the topic if a single topic saturates |
| Scale | 3+ replicas, then widen concurrency |

### B. Ordered business events — the typical NimBus adapter

CRM/ERP integration, handler 100–500 ms, moderate volume, ordering matters per
customer/order.

| Parameter | Value |
| --- | --- |
| `MaxConcurrentSessions` | 16–32 |
| `PrefetchCount` | 0–50 |
| `SessionIdleTimeout` | 1 s (default) when most sessions hold one message; about 30 s for long-lived ones |
| `LockDuration` | 30 s (default) |
| `MaxAutoLockRenewalDuration` | 5 min (default) |
| `MaxDeliveryCount` | 10 (default) |
| Session key | Per aggregate |
| Tier | Standard is usually fine; Premium for predictable latency |
| Scale | 2 replicas for availability; widen concurrency first |

This is what the NimBus defaults (`8`) target, conservatively. `16–32` is the
usual first move for a busy adapter.

### C. Slow external I/O — rate-limited upstream

ERP APIs, SOAP endpoints, anything where the handler waits seconds and the
downstream has its own quota.

| Parameter | Value |
| --- | --- |
| `MaxConcurrentSessions` | 4–16 — **match the upstream's concurrency budget, not the bus's** |
| `PrefetchCount` | **0** — prefetched locks would expire while queued |
| `SessionIdleTimeout` | 30–60 s |
| `LockDuration` | 30 s (default) — lock renewal covers the slow handler |
| `MaxAutoLockRenewalDuration` | 10+ min (above p99 handler time) |
| `MaxDeliveryCount` | 10 (default) — classify permanent failures instead of lowering it |
| Tier | Not the bottleneck — do not upgrade for this |
| Scale | Do not scale out past the upstream's limit; queue depth is the buffer, that is the point |

Here the bus is deliberately *not* the constraint. Adding concurrency converts a
healthy backlog into upstream 429s and retry storms. A custom throttling
[pipeline behavior](pipeline-middleware.md) is a better lever than a bigger
concurrency number.

**The Resolver is profile C.** Its limit is the Cosmos RU budget, not the bus:
every event produces two Resolver messages (the request copy and the response),
and each ends in Cosmos writes. It ships at `maxConcurrentSessions = 16` (a
template-owned app setting in `deploy/bicep/deploy.core.bicep`, tunable with
`nb setup --resolver-max-sessions`) and `prefetchCount = 0` in `host.json`.
It deliberately uses a 1 s `SessionIdleTimeout` instead of profile C's 30–60 s:
the Resolver sees thousands of per-aggregate sessions, and a session slot is
held for handler time plus idle timeout per message, so its throughput ceiling
is roughly `sessions × instances / (t_handler + idle)`. With a 30 s idle timeout
that ceiling collapses to a fraction of a message per second per slot; with 1 s
the slot rotates to the next waiting session almost immediately. The Resolver worker
(`nimbus-resolver`, which local Aspire stacks run) uses the same 16 sessions and
1 s, tunable with `Resolver:MaxConcurrentSessions` and `Resolver:SessionIdleTimeout`.

### D. Low-volume control plane — latency-sensitive

Commands, request/reply, admin operations. A few messages per second, latency
visible to a user.

| Parameter | Value |
| --- | --- |
| `MaxConcurrentSessions` | 4–8 (default is fine) |
| `PrefetchCount` | 0 — with low volume it adds latency, not throughput |
| `SessionIdleTimeout` | 1 s — fast rotation keeps time-to-first-message low |
| `RetryOptions.TryTimeout` | 10–20 s instead of the 60 s default, so a wedged operation fails fast |
| Tier | Premium if p99 latency is a requirement — Standard's tail is noisy |
| Scale | 2 replicas for availability |

Note: request/reply creates and disposes a session receiver per request and is
not built for high throughput ([sdk-api-reference.md](sdk-api-reference.md)).

### E. Backfill / replay bursts

Migrations, catch-up after an outage, bulk resubmit from the WebApp.

| Parameter | Value |
| --- | --- |
| `MaxConcurrentSessions` | Temporarily 2–4× the steady-state value |
| `PrefetchCount` | High (500+) — replay is the ideal prefetch case |
| `MaxDeliveryCount` | Keep default; a backfill hitting poison data should DLQ, not spin |
| Deferred processor `MaxConcurrentCalls` | Consider > 1 **only if** ordered replay is not required |
| Publisher | Always batch — this is where chunked batch sends pay off most |
| Outbox `batchSize` | 250–500 if the backfill publishes through the outbox |
| Scale | Scale out for the duration, then scale back |

Run backfills on a dedicated endpoint or replica set when possible, so the burst
does not starve steady-state traffic sharing the same session pool.

### F. Fan-out — one topic, many subscriptions

| Parameter | Value |
| --- | --- |
| Filters | Correlation filters, not SQL, on every subscription |
| Subscriptions | Every subscription is a full copy — cost scales linearly |
| Tier | Premium once a hot topic exceeds ~10 subscriptions at volume |
| Per-subscriber concurrency | Tune independently; slow subscribers must not dictate fast ones |

Slow subscribers do not block fast ones, but they do accumulate backlog on their
own subscription and contribute to topic size. Watch per-subscription depth, not
just topic depth.

---

## A tuning procedure that works

1. **Measure first.** Get the baseline: messages/sec, handler p50/p95/p99,
   backlog growth rate, active session count.
2. **Find the binding constraint.** Handler duration? Downstream latency?
   Session cardinality? Broker throttling? Only one of them is binding — the
   others are noise.
3. **Change one dial.** Concurrency first; it is free and reversible.
4. **Re-measure for at least 10 minutes** under representative load. Short runs
   measure warm-up, not throughput.
5. **Stop when the next constraint appears.** Over-tuning past the downstream's
   capacity converts a queue into a retry storm.

### What to watch

NimBus emits these OpenTelemetry meters
([`NimBusMeters.cs`](../src/NimBus.Core/Diagnostics/NimBusMeters.cs), see
[testing.md](testing.md) for wiring):

| Metric | Reads as |
| --- | --- |
| `nimbus.message.process.duration` | Handler cost — the input to every concurrency calculation |
| `nimbus.message.queue_wait` | Time in the broker before consumer entry. **Rising = under-provisioned consumers.** The clearest under-capacity signal. |
| `nimbus.message.e2e_latency` | What the business actually experiences |
| `nimbus.message.received` vs `nimbus.message.processed` | Divergence = in-flight backlog building |
| `nimbus.message.processed` by `nimbus.outcome` | How deliveries settled: `completed`, `duplicate`, `deferred`, `failed`, `abandoned` or `dead_lettered`. Failures the handler settles itself are no longer counted as `completed`, so alert on the failure outcomes. |
| `nimbus.message.publish.duration` | Publish-side cost; spikes here mean broker throttling |
| `nimbus.outbox.dispatch.duration` | Outbox dispatcher keeping up or not |

Alongside them, from Azure Monitor on the namespace: **active message count**
(backlog), **throttled requests** (tier ceiling), **server errors**, and
**CPU/memory** on Premium namespaces.

---

## Symptoms and their causes

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| Backlog grows, host CPU low, downstream idle | Session cardinality too low, or a hot session | Re-key sessions to a narrower scope |
| Backlog grows, `MaxConcurrentSessions` already high | Handler is slow, or upstream throttles | Profile the handler; do not raise concurrency |
| Messages redelivered without handler errors | Lock expiry — slow handlers, or prefetch holding locks | Raise `MaxAutoLockRenewalDuration` above p99 handler time; drop prefetch to 0; raise `LockDuration` only if renewals themselves fail |
| `ServiceBusBusy` / 503 on send | Standard tier throttling | Batch sends; move to Premium |
| Throughput does not improve after scaling out | Session pool exhausted, or downstream is the limit | Check distinct active sessions; check downstream p95 |
| Worker "processes one message at a time" | `MaxConcurrentSessions = 1`, or a single session ID | Both are worth checking — the second is more common |
| DLQ fills during a load spike | `MaxDeliveryCount` exhausted by lock expiry, not by real failures | Fix the lock expiry first (renewal, prefetch); keep `MaxDeliveryCount` at 10 |
| Sessions stall for minutes after a crash, scale-in or deployment | A long `LockDuration`: the dead receiver's sessions stay locked until it expires | Bring `LockDuration` back toward 30 s |
| Latency fine at low volume, terrible at high | Prefetch 0 with small fast messages, or SQL filters at volume | Add prefetch; convert filters to correlation |

---

## Full parameter reference

| Parameter | Where | Default | NimBus | Throughput impact |
| --- | --- | --- | --- | --- |
| `MaxConcurrentSessions` | `NimBusReceiverOptions` / `host.json` | 8 (NimBus) | Configurable | **High** — primary dial |
| `MaxConcurrentCallsPerSession` | Processor options | 1 | Fixed at 1 | High, but breaks ordering |
| `PrefetchCount` | `NimBusReceiverOptions` / `host.json` | 0 | Configurable | **High** for small fast messages |
| `SessionIdleTimeout` | `NimBusReceiverOptions` / `host.json` | 1 s (NimBus) | Configurable | **High** with short sessions — a drained session holds its slot this long |
| `MaxAutoLockRenewalDuration` | `NimBusReceiverOptions` | 5 min | Configurable | Indirect — prevents redelivery |
| Replica count | Host platform | — | — | **High** — horizontal |
| Batch send | `ISender.Send(IEnumerable<>)` | — | Available, unchunked | **High** on send-heavy paths |
| `TransportType` | `ServiceBusClientOptions` | AmqpTcp | Host's choice | Medium — keep AmqpTcp |
| `RetryOptions.TryTimeout` | `ServiceBusClientOptions` | 60 s | Host's choice | Medium — tail latency |
| `LockDuration` | Subscription | 30 s (NimBus) | Set at creation; change on the subscription | Indirect — redelivery |
| `MaxDeliveryCount` | Subscription | 10 (NimBus) | Keep at 10 — must match `Constants.ServiceBusMaxDeliveryCount` | Indirect — wasted capacity |
| Filter type | Subscription rules | SQL | Platform definition | Medium at volume |
| `EnablePartitioning` | Topic (create-time) | off | Not set | **High** for a single hot topic |
| `RequiresDuplicateDetection` | Topic (create-time) | off | Not set | Negative if enabled |
| Session key design | Your event contract | — | — | **Highest** — the real ceiling |
| Tier / Messaging Units | Namespace | Standard | Deployment choice | **High** once throttled |
| Deferred `MaxConcurrentCalls` | Deferred processor options | 1 | Fixed at 1 by default | High for replay, breaks ordered replay |
| Outbox `batchSize` | `AddNimBusOutboxDispatcher` | 100 | Configurable | Medium — outbox publish rate |
| Outbox `pollingInterval` | `AddNimBusOutboxDispatcher` | 1 s | Configurable | Idle publish latency only (drains greedily) |

---

## Related

- [ADR-001 — Session-based ordering](adr/001-session-based-ordering.md) — why
  per-session concurrency is pinned at 1
- [Building Adapters](building-adapters.md) — receiver setup and the production
  checklist
- [Azure Functions Hosting](azure-functions-hosting.md) — `host.json`
  concurrency settings
- [Error Handling](error-handling.md) — failure classification, which keeps
  retries from eating throughput
- [Deferred Messages](deferred-messages.md) — session blocking and the replay
  path
- [Consumer Inbox](inbox-pattern.md) — deduplication without broker-side
  duplicate detection
- [Azure Requirements](azure-requirements.md) — tier and namespace inventory
