# Deferred Message Processing

This document explains how the platform preserves message ordering when a message fails, using Service Bus sessions and a deferred message subscription.

## Why Deferrals Exist

Service Bus **sessions** guarantee ordered delivery: messages within a session are processed one at a time, in order. When a message fails, all subsequent messages in that session must be held back — otherwise they'd be processed out of order or against stale state.

The deferral mechanism solves this by:
1. **Blocking** the session when a message fails
2. **Deferring** subsequent messages to a separate subscription
3. **Re-publishing** them in FIFO order once the blocking event is resolved

## Session State

Each Service Bus session maintains state (`SessionState` in `src/NimBus.ServiceBus/SessionState.cs`):

| Field | Purpose |
|-------|---------|
| `BlockedByEventId` | The EventId that caused the session to block (`null` = unblocked) |
| `BlockedByMessageId` | The source `MessageId` of the delivery that blocked the session; a successful resubmission records it in the [inbox](inbox-pattern.md#retries-resubmissions-and-deferred-replays) |
| `DeferredCount` | Number of messages in the deferred subscription |
| `NextDeferralSequence` | Counter for ordering deferred messages (FIFO) |
| `ReplayedThroughSequence` | The highest deferral sequence whose replay has reached the endpoint (see [New events wait for the replays](#new-events-wait-for-the-replays)) |
| `DrainRequestedForSequence`, `DrainRequestedAtUtc` | The pending drain request made by an event parked behind replays |
| `DeferredSequenceNumbers` | Legacy, in the stored JSON only: sequence numbers of messages [parked with the Service Bus defer API](#legacy-service-bus-deferral-removed-in-v400) |

## Message Flow Diagrams

### Normal Processing (Happy Path)

```mermaid
sequenceDiagram
    participant P as Publisher
    participant T as Service Bus Topic
    participant S as Subscriber
    participant R as Resolver
    participant DB as Message Store

    P->>T: EventRequest (Session X)
    T->>S: Deliver to session
    S->>S: HandleEventContent()
    S->>R: ResolutionResponse
    R->>DB: Store as Completed
    S->>T: Complete message
```

### Failure and Deferral

```mermaid
sequenceDiagram
    participant T as Service Bus Topic
    participant S as Subscriber (Session X)
    participant D as Deferred Subscription
    participant R as Resolver
    participant DB as Message Store

    Note over S: Message A arrives
    T->>S: EventRequest A
    S->>S: HandleEventContent() throws
    S->>R: ErrorResponse
    R->>DB: Store A as Failed
    S->>S: BlockSession(A)
    S->>T: Complete A

    Note over S: Message B arrives (session blocked)
    T->>S: EventRequest B
    S->>S: VerifySessionIsNotBlocked()
    Note over S: SessionBlockedException!
    S->>R: DeferralResponse
    R->>DB: Store B as Deferred
    S->>D: Send B (DeferralSequence=0)
    S->>S: IncrementDeferredCount
    S->>T: Complete B

    Note over S: Message C arrives (session still blocked)
    T->>S: EventRequest C
    S->>S: VerifySessionIsNotBlocked()
    Note over S: SessionBlockedException!
    S->>R: DeferralResponse
    R->>DB: Store C as Deferred
    S->>D: Send C (DeferralSequence=1)
    S->>S: IncrementDeferredCount
    S->>T: Complete C
```

### Recovery: Resubmit / Retry / Skip

```mermaid
sequenceDiagram
    participant W as WebApp / Manager
    participant T as Service Bus Topic
    participant S as Subscriber (Session X)
    participant D as Deferred Subscription
    participant P as DeferredProcessor
    participant R as Resolver
    participant DB as Message Store

    Note over W: User resubmits failed event A
    W->>T: ResubmissionRequest A

    S->>S: HandleEventContent() succeeds
    S->>S: UnblockSession()
    S->>S: ContinueWithAnyDeferredMessages()
    Note over S: DeferredCount > 0
    S->>T: ProcessDeferredRequest
    S->>R: ResolutionResponse
    R->>DB: Store A as Completed
    S->>T: Complete A

    Note over P: ProcessDeferredRequest triggers
    T->>P: ProcessDeferredRequest
    P->>D: AcceptSession(X)
    P->>D: Receive messages (batch)
    Note over P: Sort by DeferralSequence
    P->>T: Re-publish B (Session X)
    P->>T: Re-publish C (Session X)
    P->>D: Complete deferred messages
    P->>T: Complete ProcessDeferredRequest

    Note over S: Normal processing resumes
    T->>S: EventRequest B (re-published)
    S->>S: HandleEventContent() succeeds
    S->>R: ResolutionResponse
    R->>DB: Store B as Completed

    T->>S: EventRequest C (re-published)
    S->>S: HandleEventContent() succeeds
    S->>R: ResolutionResponse
    R->>DB: Store C as Completed
```

## How It Works Step by Step

### 1. A Message Fails

When `HandleEventContent()` throws a non-transient exception in `StrictMessageHandler`:

1. An `ErrorResponse` is sent to the Resolver (records event as **Failed**)
2. `BlockSession()` sets `BlockedByEventId` to this event's ID in session state
3. The message is completed (removed from the queue)
4. `CheckForRetry()` schedules a `RetryRequest` when a retry policy matches

These steps, like the deferral steps below, run to the end even when the receiver stops
its processor in the middle of them, for example because the endpoint circuit opened; see
[Settlement and receiver shutdown](message-flows.md#settlement-and-receiver-shutdown).

### 2. Subsequent Messages Are Deferred

When the next message arrives for the blocked session:

1. The session guard reads `BlockedByEventId`
2. `SessionBlockedException` is thrown
3. A `DeferralResponse` is sent to the Resolver (records event as **Deferred**)
4. `DeferMessageToSubscription()`:
   - Gets next `DeferralSequence` number (for FIFO ordering)
   - Sends message to the **"Deferred"** subscription via `SendToDeferredSubscription()`
   - Increments `DeferredCount` in session state
   - Completes the original message

#### A delivery of the blocking event itself

A message whose own `EventId` blocks the session is not deferred. It gets there in one of
two ways: an earlier delivery of it sent its `ErrorResponse` or `PendingHandoffResponse` and
blocked the session, then the process stopped or lost the session lock before completing
the message, so the broker redelivered it; or a second copy of the event arrived, such as a
second parked copy that the drain replays after the first one blocked the session again. The
subscriber completes it **without running the handler and without a response**, logs a
warning, and leaves the block and the event's recorded outcome as they are:

- **Not parked.** A copy parked behind its own block would be replayed by the drain that
  follows the block's resolution, running the event a second time, even after an operator
  skipped it.
- **Not run again.** Session state does not record whether the block is a failure's or a
  pending handoff's, and running a handed-off handler again would repeat its external job.
- **No response.** The Resolver already holds the event's outcome. A duplicate response is
  recorded as Skipped and would overwrite a Failed or pending row.

The event then resolves the usual way: an operator resubmits or skips a failure, and the
Manager's settlement completes or fails a handoff. When the lost completion belonged to a
failure, its automatic retry is lost with it, because `CheckForRetry()` runs after the
completion; the event waits for an operator like a failure without a matching retry policy.

### 3. The Session Unblocks

When the failed event is resolved (resubmit, retry, or skip succeeds):

1. `UnblockSession()` clears `BlockedByEventId`
2. `ContinueWithAnyDeferredMessages()` checks whether `DeferredCount > 0` and, if so,
   sends a `ProcessDeferredRequest`

A delivery can stop between these two steps, for example after a process crash or a lost
session lock. The session is then unblocked, but nothing has requested the drain. When the
retry, skip or handoff-completion settlement is redelivered, it no longer blocks its session.
It is answered as resolved (or skipped) without running the handler, and it requests the drain
itself, but only when no event blocks the session and a parked message still awaits its replay.
A newer blocking event owns the drain. A stale settlement on a session whose parked messages
were all replayed sends nothing. With an [inbox](inbox-pattern.md), a redelivered retry is
recognised as a duplicate first and follows the same rule.

### 4. Deferred Messages Are Re-Published

`DeferredMessageProcessor.ProcessDeferredMessagesAsync()` (`src/NimBus.ServiceBus/DeferredMessageProcessor.cs`):

1. Accepts the session from the deferred subscription (`AcceptSessionAsync`)
2. Receives messages in batches (up to 100) until a receive comes back empty
3. **Sorts by `DeferralSequence`** to maintain FIFO order
4. Re-publishes each to the main topic with the original `SessionId` and a new `MessageId`. The
   parked copy's `InboxMessageId` (the `MessageId` of the delivery that was parked) goes with it,
   so the [inbox](inbox-pattern.md#retries-resubmissions-and-deferred-replays) recognises a
   replay of a message that was already processed, and records that `MessageId` when the replay
   succeeds
5. Completes deferred messages from the subscription

Re-published messages then flow through normal processing in their original order.

A replay can block the session again, either by failing or by handing off
(`PendingHandoff`). The endpoint then parks every later replay, and each parked copy
carries the replay's `MessageId` as its `ParentMessageId`. When the drain receives such a
copy, it stops. It abandons that copy and the rest of the batch, so they stay parked in
order. Without this stop, the drain would receive its own replays straight back and
replay them several times a second until the block cleared.

Nothing resets `DeferredCount`, so every later unblock of the session sends another
`ProcessDeferredRequest`, and the next drain picks up whatever is still parked. A drain
that finds nothing parked does nothing.

### New events wait for the replays

The drain republishes parked messages to the back of the topic, so a new event can reach the
endpoint after the unblock but before the replays. Run straight away, it would overtake older
parked events. `StrictMessageHandler` therefore parks a new (non-replay) event while the
session still has unreplayed parked messages. This is not a block: no handler runs and no
session-blocked signal is raised.

- **A replay is recognised by its `DeferralSequence`**, which the drain keeps on the
  republished message. A delivery with an `InboxMessageId` but no `DeferralSequence` is a
  replay from a drain of an older version: it goes through, but cannot advance the position.
- **A replay position, not a count.** `ReplayedThroughSequence` is the highest deferral
  sequence whose replay has arrived. Replays arrive in deferral order, so a parked message
  still waits exactly when `ReplayedThroughSequence < NextDeferralSequence - 1`. Recording it
  is a `max()`, so a redelivered replay changes nothing; a counter would drift on every
  redelivery. A sequence the session never assigned is ignored.
- **A missing position counts as -1**, so every assigned sequence is assumed to wait. That
  covers a new session's first park and state written by an older version. On every session
  that ever parked a message, the first event after an upgrade is therefore parked and drained
  once: a few seconds' delay, shown as Deferred. A sequence taken by a park whose send failed
  looks like a waiting message until the next parked event's replay moves past it.
- **One drain request at a time.** The first event parked behind replays sends a
  `ProcessDeferredRequest` and records it (`DrainRequestedForSequence`,
  `DrainRequestedAtUtc`); later events don't send another. When that event's replay arrives,
  the request is cleared, and another drain is requested if later messages still wait and the
  session isn't blocked. Each trigger is sent before the state that suppresses the next one is
  written, so a crash repeats a trigger and never loses one.
- **A request expires after two minutes.** A replay can fail to arrive: it was handled by an
  older version during a rolling deploy, its trigger or the replay was dead-lettered, or the
  parked copy was purged. The next event parked after the expiry requests the drain again.
  If no new event arrives, the messages already parked stay parked; **Reprocess deferred**
  in the WebApp requests a drain.

The WebApp's **Reprocess deferred** and session purge rewrite the state rather than clearing
it (`SessionState.ClearForReprocess` and `ClearAfterPurge`): both keep `NextDeferralSequence`
and the replay position, so new events still wait for the reprocess replays, and a purge marks
every assigned sequence replayed because the parked copies are gone.

## How long a parked message is kept

A parked message waits until the event blocking its session is resolved, however long an
operator takes. On a real namespace the Deferred subscription therefore has no message TTL
(the Service Bus default), and dead-letters any message that does expire, for example one
whose own `TimeToLive` was set by the publisher. An expired parked message lands in
`Deferred/DeadLetter`, where the recovery panel below finds it, instead of vanishing.

Namespaces provisioned before this change had a 14-day TTL and dropped expired messages.
The provisioner (`nb setup` / topology apply) updates an existing Deferred subscription in
place; it never recreates it, which would delete every parked message. A message keeps the
expiry it was enqueued with, so copies parked before the update still expire on the old
schedule, but are then dead-lettered rather than lost. The emulator keeps its one-hour TTL.

## A tracking row is Deferred but the broker message is missing

Open the event details page and choose **Check deferred message**. The recovery panel
shows two independent observations:

- **Recorded outcome**: the latest stored terminal response for this event, endpoint,
  and session, including its message ID and time. A later attempt or deferral is flagged;
  an earlier completion does not prove that the later attempt completed.
- **Broker presence**: a read-only peek of the endpoint and Deferred subscriptions,
  including their ordinary and transfer dead-letter queues. An explicit zero transfer
  dead-letter count from the administration API also establishes an empty queue,
  supporting emulators that cannot peek that subqueue. Each scan is bounded to
  2,000 messages, with a 20-second budget for the inspection. Errors and incomplete scans
  are **Unknown**, never proof of absence.

If no match is found and the Deferred record has been unchanged for at least 15 minutes,
an endpoint Contributor can choose **Skip tracking record**, enter a reason, and confirm.
The server repeats the inspection and conditionally changes the inspected row to Skipped.
If another writer has changed the row, the skip is refused. The event disappears from the
Deferred list while its history and an operator audit remain available under normal
retention rules. An audit-write failure is reported separately from the successful skip.

This action changes tracking only: it does not send a SkipRequest, remove broker messages,
unblock a session, or cancel a running handler. Peeking is a point-in-time observation;
scheduled topic messages and future replays can still arrive. Missing broker messages alone
do not establish successful business processing. See [Service Bus message browsing](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-browsing).

## Inspecting and cleaning up session state

Two Site Owner cards on **Operations** work on session state directly
(`src/NimBus.WebApp/Services/SessionStateService.cs`).

**Session state** looks up one session. It accepts the session on the endpoint subscription,
reads the state and peeks the session's messages, then releases the lock; it also counts the
session's messages on the Deferred subscription and the store's pending and deferred events.
A session that the endpoint is processing right now shows as *locked by a receiver*: nothing
else can read its state then, and that is expected. The guided actions are *Clear block*,
*Mark parked messages replayed* (refused while parked messages remain) and *Reset to empty*;
*Edit JSON* accepts only valid `SessionState` (unknown members, negative counts, a replay
position past the sequence and similar are refused).

**Clean up session state** finds idle sessions on an endpoint and resets their state. Service
Bus (and the emulator) cannot list sessions, so the candidates come from the message store: the
distinct session ids of the endpoint's events updated since a chosen date (default 30 days, at
most 200 sessions a run). A session the store never saw is out of reach. A session is *idle*
when its state is non-empty and readable, it isn't blocked, its `DeferredCount` is zero, it has
no unreplayed position and no pending drain request, no messages wait on the endpoint or the
Deferred subscription, and the store has no pending or deferred events for it. A *stale block*
(opt-in) is a session that is idle apart from a block whose event is no longer unresolved.
Everything else, including a locked session, is *in use*, with the reason shown. Resetting idle
state is safe: a stray replay after the reset carries a sequence at or above
`NextDeferralSequence`, which is ignored.

Both cards write optimistically and audit first. Each read returns a `stateVersion` (the
SHA-256 of the stored bytes); a write re-reads the state under the session lock and is refused
with 409 if the version changed. Cleanup applies only what was previewed, re-checking each
session under its lock. Every write needs a `ChangeSessionState` audit row first: if the audit
cannot be written, nothing changes.

## Legacy Service Bus deferral (removed in v4.0.0)

> **Warning:** NimBus 4+ itself has no way to process messages parked with the old Azure
> Service Bus defer API. Running `nb endpoint purge`, `nb endpoint session delete`, or the
> WebApp's purge actions completes and discards those messages without running any handler.

Before the Deferred subscription existed, NimBus parked blocked messages with the Service Bus
defer API, kept their sequence numbers in `DeferredSequenceNumbers` in session state, and
drained them through a `ContinuationRequest` chain. Since v4.0.0, an incoming
`ContinuationRequest` is logged and completed without processing, and `DeferredSequenceNumbers`
no longer blocks sessions. NimBus preserves the stored numbers on normal state rewrites,
**Clean up session state** treats such sessions as in use, and v6.0.0 removed the public
`SessionState.DeferredSequenceNumbers` property while the session-state API still returns
`legacyDeferredCount` and **Operations → Session state** shows the raw JSON.

### Still on 3.x

1. Check every endpoint subscription for Service Bus `Deferred` messages using **Operations →
   Purge subscription** preview as site Owner with **Deferred** only selected, without running
   the purge, and check the endpoint's `Deferred` events.
2. Peek and save any payloads you cannot afford to lose before letting 3.x drain them, because
   receiving a deferred message checks expiry and can discard an expired copy.
3. Let 3.x finish draining any blocked sessions, then confirm with the same preview and event
   list that no deferred messages remain before upgrading to 4.0.0.

### On 4.x or later

NimBus sets no time to live on endpoint topics or subscriptions and does not dead-letter
expired messages on them, so deferred messages remain unless a message, topic, or subscription
TTL was set and expired them. Do not run a 3.x subscriber against a 4.x or later namespace:
3.x session state omits newer replay-guard and inbox-block fields and drops them on rewrite.

1. **Look on every endpoint subscription.** Check every endpoint subscription for Service Bus
   `Deferred` messages even when `legacyDeferredCount` is zero or unavailable, because cleared,
   locked, or unreadable session state can conceal them. Use **Operations → Purge
   subscription** preview with **Deferred** only selected as site Owner. **Operations → Session
   state** (added in 4.11.0, site Owner) alone cannot establish that none remain. Before
   touching anything, note what each action removes:

   | Action | `DeferredSequenceNumbers` | Service Bus deferred messages |
   | --- | --- | --- |
   | **Reprocess deferred** | Cleared | Left on the endpoint subscription |
   | **Operations → Session state → Reset state** | Cleared (also clears blocks and replay guards) | Left on the endpoint subscription |
   | `nb endpoint purge` (default also deletes active) | Left in session state | Completed and discarded |
   | **Operations → Purge subscription** (**Deferred** only; default also deletes active) | Left in session state | Completed and discarded, along with matching `Deferred` and non-blocking `Pending` rows since 4.10.0 |
   | **Operations → Session purge** | Cleared | Completed and discarded, with the session's other messages and stored rows |
   | `nb endpoint session delete` | Cleared | Completed and discarded, with the session's active messages and Cosmos rows |

2. **Save the original unmasked JSON before draining, receiving, or purging.** Peek first
   across all sessions on the subscription, because receiving checks message, topic, and
   subscription expiry and can discard the only copy. Save the raw JSON from the REST API or
   broker rather than copying displayed UI text: the 4.0.0 and 5.15.1 WebApps can round large
   numbers when formatting JSON, and **Compose Event** can accept masked placeholder strings.
   Reading from **Event details** needs endpoint Reader, **Messages** needs site Reader, and
   unmasked `[Sensitive]` values need **PII Reader**; Cosmos DB `messages` history expires
   after 90 days only when container TTL is enabled on that container, while unresolved
   `Deferred` rows default to unlimited retention. To peek every session on an endpoint
   subscription read-only with Azure Service Bus Data Receiver, using a separate output
   directory per endpoint:

   ```csharp
   // Read-only: peeks every session on the endpoint subscription without locking or receiving.
   Directory.CreateDirectory(endpoint);
   await using var receiver = client.CreateReceiver(endpoint, endpoint);
   for (long next = 0; ;)
   {
       var batch = await receiver.PeekMessagesAsync(100, next);
       if (batch.Count == 0) break;
       foreach (var msg in batch.Where(m => m.State == ServiceBusMessageState.Deferred))
       {
           File.WriteAllBytes(Path.Combine(endpoint, $"deferred-{msg.SequenceNumber}.json"), msg.Body.ToArray());
           Console.WriteLine($"{msg.SequenceNumber}\t{msg.SessionId}");
       }
       next = batch[^1].SequenceNumber + 1;
   }
   ```

3. **Send the event again if it still matters.** Prefer publishing again from the source
   system. Otherwise use **Event Types → Compose Event**, which needs site Reader for **Event
   Types**, Contributor on the event type's first producing endpoint, and **PII Reader** when
   reading unmasked `[Sensitive]` fields. For a native NimBus broker body, paste the decoded
   `EventContent.EventJson` value into **Compose Event**. Check routing keys, session selection,
   and duplicate detection before republishing: **Compose Event** derives a deterministic
   content-hash `MessageId` and publishes to the producer topic, so every matching consumer gets a copy with
   a new `EventId` and `CorrelationId` at the end of the session. **Other consumers that
   already processed the original event may process duplicates, especially without an inbox,
   and the intended consumer may miss the replacement** if routing, session key, or duplicate
   detection redirects or drops it.
4. **Verify the intended consumer processed the replacement.** Confirm the replacement's new
   `EventId` shows `Completed` on the intended endpoint before running any cleanup, because
   **Operations → Session purge** can discard the replacement along with the rest of the
   session.
5. **Clean up only afterwards.** Run `nb endpoint purge <endpoint> --state Deferred` only after
   saving or deliberately discarding every matching message across **all sessions** on that
   subscription. After confirming the purge, use **Operations → Session state → Edit JSON…** as
   site Owner to set only `DeferredSequenceNumbers` to `[]`. Use **Operations → Session purge**
   or `nb endpoint session delete` only when every message and stored row for that session can
   be discarded.

## Key Source Files

| Component | File |
|-----------|------|
| Handler logic (block, defer, unblock, continue) | `src/NimBus.Core/Messages/StrictMessageHandler.cs` |
| Session state model | `src/NimBus.ServiceBus/SessionState.cs` |
| Session state operations | `src/NimBus.ServiceBus/MessageContext.cs` |
| Deferral responses | `src/NimBus.Core/Messages/ResponseService.cs` |
| Batch re-processing | `src/NimBus.ServiceBus/DeferredMessageProcessor.cs` |
| Resolution state tracking | `src/NimBus.Resolver/Services/ResolverService.cs` |
| SessionBlockedException | `src/NimBus.Core/Messages/Exceptions/SessionBlockedException.cs` |
| Retry policy evaluation | `src/NimBus.Core/Messages/RetryPolicy.cs` |

## Test Coverage

The deferred message flow is covered by dedicated tests:

| Category | Key Tests |
|----------|-----------|
| Session blocking | `HandleEventRequest_WhenEventHandlerThrows_BlocksSession` |
| Deferring to subscription | `HandleEventRequest_WhenSessionIsBlocked_SendsToDeferredSubscription` |
| Deferral sequencing | `HandleEventRequest_WhenSessionBlocked_GetsDeferralSequence` |
| Deferred count tracking | `HandleEventRequest_WhenSessionBlocked_IncrementsDeferredCount` |
| Delivery of the blocking event itself | `HandleEventRequest_SessionBlockedByItsOwnEvent_CompletesWithoutRunningOrParking`, `Redelivery_into_a_session_blocked_by_its_own_event_is_completed_without_running_again` |
| Settlement when the receiver stops | `HandleEventRequest_SessionBlocked_ProcessorStopsWhileParking_StillParksAndCompletes`, `Failed_event_is_completed_and_retried_when_the_circuit_opens_after_its_session_is_blocked` |
| Unblocking | `HandleSkipRequest_WhenSessionIsBlockedByThis_UnblocksSession` |
| Legacy continuation | `HandleContinuationRequest_CompletesLegacyRequestWithoutProcessing` |
| Deferred drain | `ProcessDeferredMessagesAsync_PartialBatches_DrainsRemainingMessages` |
| Drain stops when the session blocks again | `ProcessDeferredMessagesAsync_FirstReplayBlocksSessionAgain_StopsAtTheReplayParkedAgain` |
| Recovery triggers | `HandleResubmissionRequest_WhenSucceedsAndDeferredCountGtZero_SendsProcessDeferredRequest` |
| Drain requested again when a settlement is redelivered after its unblock | `HandleRetryRequest_RedeliveryAfterUnblock_ResumesDeferredDrainOnlyWithoutANewBlock`, `HandleSkipRequest_RedeliveryAfterUnblock_ResumesDeferredDrainOnlyWithoutANewBlock`, `HandleHandoffCompletedRequest_RedeliveryAfterUnblock_ResumesDeferredDrainOnlyWithoutANewBlock` |

Additional tests exist in `tests/NimBus.ServiceBus.Tests/` for session state serialization and deferred message operations. End-to-end tests in `tests/NimBus.EndToEnd.Tests/` verify the complete deferral workflow including retry backoff, resubmission, and metadata integrity.
