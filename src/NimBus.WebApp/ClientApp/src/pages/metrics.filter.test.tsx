import type { ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import * as api from "api-client";
import Metrics from "./metrics";

const mocks = vi.hoisted(() => ({
  overview: vi.fn(),
  latency: vi.fn(),
  timeseries: vi.fn(),
  byEventType: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual =
    await vi.importActual<typeof import("api-client")>("api-client");
  class FakeClient {
    getMetricsOverview = mocks.overview;
    getMetricsLatency = mocks.latency;
    getMetricsTimeseries = mocks.timeseries;
    getMetricsTimeseriesByEventtype = mocks.byEventType;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

// Only the activity chart draws a BarChart here (the per-type chart is mocked
// below); expose its rows so the test can read what it would plot.
vi.mock("recharts", () => {
  const Nothing = () => null;
  return {
    Bar: Nothing,
    BarChart: ({ data }: { data: unknown[] }) => (
      <div data-testid="activity-rows" data-rows={JSON.stringify(data)} />
    ),
    CartesianGrid: Nothing,
    ResponsiveContainer: ({ children }: { children?: ReactNode }) => (
      <>{children}</>
    ),
    Tooltip: Nothing,
    XAxis: Nothing,
    YAxis: Nothing,
  };
});

vi.mock("components/metrics/event-types", async () => ({
  ...(await vi.importActual<typeof import("components/metrics/event-types")>(
    "components/metrics/event-types",
  )),
  PublishedByEventTypeChart: () => null,
}));

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

function resolveTwoEventTypes() {
  mocks.overview.mockResolvedValue({
    published: [
      { endpointId: "crm", eventTypeId: "OrderPlaced", count: 5 },
      { endpointId: "erp", eventTypeId: "InvoiceSent", count: 9 },
    ],
    handled: [
      { endpointId: "erp-sub", eventTypeId: "OrderPlaced", count: 3 },
      { endpointId: "crm-sub", eventTypeId: "InvoiceSent", count: 8 },
    ],
    failed: [{ endpointId: "erp-sub", eventTypeId: "OrderPlaced", count: 1 }],
  } as unknown as api.MetricsOverview);
  mocks.latency.mockResolvedValue({
    latencies: [
      {
        endpointId: "erp-sub",
        eventTypeId: "OrderPlaced",
        queue: { avgMs: 10, count: 3 },
        processing: { avgMs: 50, maxMs: 80, count: 3 },
      },
      {
        endpointId: "crm-sub",
        eventTypeId: "InvoiceSent",
        queue: { avgMs: 20, count: 8 },
        processing: { avgMs: 90, maxMs: 120, count: 8 },
      },
    ],
  } as unknown as api.LatencyOverview);
  mocks.timeseries.mockResolvedValue({
    bucketSize: "hour",
    dataPoints: [
      { timestamp: "2026-08-10T09", published: 0, handled: 0, failed: 0 },
      { timestamp: "2026-08-10T10", published: 14, handled: 11, failed: 1 },
    ],
  } as unknown as api.TimeSeriesOverview);
  mocks.byEventType.mockResolvedValue({
    bucketSize: "hour",
    series: [
      {
        eventTypeId: "InvoiceSent",
        total: 9,
        dataPoints: [
          { timestamp: "2026-08-10T10", published: 9, handled: 8, failed: 0 },
        ],
      },
      {
        eventTypeId: "OrderPlaced",
        total: 5,
        dataPoints: [
          { timestamp: "2026-08-10T10", published: 5, handled: 3, failed: 1 },
        ],
      },
    ],
  } as unknown as api.EventTypeTimeSeriesOverview);
}

function renderAt(url: string) {
  render(
    <MemoryRouter initialEntries={[url]}>
      <Metrics />
    </MemoryRouter>,
  );
}

const activityRows = () =>
  JSON.parse(
    screen.getByTestId("activity-rows").getAttribute("data-rows") ?? "[]",
  );

describe("Metrics page event-type filter", () => {
  it("shows the whole bus without a filter, on one page", async () => {
    resolveTwoEventTypes();
    renderAt("/metrics");
    await screen.findByText("11 handled · 1 failed");

    expect(screen.queryByRole("tab")).toBeNull();
    expect(screen.getAllByText("crm-sub").length).toBeGreaterThan(0);
    expect(activityRows()[1]).toEqual({
      timestamp: "2026-08-10T10",
      published: 14,
      handled: 11,
      failed: 1,
    });
    // The event types table is a section of the page.
    expect(screen.getByLabelText(/search event types/i)).toBeTruthy();
  });

  it("narrows every card to the selected event types", async () => {
    resolveTwoEventTypes();
    renderAt("/metrics?types=OrderPlaced");
    await screen.findByText("3 handled · 1 failed");

    // Endpoint cards and latency table drop the other type's endpoints.
    expect(screen.queryByText("crm-sub")).toBeNull();
    expect(screen.queryByText("erp")).toBeNull();
    expect(screen.getAllByText("erp-sub").length).toBeGreaterThan(0);
    // Activity sums the selected types per bucket on the bus-wide axis.
    expect(activityRows()).toEqual([
      { timestamp: "2026-08-10T09", published: 0, handled: 0, failed: 0 },
      { timestamp: "2026-08-10T10", published: 5, handled: 3, failed: 1 },
    ]);
    expect(
      screen.getByRole("button", { name: "Event type" }).textContent,
    ).toContain("OrderPlaced");
  });

  it("applies the filter from a former By event type tab link, and resets", async () => {
    resolveTwoEventTypes();
    renderAt("/metrics?tab=by-event-type&types=OrderPlaced");
    await screen.findByText("3 handled · 1 failed");

    fireEvent.click(screen.getByRole("button", { name: "Reset filters" }));
    await waitFor(() =>
      expect(screen.getByText("11 handled · 1 failed")).toBeTruthy(),
    );
    expect(screen.queryByRole("button", { name: "Reset filters" })).toBeNull();
  });
});
