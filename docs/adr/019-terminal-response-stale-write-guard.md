# ADR-019: A Store-Side Stale-Write Guard, With Terminal Responses Recognised by Message Id

## Status
Accepted (2026-09, extended to terminal responses 2026-12).

## Context

Every event reaches the Resolver more than once: the request copy forwarded through the endpoint
topic, the responses, and any copy the Resolver itself re-sends. Nothing orders these copies by
causality:

- auto-forwarding is a broker-side background job with no ordering guarantee;
- when the store is throttled or unavailable, `MessageContext.ScheduleRedelivery` completes the
  message and re-sends a scheduled copy, which lands behind whatever is already queued in the
  session;
- a Resolver dead-letter replay and a double deferred drain re-send copies too.

Before the guard, every provider's status write was last-writer-wins. A late `EventRequest` copy
replaced a Completed row with Pending, and a late copy of an older attempt's `ErrorResponse` moved a
Completed row back to Failed and alerted as a new failure.

Time cannot order these writes. `EnqueuedTimeUtc` and the sequence number are re-assigned on the
Resolver topic, and the stale copy is the *newer* message there.

## Decision

1. One static rule, `NimBus.MessageStore.StaleWriteGuard`, is applied by every provider *inside* its
   status write, atomically against the row it replaces. It is pinned for all providers by the
   conformance suite. A refusal returns `false` from `Upload*Message`, and the Resolver treats that
   as "the row is already correct": history is kept, the message is completed and no alert is sent.
2. Non-terminal writes are judged by what last wrote the row: its status, its `MessageType` and its
   `ParentMessageId`. A row whose `ParentMessageId` names the incoming message already holds that
   message's outcome.
3. `ScheduleRedelivery` and the dead-letter replay keep the original `MessageId`, so every copy is
   recognisable by identity.
4. Terminal responses (`ErrorResponse`, `ResolutionResponse`, `SkipResponse`,
   `UnsupportedResponse`) are recognised by identity. Each row remembers the `MessageId`s of the
   latest 32 terminal responses applied to it. A terminal response already on that list is refused.
   A response to a newer attempt has a new id and applies, even when it overtakes its own
   resubmission's Pending write. Two narrow terminal exceptions apply without changing the wire
   format: a `DuplicateDetected` skip never replaces a settled row, and an automatic retry
   resolution (`ResolutionResponse` with `RetryCount > 0` and `OriginatingFrom == "Retry"`) never
   replaces a non-duplicate `Skipped` row (so a delayed scheduled retry cannot turn an operator's
   skip into `Completed`, while resubmissions and retries over `DeadLettered` still apply).

The rule, the providers' storage and the remaining gaps are described in
[storage providers](../storage-providers.md#status-writes-the-stale-write-guard).

## Alternatives considered

1. **A timestamp or sequence-number guard.** Rejected: the stale copy is the newer message on the
   Resolver topic, so any time-ordered rule applies the overwrite.
2. **A version or generation stamp on the row.** Rejected: it needs a SQL migration and a Cosmos
   read before every write, terminal ones included. A rank rule also refused the supported path
   Failed → policy retry → `PendingHandoffResponse`.
3. **A Resolver-side read-then-skip, without touching the stores.** Rejected: it is atomic only
   while the session lock holds, the conformance suite cannot pin it, and it needed `GetEventById`
   semantics changes in SQL Server and in-memory.
4. **Holding the session lock and abandoning instead of re-sending.** Rejected: it removes only the
   `ScheduleRedelivery` reorder, not auto-forward lag. It ties the retry cadence to session release
   and ignores `RetryAfter`.
5. **Ordering terminal responses by `RetryCount`.** Rejected: a resubmission carries no
   `RetryCount`, so its responses read 0. After a policy retry succeeded at count 2, the error that
   answers a later resubmission would be refused.
6. **Ordering terminal responses by the `ParentMessageId` chain.** Rejected: the row stores only the
   last write's parent, and the Resolver never sees a policy retry. "Failed by attempt 1, then the
   answer to attempt 2" is therefore indistinguishable from "Completed by attempt 2, then the
   answer to attempt 1".
7. **Guarding only `EventRequest`, or only refusing request copies over terminal rows.** Rejected:
   the same reorders delay `DeferralResponse` and `PendingHandoffResponse`. A late
   `DeferralResponse` after Completed would leave the row Deferred forever.
8. **New `TryUpload…` methods or an expected-status parameter.** Rejected: they push the policy into
   every caller. The existing `Task<bool>` already carries the signal.

## Consequences

- A new provider must apply the guard. The conformance suite fails until it does.
- Any future `MessageType` that the Resolver projects as Pending or Deferred must be classified in
  `StaleWriteGuard`. Otherwise it falls through as unguarded.
- On Cosmos DB, a guarded write, every terminal response included, costs one extra point read.
- A rescheduled copy keeps its id, so a throttle chain leaves one history entry instead of one per
  round. The Resolver warning, `nimbus.resolver.outcome_ignored` and the Comment audit carry the
  attribution.
- One case stays open without a wire change. If an attempt's `ErrorResponse` was never applied the
  first time and a policy retry then completed, the late copy still applies. Closing it needs an
  attempt counter that resubmissions also increment.
