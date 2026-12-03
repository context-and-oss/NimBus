# Plan — Fix bulk resubmit across Cosmos DB, WebApp, and CLI

## Context

An investigation against `master` (`13aa3062`) and deployed `v5.2.0` environments confirmed four
defects across the bulk-resubmit paths, two of which were previously logged in
[2026-11-27-codebase-review-follow-ups.md](2026-11-27-codebase-review-follow-ups.md):

1. **Cosmos DB `GetEventsByFilter` and `CountEventsByFilter` include archived `Failed` rows
   (`P7b`).** `ArchiveFailedEvent` soft-deletes a tracking row (`deleted = true`, 30-day TTL), but
   neither `GetEventsByFilter` nor `CountEventsByFilter` excludes soft-deleted active statuses.
   After a resubmit archives a `Failed` row, the bulk-resubmit preview still counts it and a
   subsequent bulk resubmit picks it up and resubmits it again.
2. **WebApp `BulkResubmitFailedAsync` mutates while paging (`P7a`).** Archiving eligible rows
   during the `GetEventsByFilter` loop shifts offset-paged stores (SQL Server prior to `#489`,
   `InMemoryMessageStore`, and external providers), causing pages past the first 20 rows to skip
   eligible events.
3. **WebApp `BulkResubmitFailedAsync` bypasses `IOperatorCommands`.** Unlike single-message
   resubmit (`OperatorCommandCoordinator.ResubmitAsync`) and bulk skip (`AdminService.SkipMessagesAsync`,
   fixed in `#293`), bulk resubmit reads `EventJson` only from `GetFailedMessage(ev.EventId, endpointId)`
   with no fallback to `GetEventHistory`, performs no optimistic concurrency check against rows that
   changed mid-run, and writes no per-message `Resubmit` audit rows. Failed handoffs and CloudEvents
   whose `ErrorResponse` lacks `EventContent` fail with `"no event content"`.
4. **CLI `nb container resubmit` is broken end-to-end.** `Container.ResubmitMessages` calls
   `GetEventsByFilter` (which strips `EventContent.EventJson` server-side via `ProjectForSearch`)
   and immediately dereferences `@event.MessageContent.EventContent!.EventJson`
   (`NullReferenceException` on every eligible row), creates a Service Bus sender for
   `Constants.ManagerId` (`"Manager"`, which is not a provisioned topic) instead of the endpoint
   topic, omits `From = Constants.ManagerId`, and overwrites the tracking row via
   `UploadFailedMessage` with `MessageType = EventRequest` and a payload-stripped DTO.

**Out of scope:** moving bulk resubmit to an asynchronous background job, changing the 10-minute
`AgeThresholdMinutes` cutoff or Site Owner gate, expanding bulk resubmit beyond
`ResolutionStatus.Failed`, or changing the multi-select resubmit on the Failed/Endpoint pages.

---

## 1. Cosmos DB `deleted` filter in `GetEventsByFilter` and `CountEventsByFilter` (`P7b`)

**Why a naive `!deleted` filter would break `Completed` and `Skipped`.**
In Cosmos DB, `CreateCompletedDbo` (`CosmosDbMessageTrackingStore.Writes.cs`) stamps
`Deleted = true` on `Completed` and `Skipped` rows by design so active-state endpoint counts ignore
them while they remain searchable for 30 days. `CosmosDbMessageTrackingStore.Lookups.cs` already
captures this invariant in `IsRemoved`:

```csharp
// Completed and Skipped rows carry deleted=true by design (see CreateCompletedDbo); a
// deleted row in any other status was removed or archived.
private static bool IsRemoved(EventDbo dbo)
    => (dbo.Deleted ?? false) && dbo.Status is not (CompletedStatus or SkippedStatus);
```

SQL Server (`Deleted = 0` on `Completed`/`Skipped`, `Deleted = 1` only on archive/remove) and
`InMemoryMessageStore` (keeps archived rows in `_archived`, separate from `_events`) already hide
archived `Failed` rows while keeping `Completed` and `Skipped` searchable.

**Change (`src/NimBus.MessageStore.CosmosDb/CosmosDbMessageTrackingStore.Search.cs`):**

- Add the non-removed predicate to `ApplyEventFilter` (shared by `GetEventsByFilter`,
  `CountEventsByFilter`, and `FailedEventsQuery`):
  ```csharp
  query = query.Where(x =>
      x.Status == CompletedStatus
      || x.Status == SkippedStatus
      || !x.Deleted.HasValue
      || !x.Deleted.Value);
  ```
- Verify Cosmos LINQ translates this cleanly to SQL (`(c.status = 'Completed' OR c.status = 'Skipped' OR NOT IS_DEFINED(c.deleted) OR NOT c.deleted)`) against both the Cosmos emulator and the in-memory container adapter.
- Keep `FailedEventsQuery`'s explicit `!x.Deleted.HasValue || !x.Deleted.Value` (or rely on the
  shared predicate, since `FailedEventQuery.ResolveStatuses` only permits failure statuses).

