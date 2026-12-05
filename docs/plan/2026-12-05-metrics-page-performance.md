# Metrics page performance & top-10 latency by route

## Context

Live telemetry from `rg-crmerp-demo` (`nimbus-ops` on Azure SQL Basic, 5 DTU, ~400 MB `Messages` table) showed all four `/api/v1/metrics/*` endpoints spiking SQL DTU to 100%, taking 1.2–7.1 s on shorter windows and hitting the 30 s SQL command timeout (`StorageProviderTransientException` → HTTP 500) on longer intervals.

Root causes:
1. All five aggregate queries in `SqlServerMetricsStore` filter by `WHERE EnqueuedTimeUtc >= @From AND EnqueuedTimeUtc < @To` with no `EndpointId` predicate, while `IX_Messages_EnqueuedTimeUtc` has no `INCLUDE` columns. SQL Server fell back to clustered-index key lookups or full clustered scans over `MessageContentJson NVARCHAR(MAX)` four times in parallel per page load.
2. `SqlServerMetricsStore.GetEndpointMetrics` did not filter `MessageType`, grouping irrelevant message types only to discard them in C#.
3. `MetricsImplementation` used a flat 30 s cache TTL even for 3d/7d/30d windows.
4. `metrics.tsx` fired four parallel requests with no `AbortController` or stale-response guard, blanked the page on every interval change, discarded all cards if `overview` failed, and rendered every route in **Latency by route** instead of a top-10 table.

## Changes

1. **SQL Server covering index (`0036_MessagesMetricsIndex.sql`)**:
   - Create `IX_Messages_EnqueuedTimeUtc_Metrics` on `Messages (EnqueuedTimeUtc ASC, MessageType ASC) INCLUDE (EndpointId, EventTypeId, FromAddress, QueueTimeMs, ProcessingTimeMs)` with `ONLINE = ON` where supported.
   - Covers `GetEndpointMetrics`, `GetEndpointLatencyMetrics`, `GetTimeSeriesMetrics`, `GetEventTypeTimeSeriesMetrics`, and `GetLatencyTimeSeriesMetrics` with index-only seeks.
2. **SQL Server `GetEndpointMetrics` predicate**:
   - Filter `MessageType IN ('EventRequest', 'ResolutionResponse', 'ErrorResponse')` in SQL.
3. **Window-scaled metrics cache TTL (`MetricsImplementation.cs`)**:
   - 30 s for `<= 2h`, 60 s for `<= 1d`, 2 min for `<= 7d`, 5 min for `> 7d`.
4. **Metrics page UI (`metrics.tsx`)**:
   - Cap **Latency by route** to the **top 10** slowest routes (sorted by `procMax` desc, tie-broken by `totalAvg` desc) while keeping hero KPI tiles (`Avg Latency`, `Max Latency`, `Outliers`, route count) computed across all routes in scope.
   - Abort in-flight requests on interval change via `AbortController`, guard against out-of-order responses, keep previous data visible during interval refresh instead of blanking the page, and isolate `overview` failures from the remaining cards.

## Verification

- `SqlServerSchemaInitializerTests`: assert `IX_Messages_EnqueuedTimeUtc_Metrics` key and included column shape.
- `MetricsImplementationTests`: assert window-scaled cache TTLs.
- Vitest (`metrics.*.test.tsx`): assert top-10 latency capping while KPIs still cover all routes, and stale-response cancellation on rapid interval switches.
- `dotnet build src/NimBus.slnx -c Release`, `dotnet test` on `NimBus.WebApp.Tests` and `NimBus.MessageStore.SqlServer.Tests`, `npm --prefix src/NimBus.WebApp/ClientApp run test:ci`, `npm --prefix src/NimBus.WebApp/ClientApp run build`, plus a representative UI screenshot of the Metrics page.
