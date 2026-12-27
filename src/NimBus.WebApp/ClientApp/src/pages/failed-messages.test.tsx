import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { MemoryRouter, useNavigate } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import type { ITableHeadAction, ITableRow } from "components/data-table";
import { ToastProvider } from "components/ui";
// Imported once with the file (the mocks are hoisted above it), so no test's timeout pays for
// transforming the page's module graph.
import FailedMessages from "./failed-messages";

const mocks = vi.hoisted(() => ({
  histogram: vi.fn(),
  search: vi.fn(),
  errorGroups: vi.fn(),
  statusCounts: vi.fn(),
  sessions: vi.fn(),
  resubmit: vi.fn(),
  skip: vi.fn(),
  report: vi.fn(),
  access: vi.fn(),
  appStats: vi.fn(),
  // When the panel first shows this text, it presses Next from a layout effect.
  nextOnShow: undefined as string | undefined,
}));

const captured: {
  rows?: ITableRow[];
  headActions?: ITableHeadAction[];
  panelBusy?: boolean;
} = {};
vi.mock("components/data-table", async () => {
  const actual = await vi.importActual<typeof import("components/data-table")>(
    "components/data-table",
  );
  return {
    ...actual,
    default: (props: {
      rows: ITableRow[];
      headActions?: ITableHeadAction[];
    }) => {
      captured.rows = props.rows;
      captured.headActions = props.headActions;
      return <div data-testid="data-table-stub" />;
    },
  };
});

// The chart is recharts (no layout in jsdom); expose its window callback as buttons: a
// clicked bar is one 1d bucket, a brushed range spans several.
vi.mock("components/failed-messages/failed-histogram", () => ({
  default: (props: {
    onWindowChange: (w: { from: Date; to: Date } | undefined) => void;
  }) => (
    <>
      <button
        type="button"
        onClick={() =>
          props.onWindowChange({
            from: new Date("2026-09-25T06:00:00.000Z"),
            to: new Date("2026-09-25T07:00:00.000Z"),
          })
        }
      >
        select-bar
      </button>
      <button
        type="button"
        onClick={() =>
          props.onWindowChange({
            from: new Date("2026-09-25T02:00:00.000Z"),
            to: new Date("2026-09-25T09:00:00.000Z"),
          })
        }
      >
        brush-range
      </button>
    </>
  ),
}));

// The panel's own loading is covered by its tests; here it only shows what it was opened on.
vi.mock("components/failed-messages/failure-detail-panel", async () => {
  const { useLayoutEffect } =
    await vi.importActual<typeof import("react")>("react");
  return {
      default: function PanelStub(props: {
        endpointId: string;
        eventId: string;
        busy?: boolean;
        position?: { index: number; total: number };
        onNext?: () => void;
        onPrevious?: () => void;
        onClose: () => void;
        onAct: (action: "Resubmit" | "Skip", e: api.Event) => void;
      }) {
        captured.panelBusy = props.busy;
        const text = `panel ${props.endpointId}/${props.eventId} ${
          props.position
            ? `${props.position.index} of ${props.position.total}`
            : "not listed"
        }`;
        // A layout effect runs after a commit but before that commit's passive effects: where a
        // real click lands when the page commits outside act on a busy machine.
        useLayoutEffect(() => {
          if (text !== mocks.nextOnShow) return;
          mocks.nextOnShow = undefined;
          props.onNext?.();
        });
        return (
          <div data-testid="panel">
            <span>{text}</span>
            <button type="button" disabled={!props.onNext} onClick={props.onNext}>
              panel-next
            </button>
            <button
              type="button"
              disabled={!props.onPrevious}
              onClick={props.onPrevious}
            >
              panel-previous
            </button>
            <button
              type="button"
              disabled={props.busy}
              onClick={() =>
                props.onAct(
                  "Resubmit",
                  new api.Event({
                    eventId: props.eventId,
                    endpointId: props.endpointId,
                    lastMessageId: `m-${props.eventId}`,
                  }),
                )
              }
            >
              panel-resubmit
            </button>
            <button
              type="button"
              disabled={props.busy}
              onClick={() =>
                props.onAct(
                  "Skip",
                  new api.Event({
                    eventId: props.eventId,
                    endpointId: props.endpointId,
                    lastMessageId: `m-${props.eventId}`,
                  }),
                )
              }
            >
              panel-skip
            </button>
          </div>
        );
      },
  };
});

vi.mock("hooks/use-access", async () => {
  const actual =
    await vi.importActual<typeof import("hooks/use-access")>(
      "hooks/use-access",
    );
  return {
    ...actual,
    useAccess: () => ({ access: mocks.access() }),
  };
});