**Affected files:**
- `src/NimBus.MessageStore.CosmosDb/CosmosDbMessageTrackingStore.Search.cs`
- `src/NimBus.Testing/Conformance/MessageTrackingStoreConformanceTests.Counts.cs`

---

## 2. WebApp `AdminService.BulkResubmitFailedAsync` (`P7a` + `IOperatorCommands`)

Mirror `AdminService.SkipMessagesAsync` (`src/NimBus.WebApp/Services/AdminService.Purge.cs`,
implemented in `#293`) so bulk resubmit uses the same single-message command pipeline, optimistic
concurrency, payload resolution, and per-message auditing.

**Changes (`src/NimBus.WebApp/Services/AdminService.Resubmit.cs`):**

1. **Collect before mutating (`P7a`).**
   Drain every page of `GetEventsByFilter` (`EndPointId = endpointId`, `ResolutionStatus = ["Failed"]`)
   into a list of eligible `eventId`s (`ev.UpdatedAt < cutoff`) before sending any resubmit or
   archiving any row. This eliminates paging drift regardless of store paging strategy.
2. **Route each item through `IOperatorCommands.ResubmitAsync`.**
   Define `BulkResubmitCommand = new(OperatorChannel.WebApp, Reason: "Bulk resubmit from Operations")`
   (parallel to `BulkSkipCommand`) and require `_operatorCommands` (matching `SkipMessagesAsync`).
   For each collected `eventId` (bounded by `ResubmitConcurrency = 5` with a `CancellationTokenSource`
   to stop scheduling new work on fatal refusal):
   - Call `operatorCommands.FindCurrentAsync(endpointId, eventId)`.
   - If `NotFound`, or the row's current status is no longer `Failed`, or `Row.UpdatedAt >= cutoff`,
     skip cleanly (another operator or the Resolver already moved it).
   - If `target == null` (e.g., lookup failed), count as failed and record the error.
   - Call `operatorCommands.ResubmitAsync(target, BulkResubmitCommand)`.
     - This automatically resolves `eventJson` and `eventTypeId` from `GetEventHistory`
       (`LatestRequestMessageWithPayload` → `PendingHandoffResponse` → `message`), fixing failed
       handoffs and CloudEvents.
     - It checks the caller's role, writes the required `Resubmit` audit row, conditionally
       archives the tracking row via `TryArchiveUnresolvedEvent`, and publishes the
       `ResubmissionRequest` via `IManagerClient`.
   - On `OperatorCommandStatus.Accepted`: increment `succeeded`.
   - On `OperatorCommandStatus.AuditUnavailable` or `OperatorCommandStatus.Forbidden`: increment
     `failed`, record a stop error, cancel remaining work, and stop the batch (do not repeat the
     same refusal for every remaining row).
   - On `OperatorCommandStatus.Stale` or any other non-accepted status / per-row exception: log,
     increment `failed`, record a clear per-event error, and continue with the remaining rows.
3. **Result accounting.**
   Return `BulkOperationResult { Processed = succeeded + failed, Succeeded = succeeded, Failed = failed, Errors = errors.ToList() }`,
   consistent with `SkipMessagesAsync`. Note that `AdminImplementation.PostAdminBulkResubmitAsync`
   continues to enforce `IsSiteOwnerAsync()` and write the summary `bulk-resubmit-failed` audit row.

**Affected files:**
- `src/NimBus.WebApp/Services/AdminService.Resubmit.cs`
- `src/NimBus.WebApp/Services/AdminService.cs` (update XML/field comment on `_operatorCommands` to
  mention bulk resubmit alongside bulk skip)
- `src/NimBus.WebApp/Services/AdminService.Logging.cs` (remove unused resubmit log methods if no
  longer called, or keep/adapt `LogResubmitFailed`)

---

## 3. CLI `nb container resubmit` (`src/NimBus.CommandLine/Container.cs`)

Mirror `nb container skip` (`Container.SendSkipRequests`, fixed in `#293`).

**Changes (`src/NimBus.CommandLine/Container.cs`):**

1. **Use `IManagerClient` (`ManagerClient`) instead of a raw `Sender` to `Constants.ManagerId`.**
   In `Container.ResubmitMessages`, construct `await using var manager = new ManagerClient(serviceBusClient);`
   and pass it to `UpdateMessagesAndResubmit` (injectable as `IManagerClient` for unit tests, just
   like `SendSkipRequests`). This publishes `ResubmissionRequest` to the **endpoint topic** with
   `From = Constants.ManagerId`, matching the WebApp.
2. **Collect before mutating.**
   Drain `GetEventsByFilter` for `(endpoint, ResolutionStatus.Failed)` into a list before archiving
   or resubmitting any row.
