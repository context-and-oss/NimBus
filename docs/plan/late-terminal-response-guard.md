# Reject a late terminal response from an older attempt

Task AF-267 (maturity review item S13). Extends Spec 030
(`docs/spec/030-stale-pending-guard/spec.md`), which listed terminal-over-terminal reorders as a
non-goal.

## Problem

`StaleWriteGuard` exempts terminal writes. A copy of an `ErrorResponse` that reaches the Resolver
after the retry's `ResolutionResponse` moves a Completed row back to Failed, counts as applied,
and alerts.

## Recognition rule

**A terminal response is refused when the row has already applied a terminal response with the same
`MessageId`.**

- Terminal response: an incoming write whose status is terminal and whose `MessageType` is
  `ErrorResponse`, `ResolutionResponse`, `SkipResponse` or `UnsupportedResponse`, with a non-empty
  `LastMessageId`.
- Each row records the `MessageId`s of the terminal responses applied to it, most recent last,
  bounded to the latest **32** (`StaleWriteGuard.MaxRecordedTerminalResponses`). Every applied
  terminal response appends its id. Non-terminal writes keep the list as it is, so a late copy is
  also refused while a resubmission has the row Pending.
- A refusal follows the existing contract: `Upload*Message` returns `false`, nothing is written.

Why the id is enough for the scenarios this task covers:

1. **Old error after success.** The row was Failed by `ErrorResponse` E1 before the retry, so E1's
   id is on the list. `ScheduleRedelivery` and the Resolver dead-letter replay keep the original
   `MessageId` (Spec 030 §5.7), so the late copy carries E1's id and is refused, whether the row is
   now Completed or (after a resubmission) Pending.
2. **Duplicate terminal.** The same `MessageId` again: refused.
3. **Genuine later failure.** The `ErrorResponse` answering resubmission R3 is a new message with a
   new id: applied. This also holds when it overtakes R3's own throttled Pending write — the rule
   never consults which request the row has seen, only which responses it has applied, so a
   response to a request the row never recorded is never refused for that reason.
4. **First attempt.** A new id: applied as today.

The decision uses no timestamp, broker sequence number, `RetryCount` or parent chain, and it is
evaluated inside each provider's existing conditional write.

### Alternatives rejected

- **`RetryCount` ordering.** A resubmission carries no `RetryCount`, so its responses read 0. After
  a policy retry succeeded at count 2, the error answering a later resubmission (count 0) would be
  refused — scenario 3 broken, especially when it overtakes the resubmission's Pending write.
- **Parent chain (`ParentMessageId`).** The row stores only the last write's parent. A policy retry
  is never seen by the Resolver, so the row cannot tell that R2 descends from R1 and the order of
  "Failed by R1, then answer to R2" is symmetric with "Completed by R2, then answer to R1".

## Wire format

Unchanged. Retries and resubmissions send exactly what they send today.

Residual risk (stated in Spec 030 §10): if E1's **first** delivery was never applied — its status
write threw and the Resolver rescheduled it — and a policy retry completed in the meantime, the
late copy is still applied, because nothing on the row or on the wire orders a policy retry's
response against an unrecorded earlier attempt's response. Closing that would need a wire change
(an attempt counter that resubmissions also increment). It is not part of this task; it is listed
as a follow-up. An operator resubmission always follows a recorded failure, so it is covered.

Accepted side effect (from the task): if the Resolver applies a Failed write and dies before
alerting, the broker redelivery is refused as a duplicate and that failure does not alert.

## Storage

| Provider | Where the list lives | Atomic with |
|---|---|---|
| Cosmos DB | new `appliedTerminalMessageIds` array on `EventDbo` (not inside `Event`) | point read + `IfMatchEtag` replace; terminal responses move to the guarded path (`UploadGuarded`), which costs one point read per terminal write |
| SQL Server | new column `UnresolvedEvents.AppliedTerminalMessageIds NVARCHAR(MAX) NULL` (JSON array), migration `0037` | the `WHEN MATCHED` predicate of the `UnresolvedEvents` MERGE under `HOLDLOCK` (`OPENJSON`), and the same MERGE's `UPDATE SET` / `INSERT` |
| In-memory | a side dictionary keyed like the rows | the `AddOrUpdate` call, with the status upsert serialised by a lock |

Cosmos writes that rebuild the document (`UploadGuarded` for non-terminal writes,
`TrySkipDeferredMessage`, `TryCompletePendingMessage`) carry the list over from the row they
replace. The unguarded blind upsert (`UploadMessage`, used for `MessageType.Unknown` and
`DeadLettered`) does not read the row and drops the list; those writes are CLI seeds and Resolver
dead-letter projections, not the Resolver's response path.

## Files

1. `src/NimBus.MessageStore.Abstractions/States/StaleWriteGuard.cs` — `IsTerminalResponse`,
   `MaxRecordedTerminalResponses`, `Allows(status, incoming, current, appliedTerminalMessageIds)`
   (the existing overload delegates with no list), `RecordTerminalResponse`.
2. `src/NimBus.MessageStore.CosmosDb/` — `EventDbo.AppliedTerminalMessageIds`; terminal responses
   through `UploadGuarded`; carry the list over on document rebuilds.
3. `src/NimBus.MessageStore.SqlServer/Schema/0037_UnresolvedEventsAppliedTerminalIds.sql`;
   `SqlServerMessageTrackingStore.Writes.cs` MERGE predicate, update and insert.
4. `src/NimBus.Testing/Conformance/InMemoryMessageStore.cs`.
5. `MessageTrackingStoreConformanceTests` — scenarios 1 to 3, the Pending case, and the bound.
6. `tests/NimBus.Resolver.Tests` — a refused terminal write keeps history, completes the message,
   sends no alert and increments `nimbus.resolver.outcome_ignored`; an applied Failed write alerts.
   `ResolverService` needs no change: it already treats a `false` this way.
7. Spec 030 §3 (goal 5), §4, §5.1, §10, `docs/storage-providers.md`.

## Test plan

Write the conformance cases first and watch them fail on the in-memory store, then implement the
guard and the providers. Run the conformance suite live against SQL Server
(`NIMBUS_SQL_TEST_CONNECTION`); Cosmos DB runs in CI. Then the full Release build and test run and
the WebApp client tests.