vi.mock("api-client", async () => {
  const actual =
    await vi.importActual<typeof import("api-client")>("api-client");
  class FakeClient {
    postFailedHistogram = mocks.histogram;
    postFailedSearch = mocks.search;
    postFailedErrorGroups = mocks.errorGroups;
    getEndpointStatusCountAll = mocks.statusCounts;
    postEndpointSessionsBatch = mocks.sessions;
    postResubmitEventIds = mocks.resubmit;
    postSkipEventIds = mocks.skip;
    postReportEvent = mocks.report;
    getApiAppStats = mocks.appStats;
    getEndpointsAll = () => Promise.resolve(["Crm", "Erp"]);
    getEventTypes = () => Promise.resolve([]);
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

const event = (eventId: string, endpointId: string, sessionId: string) =>
  new api.Event({
    eventId,
    endpointId,
    sessionId,
    lastMessageId: `m-${eventId}`,
    eventTypeId: "OrderPlaced",
    resolutionStatus: api.ResolutionStatus.Failed,
    updatedAt: moment("2026-09-25T07:00:00Z"),
    messageContent: new api.MessageContent({
      errorContent: new api.ErrorContent({
        errorText: "HttpRequestException: 503",
      }),
    }),
  });

const histogram = new api.FailedHistogram({
  bucketMinutes: 360,
  buckets: [],
  truncated: false,
  totals: new api.FailedHistogramTotals({
    failed: 3,
    deadLettered: 1,
    unsupported: 0,
    byEndpoint: [
      new api.FailedEndpointTotals({
        endpointId: "Crm",
        failed: 2,
        deadLettered: 1,
        unsupported: 0,
      }),
      new api.FailedEndpointTotals({
        endpointId: "Erp",
        failed: 1,
        deadLettered: 0,
        unsupported: 0,
      }),
    ],
  }),
});

const listItems = () =>
  within(screen.getByRole("list", { name: "Failures" })).queryAllByRole(
    "listitem",
  );

const renderPage = (url = "/Failed") =>
  render(
    <ToastProvider>
      <MemoryRouter initialEntries={[url]}>
        <FailedMessages />
      </MemoryRouter>
    </ToastProvider>,
  );

beforeEach(() => {
  sessionStorage.clear();
  mocks.histogram.mockResolvedValue(histogram);
  mocks.search.mockResolvedValue(
    new api.SearchResponse({
      events: [
        event("e1", "Crm", "s1"),
        event("e2", "Erp", "s2"),
        event("e3", "Crm", "s3"),
      ],
    }),
  );
  mocks.errorGroups.mockResolvedValue(
    new api.FailedErrorGroups({ groups: [], total: 0, truncated: false }),
  );
  mocks.statusCounts.mockResolvedValue([]);
  mocks.sessions.mockResolvedValue([]);
  mocks.resubmit.mockResolvedValue(undefined);
  mocks.skip.mockResolvedValue(undefined);
  mocks.report.mockResolvedValue(undefined);
  mocks.access.mockReturnValue(null);
  mocks.appStats.mockResolvedValue({});
});

afterEach(() => {
  cleanup();
  captured.rows = undefined;
  captured.headActions = undefined;
  captured.panelBusy = undefined;
  mocks.nextOnShow = undefined;
  vi.clearAllMocks();
});

describe("Failed messages page", () => {
  it("loads the chart for the range and the list within it", async () => {
    renderPage();

    await waitFor(() => expect(listItems()).toHaveLength(3));
    const histogramRequest = mocks.histogram.mock
      .calls[0][0] as api.FailedHistogramRequest;
    expect(histogramRequest.period).toBe(api.Period._1d);
    expect(histogramRequest.filter?.updatedAtFrom).toBeUndefined();

    const searchRequest = mocks.search.mock
      .calls[0][0] as api.FailedSearchRequest;
    expect(searchRequest.filter?.updatedAtFrom).toBeDefined();
    expect(screen.queryByTestId("data-table-stub")).toBeNull();
  });

  it("shows the table when View as is Table", async () => {
    renderPage("/Failed?display=table");

    await waitFor(() => expect(captured.rows?.length).toBe(3));
    expect(captured.rows?.[0].route).toBe(
      "/Message/Index/Crm/e1/0?from=failed",
    );
    expect(screen.queryByRole("list", { name: "Failures" })).toBeNull();
  });

  it("switches between items and table through the View as pill without reloading", async () => {
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(screen.getByRole("button", { name: "View as" }));
    fireEvent.click(screen.getByRole("button", { name: "Table", exact: true }));
    expect(await screen.findByTestId("data-table-stub")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "View as" }));
    fireEvent.click(
      screen.getByRole("button", { name: "Individual items", exact: true }),
    );
    await waitFor(() => expect(listItems()).toHaveLength(3));
    expect(mocks.search).toHaveBeenCalledTimes(1);
    expect(mocks.histogram).toHaveBeenCalledTimes(1);
  });

  it("clears a brushed window when the current time preset is selected again", async () => {
    renderPage(
      "/Failed?windowStart=2026-09-25T06:00:00.000Z&windowEnd=2026-09-25T07:00:00.000Z",
    );
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(1));

    fireEvent.click(screen.getByRole("button", { name: "Time range" }));
    fireEvent.click(screen.getByRole("button", { name: "Last 24 hours" }));

    await waitFor(() =>
      expect(screen.queryByLabelText("Clear time window")).toBeNull(),
    );
    expect(mocks.search).toHaveBeenCalledTimes(2);
    expect(mocks.histogram).toHaveBeenCalledTimes(1);
    expect(
      mocks.search.mock.calls[1][0].filter.updatedAtFrom.toISOString(),
    ).not.toBe("2026-09-25T06:00:00.000Z");
  });

  it("refreshes an unchanged search", async () => {
    renderPage();
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(1));

    fireEvent.keyDown(screen.getByLabelText("Search failures"), {
      key: "Enter",
    });

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));
    expect(mocks.histogram).toHaveBeenCalledTimes(2);
  });

  it("resubmits an item and removes it from the list", async () => {
    mocks.search
      .mockResolvedValueOnce(
        new api.SearchResponse({
          events: [event("e1", "Crm", "s1"), event("e2", "Erp", "s2")],
        }),
      )
      .mockResolvedValue(
        new api.SearchResponse({ events: [event("e2", "Erp", "s2")] }),
      );
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(2));

    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Resubmit" }),
    );

    expect(mocks.resubmit).toHaveBeenCalledWith("e1", "m-e1");
    await waitFor(() => expect(listItems()).toHaveLength(1));
    expect(within(listItems()[0]).getByText("e2")).toBeTruthy();
  });

  it("narrows the list, but not the chart, to a selected bar", async () => {
    renderPage();
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(1));

    fireEvent.click(screen.getByText("select-bar"));

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));
    const request = mocks.search.mock.calls[1][0] as api.FailedSearchRequest;
    expect(request.filter?.updatedAtFrom?.toISOString()).toBe(
      "2026-09-25T06:00:00.000Z",
    );
    expect(request.filter?.updatedAtTo?.toISOString()).toBe(
      "2026-09-25T06:59:59.999Z",
    );
    expect(mocks.histogram).toHaveBeenCalledTimes(1);
    expect(screen.getByLabelText("Clear time window")).toBeTruthy();
  });

  it("narrows the list to a brushed range, and clears it again", async () => {
    renderPage();
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(1));

    fireEvent.click(screen.getByText("brush-range"));

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));
    const narrowed = mocks.search.mock.calls[1][0] as api.FailedSearchRequest;
    expect(narrowed.filter?.updatedAtFrom?.toISOString()).toBe(
      "2026-09-25T02:00:00.000Z",
    );
    expect(narrowed.filter?.updatedAtTo?.toISOString()).toBe(
      "2026-09-25T08:59:59.999Z",
    );

    fireEvent.click(screen.getByLabelText("Clear time window"));

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(3));
    const cleared = mocks.search.mock.calls[2][0] as api.FailedSearchRequest;
    expect(cleared.filter?.updatedAtFrom?.toISOString()).not.toBe(
      "2026-09-25T02:00:00.000Z",
    );
    expect(mocks.histogram).toHaveBeenCalledTimes(1);
  });

  it("reads a legacy bar link as the list window", async () => {
    renderPage("/Failed?period=7d&bucket=2026-09-25T06:00:00.000Z");

    await waitFor(() => expect(mocks.search).toHaveBeenCalled());
    const request = mocks.search.mock.calls[0][0] as api.FailedSearchRequest;
    expect(request.filter?.updatedAtFrom?.toISOString()).toBe(
      "2026-09-25T06:00:00.000Z",
    );
    expect(request.filter?.updatedAtTo?.toISOString()).toBe(
      "2026-09-25T11:59:59.999Z",
    );
  });

  it("charts a custom range and lists the failures in its whole buckets", async () => {
    renderPage(
      "/Failed?rangeStart=2026-09-20T08:10:00.000Z&rangeEnd=2026-09-21T08:10:00.000Z",
    );

    await waitFor(() => expect(mocks.search).toHaveBeenCalled());
    const histogramRequest = mocks.histogram.mock
      .calls[0][0] as api.FailedHistogramRequest;
    expect(histogramRequest.from?.toISOString()).toBe(
      "2026-09-20T08:10:00.000Z",
    );
    expect(histogramRequest.to?.toISOString()).toBe("2026-09-21T08:10:00.000Z");

    // A day fits 48 half-hour bars, so the list covers 08:00 to 08:30 the next day, like the chart.
    const request = mocks.search.mock.calls[0][0] as api.FailedSearchRequest;
    expect(request.filter?.updatedAtFrom?.toISOString()).toBe(
      "2026-09-20T08:00:00.000Z",
    );
    expect(request.filter?.updatedAtTo?.toISOString()).toBe(
      "2026-09-21T08:29:59.999Z",
    );
  });

  it("searches IDs and error text from the one search box", async () => {
    renderPage();
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(1));

    const box = screen.getByLabelText("Search failures");
    fireEvent.change(box, { target: { value: "session:s1 timeout 503" } });
    fireEvent.keyDown(box, { key: "Enter" });

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));
    const request = mocks.search.mock.calls[1][0] as api.FailedSearchRequest;
    expect(request.filter?.sessionId).toBe("s1");
    expect(request.filter?.errorText).toBe("timeout 503");
    expect(request.filter?.eventId).toBeUndefined();
    const chart = mocks.histogram.mock.calls.at(
      -1,
    )![0] as api.FailedHistogramRequest;
    expect(chart.filter?.sessionId).toBe("s1");
  });

  it("filters by status from a legend tile", async () => {
    renderPage();
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(1));

    const totals = screen.getByLabelText("Totals");
    fireEvent.click(
      within(totals).getByRole("button", { name: /DeadLettered/ }),
    );

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));
    const request = mocks.search.mock.calls[1][0] as api.FailedSearchRequest;
    expect(request.filter?.statuses).toEqual([
      api.Statuses.Failed,
      api.Statuses.Unsupported,
    ]);
  });

  it("asks each endpoint once for the sessions its failures block", async () => {
    renderPage();

    await waitFor(() => expect(mocks.sessions).toHaveBeenCalledTimes(2));
    const calls = Object.fromEntries(
      mocks.sessions.mock.calls.map(([ep, ids]) => [ep, ids]),
    );
    expect(calls.Crm).toEqual(["s1", "s3"]);
    expect(calls.Erp).toEqual(["s2"]);
  });

  it("groups failures by error in the By error view", async () => {
    renderPage("/Failed?view=error");

    await waitFor(() => expect(mocks.errorGroups).toHaveBeenCalledTimes(1));
    expect(mocks.search).not.toHaveBeenCalled();
    expect(screen.getByText("No failures to group")).toBeTruthy();
  });

  it("offers the classification groupings only while failure intelligence is on", async () => {
    renderPage();
    await waitFor(() => expect(mocks.histogram).toHaveBeenCalled());
    await waitFor(() => expect(listItems()).toHaveLength(3));

    expect(screen.getByRole("tab", { name: "Group by error" })).toBeTruthy();
    expect(screen.queryByRole("tab", { name: "Group by cause" })).toBeNull();
    expect(screen.queryByRole("tab", { name: "Group by guidance" })).toBeNull();
    expect(screen.queryByRole("tab", { name: "Group by origin" })).toBeNull();
  });

  it("groups by the saved likely cause from its tab", async () => {
    mocks.histogram.mockResolvedValue(
      new api.FailedHistogram({ ...histogram, classificationsAvailable: true }),
    );
    renderPage();

    fireEvent.click(await screen.findByRole("tab", { name: "Group by cause" }));

    await waitFor(() => expect(mocks.errorGroups).toHaveBeenCalledTimes(1));
    expect(mocks.errorGroups.mock.calls[0][0].groupBy).toBe(
      api.InsightsPerspective.Cause,
    );
    expect(
      screen
        .getByRole("tab", { name: "Group by cause" })
        .getAttribute("aria-selected"),
    ).toBe("true");
  });

  it.each([
    ["error", api.InsightsPerspective.ErrorPattern],
    ["guidance", api.InsightsPerspective.Guidance],
    ["origin", api.InsightsPerspective.FaultOrigin],
  ])("asks for the %s grouping from a deep link", async (view, groupBy) => {
    renderPage(`/Failed?view=${view}`);

    await waitFor(() => expect(mocks.errorGroups).toHaveBeenCalledTimes(1));
    expect(mocks.errorGroups.mock.calls[0][0].groupBy).toBe(groupBy);
    expect(mocks.search).not.toHaveBeenCalled();
  });

  it("drills from the By endpoint view into one endpoint's failures", async () => {
    renderPage("/Failed?view=endpoint");
    await waitFor(() => expect(screen.getByText("Crm")).toBeTruthy());

    fireEvent.click(
      screen.getAllByRole("button", { name: "Show failures" })[0],
    );

    await waitFor(() => expect(mocks.search).toHaveBeenCalled());
    const request = mocks.search.mock.calls.at(
      -1,
    )![0] as api.FailedSearchRequest;
    expect(request.filter?.endpointIds).toEqual(["Crm"]);
  });

  it("opens a failure in the details panel and closes it with Escape", async () => {
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(
      within(listItems()[1]).getByRole("link", { name: /- FAILED$/ }),
    );

    expect(await screen.findByText("panel Erp/e2 2 of 3")).toBeTruthy();
    expect(
      screen.getByRole("dialog", { name: "Transaction details" }),
    ).toBeTruthy();

    fireEvent.keyDown(document, { key: "Escape" });

    await waitFor(() => expect(screen.queryByTestId("panel")).toBeNull());
  });

  it("opens the panel from a deep link and steps through the list", async () => {
    renderPage("/Failed?open=Crm/e3");

    expect(await screen.findByText("panel Crm/e3 3 of 3")).toBeTruthy();
    expect((screen.getByText("panel-next") as HTMLButtonElement).disabled).toBe(
      true,
    );

    fireEvent.click(screen.getByText("panel-previous"));

    expect(await screen.findByText("panel Erp/e2 2 of 3")).toBeTruthy();
  });

  it("loads the next page when Next runs past the last loaded failure", async () => {
    mocks.search
      .mockResolvedValueOnce(
        new api.SearchResponse({
          events: [event("e1", "Crm", "s1"), event("e2", "Erp", "s2")],
          continuationToken: "page-2",
        }),
      )
      .mockResolvedValueOnce(
        new api.SearchResponse({ events: [event("e3", "Crm", "s3")] }),
      );
    renderPage("/Failed?open=Erp/e2");
    expect(await screen.findByText("panel Erp/e2 2 of 2")).toBeTruthy();

    fireEvent.click(screen.getByText("panel-next"));

    expect(await screen.findByText("panel Crm/e3 3 of 3")).toBeTruthy();
    const request = mocks.search.mock.calls[1][0] as api.FailedSearchRequest;
    expect(request.continuationToken).toBe("page-2");
  });

  it("loads the next page when Next lands before the page's effects have run", async () => {
    mocks.search
      .mockResolvedValueOnce(
        new api.SearchResponse({
          events: [event("e1", "Crm", "s1"), event("e2", "Erp", "s2")],
          continuationToken: "page-2",
        }),
      )
      .mockResolvedValueOnce(
        new api.SearchResponse({ events: [event("e3", "Crm", "s3")] }),
      );
    mocks.nextOnShow = "panel Erp/e2 2 of 2";

    renderPage("/Failed?open=Erp/e2");

    expect(await screen.findByText("panel Crm/e3 3 of 3")).toBeTruthy();
    expect(mocks.search).toHaveBeenCalledTimes(2);
  });

  it.each(["close", "previous"])(
    "does not advance a pending Next request after %s",
    async (navigation) => {
      let finishPage!: (response: api.SearchResponse) => void;
      const nextPage = new Promise<api.SearchResponse>((resolve) => {
        finishPage = resolve;
      });
      mocks.search
        .mockResolvedValueOnce(
          new api.SearchResponse({
            events: [event("e1", "Crm", "s1"), event("e2", "Erp", "s2")],
            continuationToken: "page-2",
          }),
        )
        .mockReturnValueOnce(nextPage);
      renderPage("/Failed?open=Erp/e2");
      expect(await screen.findByText("panel Erp/e2 2 of 2")).toBeTruthy();

      fireEvent.click(screen.getByText("panel-next"));
      await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));
      if (navigation === "close") {
        fireEvent.keyDown(document, { key: "Escape" });
        await waitFor(() => expect(screen.queryByTestId("panel")).toBeNull());
      } else {
        fireEvent.click(screen.getByText("panel-previous"));
        expect(await screen.findByText("panel Crm/e1 1 of 2")).toBeTruthy();
      }

      await act(async () => {
        finishPage(
          new api.SearchResponse({ events: [event("e3", "Crm", "s3")] }),
        );
        await nextPage;
      });
      expect(listItems()).toHaveLength(3);
      if (navigation === "close")
        expect(screen.queryByTestId("panel")).toBeNull();
      else expect(screen.getByText("panel Crm/e1 1 of 3")).toBeTruthy();
    },
  );

  it("resubmits from the panel and moves on to the next failure", async () => {
    renderPage("/Failed?open=Crm/e1");
    expect(await screen.findByText("panel Crm/e1 1 of 3")).toBeTruthy();

    fireEvent.click(screen.getByText("panel-resubmit"));

    expect(mocks.resubmit).toHaveBeenCalledWith("e1", "m-e1");
    expect(await screen.findByText(/panel Erp\/e2/)).toBeTruthy();
  });

  it("closes the panel after acting on a failure that is not in the loaded list", async () => {
    renderPage("/Failed?open=Crm/zzz");
    expect(await screen.findByText("panel Crm/zzz not listed")).toBeTruthy();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(screen.getByText("panel-resubmit"));

    expect(mocks.resubmit).toHaveBeenCalledWith("zzz", "m-zzz");
    await waitFor(() => expect(screen.queryByTestId("panel")).toBeNull());
    expect(screen.queryByText(/panel Crm\/e1/)).toBeNull();
  });

  it("resubmits a table row and removes it from the list", async () => {
    // After the resubmit the page reloads; the server no longer lists e1.
    mocks.search
      .mockResolvedValueOnce(
        new api.SearchResponse({
          events: [
            event("e1", "Crm", "s1"),
            event("e2", "Erp", "s2"),
            event("e3", "Crm", "s3"),
          ],
        }),
      )
      .mockResolvedValue(
        new api.SearchResponse({
          events: [event("e2", "Erp", "s2"), event("e3", "Crm", "s3")],
        }),
      );
    renderPage("/Failed?display=table");
    await waitFor(() => expect(captured.rows?.length).toBe(3));

    const resubmit = captured.rows![0].bodyActions!.find(
      (a) => a.name === "Resubmit",
    )!;
    resubmit.onClick();

    expect(mocks.resubmit).toHaveBeenCalledWith("e1", "m-e1");
    await waitFor(() =>
      expect(captured.rows?.some((r) => r.id === "Crm/e1")).toBe(false),
    );
  });

  it("shows an error alert instead of 0 failures when the histogram fails to load", async () => {
    mocks.histogram.mockRejectedValueOnce(new Error("Storage offline"));
    renderPage();

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("Could not load failures over time");
    expect(alert.textContent).toContain("Storage offline");

    fireEvent.click(within(alert).getByRole("button", { name: "Retry" }));
    await waitFor(() => expect(mocks.histogram).toHaveBeenCalledTimes(2));
  });

  it("shows an error alert instead of an empty state when error groups fail to load", async () => {
    mocks.errorGroups.mockRejectedValueOnce(new Error("Timeout"));
    renderPage("/Failed?view=error");

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("Could not group failures");
    expect(screen.queryByText("No failures to group")).toBeNull();
  });

  // The refusal the three operations give a caller who may not search these endpoints by error text.
  const errorTextRefusal = () => {
    const problem = {
      status: 403,
      title: "Forbidden",
      code: "ErrorTextSearchRequiresPiiReader",
      detail:
        "Searching error text requires PiiReader. A site Owner can grant it on the Access Control page. Clear the error text to continue with your other filters.",
    };
    return new api.SwaggerException(
      "Forbidden",
      403,
      JSON.stringify(problem),
      {},
      api.ProblemDetails.fromJS(problem),
    );
  };

  it.each([
    ["the list from a link", "list", false],
    ["a grouping from a link", "error", false],
    ["the list restored in the session", "list", true],
  ])(
    "explains a refused error text search once for %s, and clears only the error text",
    async (_name, view, restored) => {
      // Like the server: every load that carries the term is refused, any other is answered.
      const answer = (value: unknown) => (body: api.FailedSearchRequest) =>
        body.filter?.errorText
          ? Promise.reject(errorTextRefusal())
          : Promise.resolve(value);
      mocks.histogram.mockImplementation(answer(histogram));
      mocks.search.mockImplementation(
        answer(new api.SearchResponse({ events: [event("e1", "Crm", "s1")] })),
      );
      mocks.errorGroups.mockImplementation(
        answer(
          new api.FailedErrorGroups({ groups: [], total: 0, truncated: false }),
        ),
      );
      if (restored) {
        sessionStorage.setItem(
          "nimbus.failed.filters",
          JSON.stringify({
            endpointId: ["Crm"],
            sessionId: "s1",
            errorText: "Jane",
          }),
        );
      }
      renderPage(
        restored
          ? "/Failed"
          : `/Failed?endpointId=Crm&sessionId=s1&errorText=Jane&view=${view}`,
      );

      await screen.findByText(/requires PiiReader/);
      const alerts = screen.getAllByRole("alert");
      expect(alerts).toHaveLength(1);
      expect(alerts[0].textContent).toContain("on the Access Control page");
      expect(
        within(alerts[0]).queryByRole("button", { name: "Retry" }),
      ).toBeNull();
      expect(
        (screen.getByLabelText("Search failures") as HTMLInputElement).value,
      ).toContain("Jane");

      fireEvent.click(
        within(alerts[0]).getByRole("button", { name: "Clear error text" }),
      );

      await waitFor(() => expect(screen.queryByRole("alert")).toBeNull());
      const chart = mocks.histogram.mock.calls.at(
        -1,
      )![0] as api.FailedHistogramRequest;
      expect(chart.filter?.errorText).toBeUndefined();
      expect(chart.filter?.sessionId).toBe("s1");
      expect(chart.filter?.endpointIds).toEqual(["Crm"]);
      expect(
        screen.getByRole("region", { name: "Failures over time" }),
      ).toBeTruthy();
      if (view === "list") {
        await waitFor(() => expect(listItems()).toHaveLength(1));
      } else {
        expect(
          screen
            .getByRole("tab", { name: "Group by error" })
            .getAttribute("aria-selected"),
        ).toBe("true");
      }
    },
  );

  it.each([
    ["a changed session", "session:s2", false],
    ["a changed session after a refused error text", "session:s2 Jane", true],
  ])(
    "never shows the groups of an earlier filter while those of %s load",
    async (_name, query, refused) => {
      const groupsOf = (name: string) =>
        new api.FailedErrorGroups({
          total: 1,
          truncated: false,
          groups: [
            new api.FailedErrorGroup({
              errorCategory: name,
              count: 1,
              endpoints: ["Crm"],
              eventTypes: ["OrderPlaced"],
              latestOccurrence: moment("2026-09-25T10:00:00Z"),
              exampleErrorText: name,
              subGroups: [],
            }),
          ],
        });
      let deliver: (groups: api.FailedErrorGroups) => void = () => undefined;
      const delayed = new Promise<api.FailedErrorGroups>((resolve) => {
        deliver = resolve;
      });
      mocks.errorGroups.mockImplementation((body) => {
        if (body.filter?.errorText) return Promise.reject(errorTextRefusal());
        return body.filter?.sessionId === "s1"
          ? Promise.resolve(groupsOf("EarlierException"))
          : delayed;
      });
      renderPage("/Failed?view=error&sessionId=s1");
      await screen.findAllByText(/EarlierException/);

      const box = screen.getByLabelText("Search failures");
      fireEvent.change(box, { target: { value: query } });
      fireEvent.keyDown(box, { key: "Enter" });
      if (refused) {
        fireEvent.click(
          await screen.findByRole("button", { name: "Clear error text" }),
        );
      }

      await waitFor(() =>
        expect(mocks.errorGroups).toHaveBeenCalledTimes(refused ? 3 : 2),
      );
      expect(screen.queryByText(/EarlierException/)).toBeNull();
      expect(screen.queryByText("No failures to group")).toBeNull();
      expect(screen.getByLabelText("Loading error groups")).toBeTruthy();

      deliver(groupsOf("CurrentException"));
      expect(
        (await screen.findAllByText(/CurrentException/)).length,
      ).toBeGreaterThan(0);
    },
  );

  // A group with one failure, so its Skip and Report buttons are enabled.
  const groupWith = (name: string, eventId: string) => {
    const summary = {
      count: 1,
      endpoints: ["Crm"],
      eventTypes: ["OrderPlaced"],
      latestOccurrence: moment("2026-09-25T10:00:00Z"),
      exampleErrorText: name,
    };
    return new api.FailedErrorGroups({
      total: 1,
      truncated: false,
      groups: [
        new api.FailedErrorGroup({
          ...summary,
          errorCategory: name,
          subGroups: [
            new api.FailedErrorSubGroup({
              ...summary,
              normalizedPattern: name,
              events: [
                new api.FailedEventRef({
                  eventId,
                  lastMessageId: `m-${eventId}`,
                  endpointId: "Crm",
                  sessionId: "s1",
                  eventTypeId: "OrderPlaced",
                }),
              ],
            }),
          ],
        }),
      ],
    });
  };
  const searchFor = (query: string) => {
    const box = screen.getByLabelText("Search failures");
    fireEvent.change(box, { target: { value: query } });
    fireEvent.keyDown(box, { key: "Enter" });
  };

  it("drops the earlier rows when only the chart has refused the error text yet", async () => {
    mocks.histogram.mockImplementation((body) =>
      body.filter?.errorText
        ? Promise.reject(errorTextRefusal())
        : Promise.resolve(histogram),
    );
    mocks.search.mockImplementation((body) =>
      body.filter?.sessionId === "s1"
        ? Promise.resolve(
            new api.SearchResponse({ events: [event("e1", "Crm", "s1")] }),
          )
        : new Promise(() => undefined),
    );
    renderPage("/Failed?sessionId=s1");
    await waitFor(() => expect(listItems()).toHaveLength(1));
    fireEvent.click(within(listItems()[0]).getByRole("checkbox"));
    expect(screen.getByText(/1 selected/)).toBeTruthy();

    searchFor("session:s2 Jane");
    fireEvent.click(
      await screen.findByRole("button", { name: "Clear error text" }),
    );

    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(3));
    // Only the toolbar's bulk button is left, and nothing is selected for it.
    const resubmits = screen.getAllByRole("button", { name: "Resubmit" });
    expect(resubmits).toHaveLength(1);
    expect((resubmits[0] as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByText(/1 selected/)).toBeNull();
    expect(screen.queryByText("No failures match")).toBeNull();
  });

  it.each([
    ["drops the groups of an earlier window", "10:06:00", false],
    ["keeps the groups in place within the same window", "10:04:30", true],
  ])("%s while a refresh loads", async (_name, time, kept) => {
    vi.useFakeTimers({ toFake: ["Date"] });
    try {
      vi.setSystemTime(new Date("2026-09-25T10:04:00Z"));
      mocks.errorGroups.mockResolvedValueOnce(
        groupWith("EarlierException", "e1"),
      );
      mocks.errorGroups.mockReturnValue(new Promise(() => undefined));
      renderPage("/Failed?view=error&period=1h");
      await screen.findAllByText(/EarlierException/);

      vi.setSystemTime(new Date(`2026-09-25T${time}Z`));
      fireEvent.click(screen.getByRole("button", { name: "Refresh failures" }));

      await waitFor(() => expect(mocks.errorGroups).toHaveBeenCalledTimes(2));
      const [first, second] = mocks.errorGroups.mock.calls.map((c) =>
        c[0].filter.updatedAtTo.toISOString(),
      );
      expect(first === second).toBe(kept);
      expect(screen.queryAllByText(/EarlierException/).length > 0).toBe(kept);
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(["Skip", "Report"])(
    "closes a pending %s of a group when Back changes the search",
    async (action) => {
      mocks.errorGroups.mockImplementation((body) =>
        Promise.resolve(
          body.filter?.sessionId === "s2"
            ? groupWith("LaterException", "e2")
            : groupWith("EarlierException", "e1"),
        ),
      );
      let goBack: () => void = () => undefined;
      const Back = () => {
        const navigate = useNavigate();
        goBack = () => void navigate(-1);
        return null;
      };
      render(
        <ToastProvider>
          <MemoryRouter
            initialEntries={[
              "/Failed?view=error&sessionId=s1",
              "/Failed?view=error&sessionId=s2",
            ]}
            initialIndex={1}
          >
            <Back />
            <FailedMessages />
          </MemoryRouter>
        </ToastProvider>,
      );
      await screen.findAllByText(/LaterException/);
      fireEvent.click(
        screen.getAllByRole("button", { name: new RegExp(`^${action}`) })[0],
      );
      expect(screen.getByRole("dialog")).toBeTruthy();

      act(() => goBack());

      await screen.findAllByText(/EarlierException/);
      expect(screen.queryByRole("dialog")).toBeNull();
    },
  );

  it.each([
    ["a changed session", "session:s2", false],
    ["a changed session after a refused error text", "session:s2 Jane", true],
  ])(
    "does not restore a rejected Resubmit into the list of %s",
    async (_name, query, refused) => {
      mocks.histogram.mockImplementation((body) =>
        body.filter?.errorText
          ? Promise.reject(errorTextRefusal())
          : Promise.resolve(histogram),
      );
      let answered = false;
      mocks.search.mockImplementation((body) => {
        if (body.filter?.errorText || answered)
          return new Promise(() => undefined);
        const later = body.filter?.sessionId === "s2";
        answered = later;
        return Promise.resolve(
          new api.SearchResponse({
            events: [
              later ? event("e2", "Crm", "s2") : event("e1", "Crm", "s1"),
            ],
          }),
        );
      });
      let rejectResubmit: (reason: Error) => void = () => undefined;
      mocks.resubmit.mockReturnValue(
        new Promise((_resolve, reject) => {
          rejectResubmit = reject;
        }),
      );
      // An empty list shows no list element at all.
      const rowResubmits = () => {
        const list = screen.queryByRole("list", { name: "Failures" });
        return list
          ? within(list).queryAllByRole("button", { name: "Resubmit" })
          : [];
      };
      renderPage("/Failed?sessionId=s1");
      await waitFor(() => expect(rowResubmits()).toHaveLength(1));
      fireEvent.click(rowResubmits()[0]);
      await waitFor(() => expect(rowResubmits()).toHaveLength(0));

      searchFor(query);
      if (refused) {
        fireEvent.click(
          await screen.findByRole("button", { name: "Clear error text" }),
        );
      }
      await waitFor(() => expect(rowResubmits()).toHaveLength(1));
      const loads = mocks.search.mock.calls.length;
      rejectResubmit(new Error("Storage offline"));

      // The rejection reloads the list; that load is still pending here.
      await waitFor(() =>
        expect(mocks.search).toHaveBeenCalledTimes(loads + 1),
      );
      expect(rowResubmits()).toHaveLength(1);
    },
  );

  it.each(["Skip", "Report"])(
    "closes a pending %s of a group when a refresh moves the window",
    async (action) => {
      vi.useFakeTimers({ toFake: ["Date"] });
      try {
        vi.setSystemTime(new Date("2026-09-25T10:04:00Z"));
        mocks.errorGroups
          .mockResolvedValueOnce(groupWith("EarlierException", "e1"))
          .mockResolvedValueOnce(groupWith("LaterException", "e2"));
        renderPage("/Failed?view=error&period=1h");
        await screen.findAllByText(/EarlierException/);
        const refresh = screen.getByRole("button", {
          name: "Refresh failures",
        });
        fireEvent.click(
          screen.getAllByRole("button", { name: new RegExp(`^${action}`) })[0],
        );
        expect(screen.getByRole("dialog")).toBeTruthy();

        vi.setSystemTime(new Date("2026-09-25T10:06:00Z"));
        fireEvent.click(refresh);

        await screen.findAllByText(/LaterException/);
        expect(screen.queryByRole("dialog")).toBeNull();
      } finally {
        vi.useRealTimers();
      }
    },
  );

  it("stops showing Refreshing once a grouping is left while it loads", async () => {
    mocks.errorGroups.mockReturnValue(new Promise(() => undefined));
    renderPage("/Failed?view=error");
    await waitFor(() => expect(mocks.errorGroups).toHaveBeenCalledTimes(1));
    const button = () =>
      screen.getByRole("button", { name: "Refresh failures" }).textContent;
    expect(button()).toBe("Refreshing…");

    fireEvent.click(screen.getByRole("tab", { name: "Failures" }));

    await waitFor(() => expect(listItems()).toHaveLength(3));
    await waitFor(() => expect(button()).toBe("Refresh"));
  });

  it("shows no status counts of an earlier filter next to a refused error text search", async () => {
    mocks.histogram.mockImplementation((body) =>
      body.filter?.errorText
        ? Promise.reject(errorTextRefusal())
        : Promise.resolve(histogram),
    );
    mocks.search.mockImplementation((body) =>
      body.filter?.errorText
        ? Promise.reject(errorTextRefusal())
        : Promise.resolve(new api.SearchResponse({ events: [] })),
    );
    renderPage("/Failed?sessionId=s1");
    fireEvent.click(await screen.findByRole("button", { name: /^Status/ }));
    const failedOption = () =>
      screen.getByRole("checkbox", { name: /^Failed/ }).closest("label")
        ?.textContent;
    await waitFor(() => expect(failedOption()).toMatch(/^Failed\d+$/));

    const box = screen.getByLabelText("Search failures");
    fireEvent.change(box, { target: { value: "session:s2 Jane" } });
    fireEvent.keyDown(box, { key: "Enter" });

    await screen.findByRole("button", { name: "Clear error text" });
    if (!screen.queryByRole("checkbox", { name: /^Failed/ }))
      fireEvent.click(screen.getByRole("button", { name: /^Status/ }));
    expect(failedOption()).toBe("Failed");
  });

  it("keeps the generic text for a response that is not the refusal", async () => {
    mocks.search.mockRejectedValueOnce(
      new api.SwaggerException(
        "Bad Gateway",
        502,
        "<html>proxy-host-17 upstream refused</html>",
        {},
        null,
      ),
    );
    mocks.histogram.mockRejectedValueOnce(
      new api.SwaggerException(
        "Server Error",
        500,
        JSON.stringify({ status: 500, detail: "internal detail" }),
        {},
        null,
      ),
    );
    renderPage();

    await waitFor(() => expect(screen.getAllByRole("alert")).toHaveLength(2));
    const text = screen
      .getAllByRole("alert")
      .map((a) => a.textContent)
      .join(" ");
    expect(text).toContain("Bad Gateway");
    expect(text).toContain("Server Error");
    expect(text).not.toContain("proxy-host-17");
    expect(text).not.toContain("internal detail");
  });

  it("shows any other 403 on the chart and the list, with Retry", async () => {
    const forbidden = () =>
      new api.SwaggerException(
        "Forbidden",
        403,
        "",
        {},
        api.ProblemDetails.fromJS({ status: 403, title: "Forbidden" }),
      );
    mocks.histogram.mockRejectedValueOnce(forbidden());
    mocks.search.mockRejectedValueOnce(forbidden());
    renderPage("/Failed?errorText=503");

    await waitFor(() => expect(screen.getAllByRole("alert")).toHaveLength(2));
    for (const alert of screen.getAllByRole("alert")) {
      expect(alert.textContent).toContain("Forbidden");
      expect(within(alert).getByRole("button", { name: "Retry" })).toBeTruthy();
    }
    expect(
      screen.queryByRole("button", { name: "Clear error text" }),
    ).toBeNull();
  });

  it("requires confirmation before skipping a failure and runs it on confirm", async () => {
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Skip" }),
    );
    expect(mocks.skip).not.toHaveBeenCalled();

    const dialog = screen.getByRole("dialog", { name: "Confirm skip" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(mocks.skip).not.toHaveBeenCalled();

    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Skip" }),
    );
    const dialog2 = screen.getByRole("dialog", { name: "Confirm skip" });
    fireEvent.click(within(dialog2).getByRole("button", { name: "Skip" }));

    await waitFor(() => expect(mocks.skip).toHaveBeenCalledWith("e1", "m-e1"));
  });

  it("requires confirmation for bulk resubmit and restores rows on 403 error", async () => {
    mocks.resubmit.mockRejectedValueOnce({ status: 403 });
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(screen.getByLabelText("Select all loaded failures"));
    const bulk = screen.getByRole("toolbar", { name: "Bulk actions" });
    fireEvent.click(within(bulk).getByRole("button", { name: "Resubmit 3" }));

    expect(mocks.resubmit).not.toHaveBeenCalled();
    const dialog = screen.getByRole("dialog", { name: "Confirm resubmit" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Resubmit 3" }));

    await waitFor(() => expect(mocks.resubmit).toHaveBeenCalledTimes(3));
    expect(
      await screen.findByText(/You do not have permission to resubmit/),
    ).toBeTruthy();
  });

  it("gates actions per endpoint using access roles", async () => {
    mocks.access.mockReturnValue(
      new api.CurrentUserAccessInfo({
        siteRole: api.CurrentUserAccessInfoSiteRole.Reader,
        endpointRoles: [
          new api.EndpointRoleInfo({
            endpointId: "Erp",
            role: api.EndpointRoleInfoRole.Contributor,
          }),
        ],
      }),
    );
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    // Crm item is read-only; Erp item is writable
    expect(
      (
        within(listItems()[0]).getByRole("button", {
          name: "Resubmit",
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(true);
    expect(
      (
        within(listItems()[1]).getByRole("button", {
          name: "Resubmit",
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(false);
  });

  it("uses numeric timestamps for table sorting and opens the side panel on table row click", async () => {
    renderPage("/Failed?display=table");
    await waitFor(() => expect(captured.rows?.length).toBe(3));

    const updatedSearch = captured.rows![0].data.get("updated")?.searchValue;
    expect(typeof updatedSearch).toBe("number");
    expect(updatedSearch).toBe(moment("2026-09-25T07:00:00Z").valueOf());

    act(() => {
      captured.rows![0].onClick?.(captured.rows![0]);
    });
    expect(await screen.findByText("panel Crm/e1 1 of 3")).toBeTruthy();
  });

  it("queries blocked sessions for DeadLettered and Unsupported failures too", async () => {
    mocks.search.mockResolvedValueOnce(
      new api.SearchResponse({
        events: [
          new api.Event({
            ...event("e1", "Crm", "s-dl"),
            resolutionStatus: api.ResolutionStatus.DeadLettered,
          }),
          new api.Event({
            ...event("e2", "Erp", "s-unsup"),
            resolutionStatus: api.ResolutionStatus.Unsupported,
          }),
        ],
      }),
    );
    renderPage();

    await waitFor(() => expect(mocks.sessions).toHaveBeenCalledTimes(2));
    const calls = Object.fromEntries(
      mocks.sessions.mock.calls.map(([ep, ids]) => [ep, ids]),
    );
    expect(calls.Crm).toEqual(["s-dl"]);
    expect(calls.Erp).toEqual(["s-unsup"]);
  });

  it("updates EndpointSummary and hero count for a brushed histogram window", async () => {
    mocks.histogram.mockResolvedValueOnce(
      new api.FailedHistogram({
        ...histogram,
        buckets: [
          new api.FailedHistogramBucket({
            start: moment("2026-09-25T05:00:00Z"),
            failed: 2,
            deadLettered: 0,
            unsupported: 0,
            byEndpoint: { Crm: 2 },
          }),
          new api.FailedHistogramBucket({
            start: moment("2026-09-25T06:00:00Z"),
            failed: 1,
            deadLettered: 0,
            unsupported: 0,
            byEndpoint: { Erp: 1 },
          }),
        ],
      }),
    );
    renderPage(
      "/Failed?view=endpoint&windowStart=2026-09-25T06:00:00.000Z&windowEnd=2026-09-25T07:00:00.000Z",
    );

    await waitFor(() =>
      expect(screen.getByText(/in selected window/)).toBeTruthy(),
    );
    expect(screen.getByText("Erp")).toBeTruthy();
    expect(screen.queryByText("Crm")).toBeNull();
  });

  it("keeps Load more and Show reported accessible when Hide reported hides all loaded failures", async () => {
    let page = 0;
    mocks.search.mockImplementation(() => {
      page += 1;
      return Promise.resolve(
        new api.SearchResponse({
          events: [
            new api.Event({
              ...event(`e${page}`, "Crm", `s${page}`),
              isReported: true,
            }),
          ],
          continuationToken: `page-${page + 1}`,
        }),
      );
    });
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(1));

    fireEvent.click(screen.getByLabelText("Hide reported failures"));

    expect(
      await screen.findByText(/loaded failures are reported/i),
    ).toBeTruthy();
    expect(screen.getByRole("button", { name: "Load more" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Show reported" }));
    await waitFor(() => expect(listItems().length).toBeGreaterThan(0));
  });

  it("does not refill Hide reported with the previous query's continuation token after a filter change", async () => {
    let page = 0;
    mocks.search.mockImplementation(() => {
      page += 1;
      return Promise.resolve(
        new api.SearchResponse({
          events: [
            new api.Event({
              ...event(`e${page}`, "Crm", `s${page}`),
              isReported: true,
            }),
          ],
          continuationToken: `page-${page + 1}`,
        }),
      );
    });
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(1));

    fireEvent.click(screen.getByLabelText("Hide reported failures"));
    // The first page plus the bounded refill.
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(4));
    const before = mocks.search.mock.calls.length;

    fireEvent.click(screen.getByText("select-bar"));

    const tokens = mocks.search.mock.calls
      .slice(before)
      .map(([body]) => (body as api.FailedSearchRequest).continuationToken);
    expect(tokens).toEqual([undefined]);
  });

  it("preserves Table display mode when clicking Reset filters and hides View as on grouped tabs", async () => {
    renderPage("/Failed?display=table&errorText=503");
    await waitFor(() => expect(captured.rows?.length).toBe(3));

    fireEvent.click(screen.getByRole("button", { name: "Reset filters" }));
    expect(await screen.findByTestId("data-table-stub")).toBeTruthy();

    fireEvent.click(screen.getByRole("tab", { name: "Group by error" }));
    expect(screen.queryByRole("button", { name: "View as" })).toBeNull();
  });

  it("refreshes data from the page Refresh button and marks a failure reported via modal", async () => {
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(screen.getByRole("button", { name: "Refresh failures" }));
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));

    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Report" }),
    );
    const dialog = screen.getByRole("dialog", { name: "Mark as reported" });
    fireEvent.change(within(dialog).getByLabelText("Ticket ID"), {
      target: { value: "OPS-99" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: "Mark reported" }),
    );

    await waitFor(() =>
      expect(mocks.report).toHaveBeenCalledWith(
        "Crm",
        "e1",
        expect.objectContaining({ reported: true, ticketId: "OPS-99" }),
      ),
    );
    expect(await screen.findByText("OPS-99")).toBeTruthy();
  });

  it("bulk Report without a ticket keeps tickets already recorded", async () => {
    // e2 is already reported under another ticket: the server leaves it and answers 409.
    mocks.report.mockImplementation((_endpoint: string, eventId: string) =>
      eventId === "e2"
        ? Promise.reject({ status: 409 })
        : Promise.resolve(undefined),
    );
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(screen.getByLabelText("Select all loaded failures"));
    const bulk = screen.getByRole("toolbar", { name: "Bulk actions" });
    fireEvent.click(within(bulk).getByRole("button", { name: "Report 3" }));
    const dialog = screen.getByRole("dialog", { name: "Mark as reported" });
    expect(
      within(dialog).getByText(/Failures already reported keep their ticket/),
    ).toBeTruthy();
    fireEvent.click(
      within(dialog).getByRole("button", { name: "Mark without a ticket" }),
    );

    await waitFor(() => expect(mocks.report).toHaveBeenCalledTimes(3));
    for (const [, , body] of mocks.report.mock.calls) {
      expect(body).toEqual(
        expect.objectContaining({ reported: true, onlyIfUnmarked: true }),
      );
    }
    expect(
      await screen.findByText(
        /1 failure was already reported and kept its ticket/,
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/Could not update reported status/)).toBeNull();
  });

  it("editing one reported failure's ticket still replaces it", async () => {
    mocks.search.mockResolvedValue(
      new api.SearchResponse({
        events: [
          new api.Event({
            ...event("e1", "Crm", "s1"),
            isReported: true,
            ticketId: "INC123",
          }),
        ],
      }),
    );
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(1));

    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Reported…" }),
    );
    const dialog = screen.getByRole("dialog", { name: "Mark as reported" });
    fireEvent.change(within(dialog).getByLabelText("Ticket ID"), {
      target: { value: "INC456" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: "Mark reported" }),
    );

    await waitFor(() => expect(mocks.report).toHaveBeenCalledTimes(1));
    const body = mocks.report.mock.calls[0][2] as api.ReportEventRequest;
    expect(body.ticketId).toBe("INC456");
    expect(body.onlyIfUnmarked).toBeUndefined();
  });

  it("warns when filtering to a paused endpoint", async () => {
    mocks.statusCounts.mockResolvedValueOnce([
      new api.EndpointStatusCount({
        endpointId: "Crm",
        failedCount: 3,
        subscriptionStatus: "disabled",
      }),
    ]);
    renderPage("/Failed?endpointId=Crm");

    expect(await screen.findByText(/Receive is paused on/)).toBeTruthy();
  });

  it("restores only the failed endpoint row when the same eventId failed on two endpoints", async () => {
    // Keep the post-action refresh pending so we observe the optimistic removal & rollback directly.
    let resolveRefresh!: (r: api.SearchResponse) => void;
    mocks.search
      .mockResolvedValueOnce(
        new api.SearchResponse({
          events: [
            event("shared-evt", "Crm", "s1"),
            event("shared-evt", "Erp", "s2"),
          ],
        }),
      )
      .mockReturnValueOnce(
        new Promise<api.SearchResponse>((resolve) => {
          resolveRefresh = resolve;
        }),
      );
    let rejectResubmit!: (err: unknown) => void;
    mocks.resubmit.mockReturnValueOnce(
      new Promise<void>((_, reject) => {
        rejectResubmit = reject;
      }),
    );

    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(2));

    // Acting on Crm/shared-evt must remove ONLY Crm's row, keeping Erp/shared-evt visible.
    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Resubmit" }),
    );
    expect(listItems()).toHaveLength(1);
    expect(within(listItems()[0]).getByText("Erp")).toBeTruthy();

    // Rejecting with 403 restores Crm/shared-evt alongside Erp/shared-evt before refresh completes.
    await act(async () => {
      rejectResubmit({ status: 403 });
      await Promise.resolve();
    });

    await waitFor(() => expect(listItems()).toHaveLength(2));
    expect(listItems().some((li) => li.textContent?.includes("Crm"))).toBe(true);
    expect(listItems().some((li) => li.textContent?.includes("Erp"))).toBe(true);

    resolveRefresh(new api.SearchResponse({ events: [] }));
  });

  it("blocks overlapping batches across Table header actions and SidePanel while busy", async () => {
    let finishFirst!: () => void;
    mocks.resubmit.mockReturnValue(
      new Promise<void>((resolve) => {
        finishFirst = resolve;
      }),
    );

    renderPage("/Failed?display=table&open=Crm/e1");
    await waitFor(() => expect(captured.rows?.length).toBe(3));
    expect(captured.panelBusy).toBe(false);

    // Start batch #1 on e1 and e2 via table header action.
    act(() => {
      captured.headActions![0].onClick([captured.rows![0], captured.rows![1]]);
    });
    const dialog = screen.getByRole("dialog", { name: "Confirm resubmit" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Resubmit 2" }));

    await waitFor(() => expect(captured.panelBusy).toBe(true));
    const remainingRow = captured.rows![0];
    const tableReason = captured.headActions![0].disabledReason;
    expect(
      typeof tableReason === "function"
        ? tableReason([remainingRow])
        : tableReason,
    ).toBe("Another action is in progress");

    // Attempting a second call while busy is ignored.
    act(() => {
      captured.headActions![0].onClick([remainingRow]);
    });
    expect(
      screen.queryByRole("dialog", { name: "Confirm resubmit" }),
    ).toBeNull();
    expect(mocks.resubmit).toHaveBeenCalledTimes(2);

    await act(async () => {
      finishFirst();
      await Promise.resolve();
    });
  });

  it("disables Table header bulk actions for an entirely read-only selection", async () => {
    mocks.access.mockReturnValue(
      new api.CurrentUserAccessInfo({
        siteRole: api.CurrentUserAccessInfoSiteRole.Reader,
        endpointRoles: [
          new api.EndpointRoleInfo({
            endpointId: "Erp",
            role: api.EndpointRoleInfoRole.Contributor,
          }),
        ],
      }),
    );
    renderPage("/Failed?display=table");
    await waitFor(() => expect(captured.rows?.length).toBe(3));

    const crmRow = captured.rows!.find((r) => r.id === "Crm/e1")!;
    const erpRow = captured.rows!.find((r) => r.id === "Erp/e2")!;
    for (const action of captured.headActions!) {
      const reason =
        typeof action.disabledReason === "function"
          ? action.disabledReason([crmRow])
          : action.disabledReason;
      expect(reason).toBe(
        "Requires Contributor access on the selected endpoints",
      );
      const mixedReason =
        typeof action.disabledReason === "function"
          ? action.disabledReason([crmRow, erpRow])
          : action.disabledReason;
      expect(mixedReason).toBeUndefined();
    }
  });

  it("includes the classification disclaimer when skipping from the SidePanel on Group by guidance", async () => {
    renderPage("/Failed?view=guidance&open=Crm/e1");
    expect(await screen.findByTestId("panel")).toBeTruthy();

    fireEvent.click(screen.getByText("panel-skip"));
    const dialog = screen.getByRole("dialog", { name: "Confirm skip" });
    expect(dialog.textContent).toContain(
      "Saved results describe each failure when it was analyzed.",
    );
  });

  it("deduplicates concurrent append fetches for the same continuation token between Hide reported auto-refill and SidePanel Next", async () => {
    let resolvePage2!: (r: api.SearchResponse) => void;
    mocks.search
      .mockResolvedValueOnce(
        new api.SearchResponse({
          events: [
            new api.Event({ ...event("e1", "Crm", "s1"), isReported: false }),
          ],
          continuationToken: "page-2",
        }),
      )
      .mockReturnValueOnce(
        new Promise<api.SearchResponse>((resolve) => {
          resolvePage2 = resolve;
        }),
      );

    renderPage("/Failed?open=Crm/e1");
    expect(await screen.findByText("panel Crm/e1 1 of 1")).toBeTruthy();

    // Turning on Hide reported with visible.length < 20 triggers auto-refill for "page-2".
    fireEvent.click(screen.getByLabelText("Hide reported failures"));
    await waitFor(() => expect(mocks.search).toHaveBeenCalledTimes(2));

    // Clicking panel-next while "page-2" is already in flight must NOT issue a duplicate fetch.
    fireEvent.click(screen.getByText("panel-next"));
    expect(mocks.search).toHaveBeenCalledTimes(2);

    await act(async () => {
      resolvePage2(
        new api.SearchResponse({
          events: [event("e2", "Erp", "s2")],
        }),
      );
      await Promise.resolve();
    });
    expect(await screen.findByText("panel Erp/e2 2 of 2")).toBeTruthy();
  });

  it("updates grouped row report state in place so reopening Report shows the ticket and Clear reported", async () => {
    mocks.errorGroups.mockResolvedValueOnce(
      new api.FailedErrorGroups({
        total: 1,
        truncated: false,
        groups: [
          new api.FailedErrorGroup({
            errorCategory: "TimeoutException",
            count: 1,
            endpoints: ["Crm"],
            eventTypes: ["OrderPlaced"],
            latestOccurrence: moment("2026-09-25T10:00:00Z"),
            exampleErrorText: "TimeoutException: slow",
            subGroups: [
              new api.FailedErrorSubGroup({
                normalizedPattern: "TimeoutException: slow",
                count: 1,
                endpoints: ["Crm"],
                eventTypes: ["OrderPlaced"],
                latestOccurrence: moment("2026-09-25T10:00:00Z"),
                exampleErrorText: "TimeoutException: slow",
                events: [
                  new api.FailedEventRef({
                    eventId: "aaaa1111",
                    lastMessageId: "m-aaaa1111",
                    endpointId: "Crm",
                    sessionId: "s1",
                    eventTypeId: "OrderPlaced",
                    resolutionStatus: "Failed",
                    updatedAt: moment("2026-09-25T10:00:00Z"),
                    errorText: "TimeoutException: slow",
                  }),
                ],
              }),
            ],
          }),
        ],
      }),
    );

    renderPage("/Failed?view=error");
    fireEvent.click(await screen.findByText("TimeoutException"));
    const row = screen.getByText("aaaa1111…").closest("tr")!;

    // Mark reported under OPS-12
    fireEvent.click(within(row).getByRole("button", { name: "Report" }));
    const modal = screen.getByRole("dialog", { name: "Mark as reported" });
    fireEvent.change(within(modal).getByLabelText("Ticket ID"), {
      target: { value: "OPS-12" },
    });
    fireEvent.click(
      within(modal).getByRole("button", { name: "Mark reported" }),
    );
    await waitFor(() =>
      expect(mocks.report).toHaveBeenCalledWith(
        "Crm",
        "aaaa1111",
        expect.objectContaining({ reported: true, ticketId: "OPS-12" }),
      ),
    );

    // Reopen on the same grouped row: ticket is prefilled and Clear reported is offered
    const updatedRow = screen.getByText("aaaa1111…").closest("tr")!;
    expect(within(updatedRow).getByText("OPS-12")).toBeTruthy();
    fireEvent.click(
      within(updatedRow).getByRole("button", { name: "Reported…" }),
    );
    const modal2 = screen.getByRole("dialog", { name: "Mark as reported" });
    expect(
      (within(modal2).getByLabelText("Ticket ID") as HTMLInputElement).value,
    ).toBe("OPS-12");
    fireEvent.click(
      within(modal2).getByRole("button", { name: "Clear reported" }),
    );
    await waitFor(() =>
      expect(mocks.report).toHaveBeenLastCalledWith(
        "Crm",
        "aaaa1111",
        expect.objectContaining({ reported: false }),
      ),
    );
  });

  it("shows the incomplete-history 409 detail on single and bulk resubmit", async () => {
    const detail =
      "The history of this event is not complete yet: the message that failed is not the one that would be sent again. Try again in a moment, or use Resubmit with changes and compare the content with the failed message under Flow first.";
    const incomplete409 = {
      isSwaggerException: true,
      status: 409,
      result: { title: "Conflict", status: 409, detail },
    };

    mocks.resubmit.mockRejectedValueOnce(incomplete409);
    renderPage();
    await waitFor(() => expect(listItems()).toHaveLength(3));

    fireEvent.click(
      within(listItems()[0]).getByRole("button", { name: "Resubmit" }),
    );
    expect(await screen.findByText(detail)).toBeDefined();

    // Bulk resubmit of 2 failures where 1 hits incomplete history reports the count and detail.
    mocks.resubmit
      .mockResolvedValueOnce(undefined)
      .mockRejectedValueOnce(incomplete409);

    cleanup();
    renderPage("/Failed?display=table");
    await waitFor(() => expect(captured.rows?.length).toBe(3));

    act(() => {
      captured.headActions![0].onClick([captured.rows![0], captured.rows![1]]);
    });
    const dialog = screen.getByRole("dialog", { name: "Confirm resubmit" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Resubmit 2" }));

    expect(
      await screen.findByText(`1 message was not resubmitted: ${detail}`),
    ).toBeDefined();
  });
});