3. **Resolve the failed message and original event payload properly.**
   For each event with `UpdatedAt < DateTime.UtcNow.AddMinutes(-10)` (events newer than 10 minutes
   still call `outcome.Keep()`):
   - Fetch `failedMessage = await dbClient.GetFailedMessage(@event.EventId, endpoint)`. If null,
     fail the item via `BulkOutcome` with a clear message instead of throwing an unhandled NRE.
   - Resolve `eventJson` and `eventTypeId` using `GetEventHistory(@event.EventId)` with the same
     precedence as `OperatorCommandCoordinator.ResubmitAsync`:
     1. Latest `EventRequest` / `ResubmissionRequest` / `RetryRequest` carrying non-empty `EventJson`
     2. Latest `PendingHandoffResponse` carrying non-empty `EventJson`
     3. `failedMessage.MessageContent?.EventContent?.EventJson`
     If still null/empty, fail that item cleanly.
   - Call `await manager.Resubmit(failedMessage, endpoint, eventTypeId, eventJson)`.
   - Call `await dbClient.ArchiveFailedEvent(@event.EventId, @event.SessionId!, endpoint)` instead
     of `UploadFailedMessage` (which previously corrupted the row with `MessageType = EventRequest`
     and stripped payload).
4. **Preserve `#523` exit-code semantics.**
   Each item runs inside `outcome.RunAsync(...)`, so per-item failures are reported, the remaining
   items still run, and the command exits `2` on partial failure and `0` when all succeed.
5. **Remove the dead `Resubmit(Sender, ...)` helper** in `Container.cs`.

**Affected files:**
- `src/NimBus.CommandLine/Container.cs`
- `docs/cli.md` (verify the `nb container resubmit` documentation accurately describes the behavior
  and options)

---

## 4. Follow-ups tracker

- Update [2026-11-27-codebase-review-follow-ups.md](2026-11-27-codebase-review-follow-ups.md) to
  record that **P7a** and **P7b** are resolved.

---

## 5. Verification & tests (MSTest)

### Storage conformance tests (`src/NimBus.Testing/Conformance/MessageTrackingStoreConformanceTests.Counts.cs`)
- `GetEventsByFilter_and_CountEventsByFilter_exclude_archived_failed_events`:
  Seed `Failed` rows, archive a subset with `ArchiveFailedEvent`, and assert neither
  `GetEventsByFilter` nor `CountEventsByFilter` returns/counts the archived rows (runs on
  `InMemoryMessageStore`, SQL Server, and Cosmos DB).
- `GetEventsByFilter_and_CountEventsByFilter_include_completed_and_skipped_events`:
  Seed `Completed` and `Skipped` rows and assert `GetEventsByFilter` and `CountEventsByFilter`
  still return/count them across all three providers (guards against breaking Cosmos DB terminal
  status search).

### WebApp unit tests (`tests/NimBus.WebApp.Tests/AdminBulkResubmitTests.cs`)
- Multi-page regression (`P7a`): seed > 20 (e.g., 35) eligible failed events on
  `InMemoryMessageStore` and assert a single `BulkResubmitFailedAsync` processes and resubmits all
  35 (none skipped across pages).
- Payload fallback: seed a failed handoff / CloudEvent whose `ErrorResponse` has no `EventContent`,
  with the original payload on the `EventRequest` (and another on `PendingHandoffResponse`), and
  assert bulk resubmit succeeds and sends the original `EventJson` and `EventTypeId`.
- Real `ManagerClient` wire test (mirroring `AdminBulkSkipTests`): drive `ManagerClient` with a
  recording `ServiceBusClient` and verify the message goes to the endpoint topic with
  `MessageType = ResubmissionRequest`, `From = Constants.ManagerId`, original `SessionId`,
  `EventId`, and payload.
- Age threshold & status filtering: events updated within the last 10 minutes or already resolved /
  changed before execution are not resubmitted.
- Auditing & refusal handling: per-message `Resubmit` audit rows are recorded; `AuditUnavailable`
  or `Forbidden` stops the batch without repeating per row; a single-row failure fails only that
  row and continues the rest.

### CLI unit tests (`tests/NimBus.CommandLine.Tests/ContainerResubmitTests.cs`)
- Payload-stripped `GetEventsByFilter` results succeed (regression for `NullReferenceException`).
- Sends `ResubmissionRequest` to the **endpoint topic** with `From = Constants.ManagerId` using a
  recording `ServiceBusClient` + real `ManagerClient`, and archives the failed row via
  `ArchiveFailedEvent` (never calls `UploadFailedMessage`).
- Falls back to `GetEventHistory` when `ErrorResponse` lacks `EventContent`.
- Keeps events newer than 10 minutes (`outcome.Keep()`, exit 0).
- Continues past per-item errors (missing failed message, missing payload, send failure) and
  returns exit code `2`.

### Build & test verification
```bash
dotnet build src/NimBus.slnx -c Release
dotnet test src/NimBus.slnx -c Release --no-build
```
Report explicitly whether live SQL Server (`NIMBUS_SQL_TEST_CONNECTION`) and live Cosmos DB
(`NIMBUS_COSMOS_TEST_*`) conformance suites ran or were skipped.
