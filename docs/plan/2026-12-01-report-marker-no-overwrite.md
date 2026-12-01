# Plan — Task 13: Spec 051 §9: a report marker that does not overwrite

## Context

`nimbus_set_message_reported` always overwrites. When the ops agent marks a message under its ticket, a marker someone else set under another ticket is silently replaced. Spec 001 tells the agent to "read the current marker first, never write over another ticket". But read-then-write is a race, and NimBus offers nothing atomic. Spec 051 §9 adds an option: write only when the message is unmarked or already carries the same ticket. A message under another ticket is left alone and reported back, per message, and a repeat call changes nothing. #517 approved §9 as revision 9; this PR builds it as revision 10.

## Decisions

- **The option is `onlyIfUnmarked` (bool, default false).** It is valid only with `reported: true`; with `false` it is `[InvalidArgument]`, since clearing stays as it is.
- **What counts:**
  - **Unmarked:** no row, or `IsReported = false`.
  - **Same ticket:** an ordinal match, null included. A message marked reported with *no* ticket counts as another ticket: a person marked it, so the agent keeps it.
- **Same ticket changes nothing.** `ReportedAtUtc` and `ReportedBy` are not restamped, so a repeat is harmless and the report order (§8 paging) stays put.
- **The write is atomic in the store,** not a read-then-write in the WebApp.
- **Audit stays audit-first,** as today, and the audit data records `onlyIfUnmarked: true`. The row therefore records a conditional request even when nothing changed.

## Approach

### 1. Store: a conditional mark (additive public API)

`IMessageTrackingStore` (`src/NimBus.MessageStore.Abstractions/IMessageTrackingStore.cs`) gains:

```csharp
Task<EventReportMarkResult> MarkEventReportedIfUnmarked(string endpointId, string eventId, string? reportedBy, string? ticketId)
```

- New `EventReportMarkResult` (`Outcome`, `TicketId`, the current marker's ticket) and `EventReportMarkOutcome { Marked, AlreadyMarked, MarkedUnderOtherTicket }` in `States/`.
- The default interface implementation throws `NotSupportedException`, as `SetEventReport` does, so a conditional write never silently becomes an overwrite.
- **Providers:**
  - **SQL Server** (`SqlServerMessageTrackingStore.Reports.cs`): one batch.
    - `MERGE … WITH (HOLDLOCK)`: `WHEN MATCHED AND target.IsReported = 0 THEN UPDATE` and `WHEN NOT MATCHED THEN INSERT`.
    - Capture `@@ROWCOUNT`, then `SELECT` the row. Rowcount 1 → `Marked`; otherwise compare the stored ticket ordinally.
    - Use the existing Dapper shim (`SqlConnectionTransientExtensions`).
  - **Cosmos DB** (`CosmosDbMessageTrackingStore.Reports.cs`): a point read of `{endpointId}_{eventId}` in the endpoint partition, then:
    - absent → `CreateItemAsync`; a 409 retries;
    - `IsReported = false` → `ReplaceItemAsync` with `IfMatchEtag`; a 412 retries;
    - otherwise compare the tickets.
    - Up to 5 attempts, then throw.
  - **In-memory** (`InMemoryMessageStore.cs`): a lock around read-compare-write on `_eventReports`.
- **Forwarding:** `CosmosDbClient`, `SqlServerMessageStore` and `InstrumentingMessageTrackingStoreDecorator`. The existing reflection test in `NimBus.OpenTelemetry.Tests/StoreDecoratorTests.cs` checks the decorator.
- **Conformance** (`MessageTrackingStoreConformanceTests.cs`):
  - marks an unmarked or cleared message;
  - the same ticket → `AlreadyMarked`, with time and author unchanged;
  - another ticket or a ticketless mark → `MarkedUnderOtherTicket` with that ticket, unchanged;
  - **a race:** 8 parallel conditional marks with different tickets give exactly one `Marked`, and the stored ticket is the winner's.

### 2. Command layer (`src/NimBus.WebApp/Services/Operations/`)

- `IOperatorCommands` is in the packable WebApp, so its signature does not change. A new member `SetReportedIfUnmarkedAsync(endpointId, eventId, ticketId, context)` gets a default implementation that returns `Invalid`.
- `OperatorCommandCoordinator.SetReportedAsync`'s body moves into a private core with a flag. The core reuses the canonical endpoint, the fresh Contributor check, ticket validation and the required audit; only the store call differs.
- A new `OperatorCommandStatus.Conflict` covers "carries a value the caller asked to keep; nothing changed". `OperatorCommandResult` gains an optional `TicketId` for the existing ticket.
- `AlreadyMarked` → `Accepted` with the detail "Already reported under this ticket; nothing changed."

### 3. MCP tool (`src/NimBus.WebApp/Mcp/Tools/OperatorActionTools.cs`)

- `nimbus_set_message_reported` gains `onlyIfUnmarked`; it is refused with `reported: false`.
- **One message:** `Conflict` → `[ActionNotAllowed]` naming the other ticket.
- **A batch:** each item gets status `Conflict` with the other ticket in a new optional `ReportItem.TicketId`. The batch status is `Partial` when any item is not `Accepted`.
- The description explains the option and that a repeat is harmless.
- **Tests** (`tests/NimBus.WebApp.Tests/Mcp/ReportToolsTests.cs`):
  - a batch with an unmarked, a same-ticket and an other-ticket message → `Accepted`, `Accepted`, `Conflict` with `ticketId`, and the other marker is untouched;
  - a single message on another ticket → `[ActionNotAllowed]`;
  - the option with `reported: false` → `[InvalidArgument]`;
  - the audit data carries `onlyIfUnmarked`.

### 4. Docs and spec

- `docs/mcp-server.md`: the `nimbus_set_message_reported` row and the "Mark a batch" bullet.
- Spec 051 revision 10:
  - the status line says §9 is built;
  - §9 text: the ticketless mark counts as another ticket, no restamp, audit-first;
  - §13.9.
- `docs/plan/2026-12-01-report-marker-no-overwrite.md`: this plan.
- The agent repo's report step is the follow-up there (the second half of task 13), not this PR.

## Work order

1. Create worktree `C:\Git\NimBus-report-marker` on a new branch `feat/report-marker-no-overwrite` from `origin/master`. The shared checkout is behind and holds another session's work.
2. **RED:** the conformance and MCP tests. Confirm the failure with the store member stubbed to `NotSupportedException`.
3. **GREEN:** the store, providers and forwarding, then the commands, the tool, the docs and the spec.
4. **Commits:**
   - `feat(messagestore): mark an event reported only when unmarked (Spec 051 §9)`;
   - `feat(mcp): onlyIfUnmarked on nimbus_set_message_reported`;
   - `docs(spec): build Spec 051 §9 (revision 10)`.
   - One PR, queued for merge.

## Verification

- `dotnet build src/NimBus.slnx -c Release --no-incremental`: no CS warnings. The SDK resolves to 10.0.404 through `global.json`.
- `dotnet test src/NimBus.slnx -c Release --no-build`: 0 failures. Focus first on the in-memory conformance, `ReportToolsTests` and `NimBus.OpenTelemetry.Tests`.
- Live SQL and Cosmos conformance, including the race test, needs Docker. If Docker is still off, say so; CI runs both and rejects skips.
- `npm --prefix website ci && npm --prefix website run build`.
