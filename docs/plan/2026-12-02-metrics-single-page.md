# Metrics on one page, event type as a filter

## Context

The Metrics page has two tabs: **Overview** (KPI tiles, Activity & failures chart, Published /
Consumed by endpoint, Latency by route) and **By event type** (an event-type multi-select, a
stacked "Published by event type" chart and an "All event types" table). The event-type filter
only affects the second tab. Outcome: one page, where an **Event type** filter pill narrows every
card.

Everything on Overview except the activity chart already carries an event type per row
(`MetricsOverview.published/handled/failed`, `LatencyOverview.latencies`), so it filters in the
browser. The activity chart reads `GET /metrics/timeseries` (bus-wide, no event-type dimension),
and the per-type series (`GET /metrics/timeseries-by-eventtype`) only counts published messages.
To filter that chart exactly, the per-type series gains handled and failed counts per bucket.

Branch `feat/webapp-metrics-single-page` from `master`.

## 1. Store: handled / failed per event type per bucket

- `EventTypeSeriesBucket` (Abstractions) gains `Handled` and `Failed` (additive; public API kept).
  `EventTypeSeriesEntry.Total` stays the **published** total and the sort key.
- `GetEventTypeTimeSeriesMetrics(from, to, …)` counts `EventRequest` (published),
  `ResolutionResponse` (handled) and `ErrorResponse` (failed), grouped by event type, message type
  and bucket. A type with only outcomes in the window appears with `Total = 0`, so the per-type
  sums match the overview's per-type handled / failed counts.
  - SQL Server (`SqlServerMetricsStore`): `MessageType IN (…)`, `GROUP BY EventTypeId, MessageType, bucket`.
  - Cosmos DB (`CosmosDbMetricsStore`): same, `c.message.MessageType` added to the projection and
    `GROUP BY`; partial cross-partition aggregates still accumulate with `+=`.
  - In-memory (`NimBus.Testing`): same semantics.
- No new interface member, so `InstrumentingMessageTrackingStoreDecorator` needs no change.

## 2. API

- `api-spec.yaml`: `EventTypeSeriesPoint` gains `handled`, `failed`; summary of
  `/metrics/timeseries-by-eventtype` updated. `MetricsImplementation` maps the new fields.

## 3. WebApp: one page

- `pages/metrics.tsx`: drop `Tabs` and the `tab` URL param (old `?tab=by-event-type&types=X` links
  still land here with the filter applied). A pill row above the KPIs: `Event type = …`
  (`PillPopover` + `MultiSelectContent`, as on Messages / Endpoint details) and
  `Reset filters` when set. Options come from the per-type series, labelled with published count.
- With a selection, filter in the browser:
  - KPI tiles, Published / Consumed by endpoint: overview rows whose `eventTypeId` is selected.
  - Latency by route and the latency KPIs: latency rows whose `eventTypeId` is selected.
  - Activity & failures: per-bucket sums of the selected types' series (published / handled /
    failed) instead of the bus-wide series. Card meta names the selection.
- Sections, in order: KPIs · Activity & failures · Published by event type (stacked, top 5 or the
  selection, types with published traffic only) · Published / Consumed by endpoint · Latency by
  route · Event types table (search + sort, narrowed to the selection).
- `components/metrics/by-event-type-tab.tsx` → `components/metrics/event-types.tsx`, exporting
  `PublishedByEventTypeChart` and `EventTypesTable` plus the existing pure helpers and a new
  `sumSeriesByBucket(series, selected)`. The tab component and its own filter combobox go.

## Tests

- Conformance (`MetricsStoreConformanceTests`): the bucket test asserts `Handled` / `Failed` per
  type; a new test covers an outcome-only type appearing with `Total = 0`. Runs on in-memory here;
  SQL / Cosmos in CI.
- Vitest: `sumSeriesByBucket`; page test that a selection narrows KPI totals, the endpoint cards,
  the latency table and the activity chart, and that `?types=` from the URL applies on load;
  existing helper / table tests move to `event-types.test.tsx`.
- Screenshot of the merged page (unfiltered and filtered) for the PR.
