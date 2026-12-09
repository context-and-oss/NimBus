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
import type { Moment } from "moment";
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

// recharts needs layout jsdom doesn't have; the charts aren't under test here.
vi.mock("recharts", () => {
  const Pass = ({ children }: { children?: ReactNode }) => <>{children}</>;
  const Nothing = () => null;
  return {
    Bar: Nothing,
    BarChart: Pass,
    CartesianGrid: Nothing,
    Legend: Nothing,
    Line: Nothing,
    LineChart: Pass,
    ResponsiveContainer: Pass,
    Tooltip: Nothing,
    XAxis: Nothing,
    YAxis: Nothing,
  };
});

// The event-type chart reads the theme; its own tests cover it.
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

function resolveAll() {
  mocks.overview.mockResolvedValue(new api.MetricsOverview());
  mocks.latency.mockResolvedValue(null);
  mocks.timeseries.mockResolvedValue(null);
  mocks.byEventType.mockResolvedValue(null);
}

const iso = (m: Moment | undefined) => m?.toISOString();

const openTimePill = () =>
  fireEvent.click(screen.getByRole("button", { name: "Time range" }));

describe("Metrics page time range", () => {
  it("picks the range from the Failed page's time pill, not a segmented control", async () => {
    resolveAll();
    render(
      <MemoryRouter>
        <Metrics />
      </MemoryRouter>,
    );
    await waitFor(() => expect(mocks.overview).toHaveBeenCalledTimes(1));

    expect(screen.queryByRole("button", { name: "7d" })).toBeNull();
    const pill = screen.getByRole("button", { name: "Time range" });
    expect(pill.textContent).toContain("Last 24 hours");
    openTimePill();
    expect(
      screen
        .getByRole("button", { name: "Last 24 hours" })
        .getAttribute("aria-pressed"),
    ).toBe("true");
    expect(screen.getByRole("button", { name: "Custom…" })).toBeTruthy();
  });

  it("loads every card for a custom range, and a preset returns to the period", async () => {
    resolveAll();
    render(
      <MemoryRouter>
        <Metrics />
      </MemoryRouter>,
    );
    await waitFor(() => expect(mocks.overview).toHaveBeenCalledTimes(1));
    expect(mocks.overview).toHaveBeenLastCalledWith(
      api.Period._1d,
      undefined,
      undefined,
    );

    openTimePill();
    fireEvent.click(screen.getByRole("button", { name: "Custom…" }));
    fireEvent.change(screen.getByLabelText("Start time (local)"), {
      target: { value: "2026-09-20T08:00" },
    });
    fireEvent.change(screen.getByLabelText("End time (local)"), {
      target: { value: "2026-09-21T17:30" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Apply" }));

    await waitFor(() => expect(mocks.overview).toHaveBeenCalledTimes(2));
    const from = new Date(2026, 8, 20, 8, 0).toISOString();
    const to = new Date(2026, 8, 21, 17, 30).toISOString();
    for (const call of [
      mocks.overview,
      mocks.latency,
      mocks.timeseries,
      mocks.byEventType,
    ]) {
      const [, f, t] = call.mock.lastCall as [api.Period, Moment, Moment];
      expect([iso(f), iso(t)]).toEqual([from, to]);
    }
    expect(
      screen.getByRole("button", { name: "Time range" }).textContent,
    ).toContain("20/09/2026 08:00 – 21/09/2026 17:30");

    openTimePill();
    fireEvent.click(screen.getByRole("button", { name: "Last 7 days" }));
    await waitFor(() => expect(mocks.overview).toHaveBeenCalledTimes(3));
    expect(mocks.overview).toHaveBeenLastCalledWith(
      api.Period._7d,
      undefined,
      undefined,
    );
    expect(
      screen.getByRole("button", { name: "Time range" }).textContent,
    ).toContain("Last 7 days");
  });

  it("restores the range from the URL, and Reset filters drops a custom range", async () => {
    resolveAll();
    const from = new Date(2026, 8, 20, 8, 0).toISOString();
    const to = new Date(2026, 8, 21, 17, 30).toISOString();
    render(
      <MemoryRouter
        initialEntries={[
          `/metrics?period=7d&rangeStart=${encodeURIComponent(from)}&rangeEnd=${encodeURIComponent(to)}`,
        ]}
      >
        <Metrics />
      </MemoryRouter>,
    );
    await waitFor(() => expect(mocks.overview).toHaveBeenCalledTimes(1));
    const [, f, t] = mocks.overview.mock.lastCall as [
      api.Period,
      Moment,
      Moment,
    ];
    expect([iso(f), iso(t)]).toEqual([from, to]);

    fireEvent.click(screen.getByRole("button", { name: "Reset filters" }));
    await waitFor(() => expect(mocks.overview).toHaveBeenCalledTimes(2));
    expect(mocks.overview).toHaveBeenLastCalledWith(
      api.Period._7d,
      undefined,
      undefined,
    );
    expect(screen.queryByRole("button", { name: "Reset filters" })).toBeNull();
  });

  it("caps Latency by route to the top 10 slowest routes while KPIs cover every route", async () => {
    mocks.overview.mockResolvedValue(new api.MetricsOverview());
    mocks.timeseries.mockResolvedValue(null);
    mocks.byEventType.mockResolvedValue(null);
    mocks.latency.mockResolvedValue({
      latencies: Array.from({ length: 12 }, (_, idx) => ({
        endpointId: `ep-${String(idx + 1).padStart(2, "0")}`,
        eventTypeId: `Event${idx + 1}`,
        queue: { avgMs: 10, count: 5 },
        processing: { avgMs: 100 + idx * 10, maxMs: 200 + idx * 100, count: 5 },
      })),
    } as unknown as api.LatencyOverview);

    render(
      <MemoryRouter>
        <Metrics />
      </MemoryRouter>,
    );

    await screen.findByText(/top 10 of 12/i);
    // Hero KPI still reports all 12 routes in scope.
    expect(screen.getByText("processing · 12 routes")).toBeTruthy();
    // Highest maxMs routes (ep-12 down to ep-03) are rendered; slowest two (ep-01, ep-02) are omitted.
    expect(screen.getByText("ep-12")).toBeTruthy();
    expect(screen.getByText("ep-03")).toBeTruthy();
    expect(screen.queryByText("ep-02")).toBeNull();
    expect(screen.queryByText("ep-01")).toBeNull();
  });

  it("ignores stale responses when switching intervals before an earlier request settles", async () => {
    let resolveSlowOverview!: (v: api.MetricsOverview) => void;
    const slowOverview = new Promise<api.MetricsOverview>((resolve) => {
      resolveSlowOverview = resolve;
    });

    mocks.overview
      .mockReturnValueOnce(slowOverview)
      .mockResolvedValueOnce({
        published: [],
        handled: [{ endpointId: "fast-ep", eventTypeId: "FastEvt", count: 7 }],
        failed: [],
      } as unknown as api.MetricsOverview);
    mocks.latency.mockResolvedValue(null);
    mocks.timeseries.mockResolvedValue(null);
    mocks.byEventType.mockResolvedValue(null);

    render(
      <MemoryRouter>
        <Metrics />
      </MemoryRouter>,
    );

    // Switch to 1h before the initial 1d request finishes.
    openTimePill();
    fireEvent.click(screen.getByRole("button", { name: "Last hour" }));
    await screen.findByText("7 handled · 0 failed");

    // Now the earlier 1d request resolves late; it must not overwrite the 1h view.
    resolveSlowOverview({
      published: [],
      handled: [{ endpointId: "stale-ep", eventTypeId: "StaleEvt", count: 999 }],
      failed: [],
    } as unknown as api.MetricsOverview);

    await waitFor(() => {
      expect(screen.getByText("7 handled · 0 failed")).toBeTruthy();
    });
    expect(screen.queryByText("999 handled · 0 failed")).toBeNull();
  });
});
