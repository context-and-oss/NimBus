# Plan — Spec 051 §8: paging for reports (task 11)

## Context

The ops agent's phase 6 resubmits every failure linked to a ticket once the fix is deployed, "including past 50". Today `nimbus_find_reports` returns at most 50 rows with no paging. `nimbus_prepare_action` by `ticketId` takes the **newest 50 reports** and then filters to Failed ones. So once a ticket has more than 50 reports, or its newest 50 are no longer failed, the remaining failures can't be reached. Spec 051 §8 fixes this. The other half of task 11, the deployed version in adapter health, already shipped with the adapter MCP kit (#464, `adapter_get_health.version`).

§8 is "not yet approved" in Spec 051 revision 7 (on master since #506 merged). This PR approves and builds it as revision 8, as the earlier parts were.

## Approach

### 1. Store: a paged report query (additive public API)

`src/NimBus.MessageStore.Abstractions/IMessageTrackingStore.cs`: add a new member and keep `FindEventReports` as it is.

```csharp
Task<EventReportPage> FindEventReportsPage(string endpointId, string? ticketId, int limit, string? continuationToken)
```

- New `EventReportPage` (`Reports`, `ContinuationToken`) in `States/`.
- **Order and cursor:** the order stays as today: newest report first, ties broken by `EventId` (ordinal). The cursor is a keyset: the last row's `(ReportedAtUtc ticks, EventId)`, with a null `ReportedAtUtc` read as `DateTime.MinValue`. A shared public `EventReportContinuation` helper in Abstractions encodes and decodes it as `v1|<ticks>|<eventId>` and throws `ArgumentException` on a malformed token. Both datetime2(7) and Cosmos ISO strings round-trip ticks exactly.
- **Default interface implementation for external providers:** the first page comes from `FindEventReports(limit)` with no continuation token; a non-null token returns an empty page. Compatibility is kept and nothing silently loops.
- **Providers:**
  - In-memory (`NimBus.Testing/Conformance/InMemoryMessageStore.cs`): filter by the keyset, then apply the existing ordering.
  - Cosmos (`CosmosDbMessageTrackingStore.Reports.cs`): keep today's single-partition read with in-memory ordering, then apply the keyset filter and take `limit`. No change to the query or indexing, and this avoids the lexical DateTime-comparison pitfall.
  - SQL Server (`SqlServerMessageTrackingStore.Reports.cs`): add `WHERE … AND (COALESCE(ReportedAtUtc,'0001-01-01') < @At OR (COALESCE(…) = @At AND EventId > @EventId))` with `TOP (@Limit + 1)` to detect the next page. No migration: the PK `(EndpointId, EventId)` and `IX_EventReports_Endpoint_Ticket` already bound the scan.
  - Every provider fetches `limit + 1` (or the equivalent) so the last page returns a null token.
- **Forwarding:**
  - `CosmosDbClient.cs` and `SqlServerMessageStore.cs` pass-throughs.
  - `InstrumentingMessageTrackingStoreDecorator`: forward explicitly. An unforwarded default interface method would bypass the real store.
- **Conformance** (`MessageTrackingStoreConformanceTests.cs`): a new test pages through 7 reports at limit 3 (3 + 3 + 1, then a null token) with no duplicates and no gaps, in the same order as `FindEventReports`. It also covers the ticket filter on the paged path, a cleared marker excluded, and a malformed token throwing `ArgumentException`.

### 2. MCP tools (`src/NimBus.WebApp/Mcp/Tools/OperatorActionTools.cs`)

- **`nimbus_find_reports`:**
  - New optional `cursor` parameter; `ReportListResult` gains `NextCursor`, an optional trailing parameter.
  - The page is wrapped with `OperatorCursor.Encode/Decode` under a scope of caller + endpoint + ticket, like `nimbus_find_messages` in `OperatorMessageTools.cs:173`. A store `ArgumentException` becomes `OperatorToolErrors.InvalidCursor()`.
  - The page size stays 1–50, and the description says "pass nextCursor back as cursor".
- **`PrepareByTicketAsync`:**
  - Page through the ticket's reports (`FindEventReportsPage`, 50 at a time). Inspect each with `_commands.FindCurrentAsync` as today, and collect up to `MaxReportBatch` (50) Failed members.
  - Keep inspecting after the batch fills to count the failed messages left over.
  - Stop after `MaxTicketInspected = 500` reports per preview, which bounds the reads.
  - `PrepareActionResult` gains init properties `RemainingFailed` (failures under the ticket not in this batch) and `RemainingComplete` (false when the 500 cap stopped the count, so the number is a lower bound).
  - `NotEligible` is capped at 50 entries. The `Impact` text names the remainder.
- As the spec says, a batch has no identity: a caller repeats prepare → resubmit until `RemainingFailed` is 0. Resubmitted messages leave Failed, so the next preview selects others.

### 3. Docs and spec

- `docs/mcp-server.md`: the two tool rows (lines ~38, 47) and the "Reuse a ticket / Resubmit by ticket" bullets (~280–290) cover the cursor, `remainingFailed`, the loop and the 500-report bound.
- `docs/spec/051-operations-agent-support/spec.md` as revision 8:
  - The status line says §8 is built.
  - A new §13.7 row records the 500-inspection bound and the `remainingComplete` flag.
  - §8's text is adjusted to match.
- `docs/plan/2026-12-01-report-paging.md`: this plan, per AGENTS.md.
- The ops agent repo (Spec 001 rows "Report lookup stops at 50" and "no paging") is a separate follow-up in that repo, not part of this PR.

## Work order (RED → GREEN)

1. Create worktree `C:\Git\NimBus-report-paging` on a new branch `feat/report-paging` from `origin/master`. The shared checkout has another session's uncommitted changes.
2. Add the conformance test and the WebApp tests in `tests/NimBus.WebApp.Tests/Mcp/ReportToolsTests.cs`:
   - `find_reports` pages 120 reports via `nextCursor`;
   - a cursor reused with another ticket → `[InvalidCursor]`;
   - prepare by ticket with 30 newer Completed reports and 60 older Failed ones selects 50 Failed, with `RemainingFailed = 10`;
   - the cap gives `RemainingComplete = false`.
   - Confirm they fail.
3. Store member, helper and the three providers, plus forwarding (decorator, Cosmos client, SQL store).
4. Tool changes, then docs and spec.
5. Commits: `feat(messagestore): page event reports by keyset (Spec 051 §8)`, `feat(mcp): page nimbus_find_reports and prepare by ticket from failed reports`, `docs(spec): approve and build Spec 051 §8 (revision 8)`. One PR with auto-merge enabled.

## Verification

- `dotnet build src/NimBus.slnx -c Release`: no CS warnings. Pin SDK 10.0.4xx if the machine's default is newer.
- `dotnet test src/NimBus.slnx -c Release --no-build`, focused first on `NimBus.WebApp.Tests` (ReportToolsTests) and the in-memory conformance run.
- Live conformance for SQL Server and Cosmos via the local containers recipe (`NIMBUS_SQL_TEST_CONNECTION`, `NIMBUS_COSMOS_TEST_CONNECTION`/emulator gateway) so the keyset query runs on both real providers. If they can't run locally, the report says so and CI covers them, since it rejects skipped conformance.
- `npm --prefix website ci && npm --prefix website run build`, because `docs/mcp-server.md` changes.
- No WebApp UI change, so no screenshot.
