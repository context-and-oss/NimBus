import { describe, it, expect, afterEach, vi } from "vitest";
import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import * as api from "api-client";
// Static import: vi.mock is hoisted above it, so the mocks still apply, and the
// component graph loads while the file is collected. A per-test dynamic import
// billed that load (over a second, more under a loaded run) to the first test's
// 5s timeout.
import EventsPanel from "./events-panel";

// Shared mock handles. `getByFilterMock` resolves the events immediately;
// `postSessionsBatchMock` returns a promise we resolve by hand so the test can
// observe the table BEFORE the session-status batch settles.
const {
  sessionsDeferreds,
  postSessionsBatchMock,
  getByFilterMock,
  statusCountMock,
} = vi.hoisted(() => {
  const sessionsDeferreds: Array<(value: unknown) => void> = [];
  const postSessionsBatchMock = vi.fn(
    () =>
      new Promise((resolve) => {
        sessionsDeferreds.push(resolve);
      }),
  );
  const getByFilterMock = vi.fn();
  // The endpoint-wide totals behind the status summary line.
  const statusCountMock = vi.fn();
  return {
    sessionsDeferreds,
    postSessionsBatchMock,
    getByFilterMock,
    statusCountMock,
  };
});

// DataTable reads the toast provider for action feedback; no-op it.
vi.mock("components/ui/toast", () => ({
  useToast: () => ({ addToast: () => {} }),
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    postApiEventEndpointIdGetByFilter = getByFilterMock;
    postEndpointSessionsBatch = postSessionsBatchMock;
    getEndpointStatusCountId = statusCountMock;
    // EventTypeFiltering fetches the endpoint's event-type catalog on mount.
    getEventtypesByEndpointId = vi.fn().mockResolvedValue({});
    // useTicketLinkTemplate reads the app status on mount.
    getApiAppStats = vi.fn().mockResolvedValue({});
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

afterEach(() => {
  cleanup();
  sessionsDeferreds.length = 0;
  postSessionsBatchMock.mockClear();
  getByFilterMock.mockReset();
  statusCountMock.mockReset();
});

describe("EventsPanel paints before the session-status batch resolves", () => {
  it("renders event rows while postEndpointSessionsBatch is still pending, then hydrates the counts", async () => {
    const failedEvent = Object.assign(new api.Event(), {
      eventId: "evt-1",
      sessionId: "sess-1",
      eventTypeId: "MyUniqueEventType",
      lastMessageId: "msg-1",
      resolutionStatus: api.ResolutionStatus.Failed,
    });
    getByFilterMock.mockResolvedValue({
      events: [failedEvent],
      continuationToken: undefined,
    });

    render(
      <MemoryRouter>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );

    // The row must paint even though the session-status batch has NOT resolved
    // yet — the batch only fills the count columns, so the table should not wait
    // on it. (With the old awaited batch, isLoading stays true and DataTable
    // renders only a spinner, so this text never appears.)
    await waitFor(() =>
      expect(screen.getByText("MyUniqueEventType")).toBeTruthy(),
    );
    expect(postSessionsBatchMock).toHaveBeenCalledTimes(1);
    expect(sessionsDeferreds.length).toBe(1); // batch is still in flight

    // Resolving the batch hydrates the blocked-count chip on the status badge.
    await act(async () => {
      sessionsDeferreds[0]([
        {
          deferredEvents: ["a_sess-1", "b_sess-1", "c_sess-1"],
          pendingEvents: [],
        },
      ]);
    });

    await waitFor(() => expect(screen.getByText(/3 blocked/)).toBeTruthy());
  });
});

describe("EventsPanel id cells filter on click", () => {
  it("provides a direct event details link", async () => {
    getByFilterMock.mockResolvedValue({
      events: [
        new api.Event({
          eventId: "evt-details",
          sessionId: "sess",
          eventTypeId: "DetailsEvent",
          resolutionStatus: api.ResolutionStatus.Completed,
        }),
      ],
    });
    render(
      <MemoryRouter>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );
    expect(
      (await screen.findByRole("link", { name: "evt-deta…" })).getAttribute(
        "href",
      ),
    ).toBe("/Message/Index/ep-1/evt-details/0");
  });
  it("clicking a Session Id re-queries with that session instead of copying", async () => {
    const event = Object.assign(new api.Event(), {
      eventId: "evt-1",
      sessionId: "sess-filter-me",
      eventTypeId: "ClickFilterEvent",
      lastMessageId: "msg-1",
      resolutionStatus: api.ResolutionStatus.Completed,
    });
    getByFilterMock.mockResolvedValue({
      events: [event],
      continuationToken: undefined,
    });

    render(
      <MemoryRouter>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );
    await waitFor(() =>
      expect(screen.getByText("ClickFilterEvent")).toBeTruthy(),
    );
    const initialCalls = getByFilterMock.mock.calls.length;

    fireEvent.click(screen.getByRole("button", { name: "sess-fil…" }));

    await waitFor(() =>
      expect(getByFilterMock.mock.calls.length).toBeGreaterThan(initialCalls),
    );
    const lastRequest = getByFilterMock.mock.lastCall?.[1] as api.SearchRequest;
    expect(lastRequest.eventFilter?.sessionId).toBe("sess-filter-me");
  });
});

describe("EventsPanel duplicate status display", () => {
  it("labels exact duplicate skips while leaving ordinary skips unchanged", async () => {
    const duplicate = Object.assign(new api.Event(), {
      eventId: "evt-duplicate",
      sessionId: "sess-duplicate",
      eventTypeId: "DuplicateEvent",
      lastMessageId: "msg-duplicate",
      resolutionStatus: api.ResolutionStatus.Skipped,
      reason: "DuplicateDetected",
    });
    const ordinarySkip = Object.assign(new api.Event(), {
      eventId: "evt-ordinary-skip",
      sessionId: "sess-ordinary-skip",
      eventTypeId: "OrdinarySkippedEvent",
      lastMessageId: "msg-ordinary-skip",
      resolutionStatus: api.ResolutionStatus.Skipped,
      reason: "Operator requested skip",
    });
    getByFilterMock.mockResolvedValue({
      events: [duplicate, ordinarySkip],
      continuationToken: undefined,
    });

    render(
      <MemoryRouter>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );

    await waitFor(() =>
      expect(screen.getByText("Skipped (duplicate)")).toBeTruthy(),
    );
    expect(screen.getAllByText("Skipped")).toHaveLength(1);
  });
});

describe("EventsPanel row actions and report flag", () => {
  it("shows a flag-only Report button and an Actions menu only on actionable rows", async () => {
    window.sessionStorage.clear();
    const failed = Object.assign(new api.Event(), {
      eventId: "evt-failed",
      sessionId: "sess-failed",
      eventTypeId: "FailedEvent",
      lastMessageId: "msg-failed",
      resolutionStatus: api.ResolutionStatus.Failed,
    });
    const completed = Object.assign(new api.Event(), {
      eventId: "evt-completed",
      sessionId: "sess-completed",
      eventTypeId: "CompletedEvent",
      lastMessageId: "msg-completed",
      resolutionStatus: api.ResolutionStatus.Completed,
    });
    getByFilterMock.mockResolvedValue({
      events: [failed, completed],
      continuationToken: undefined,
    });

    render(
      <MemoryRouter>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );
    await waitFor(() =>
      expect(screen.getByText("CompletedEvent")).toBeTruthy(),
    );

    // Report is a bare flag — the accessible name carries the label.
    const reportButtons = screen.getAllByRole("button", { name: "Report" });
    expect(reportButtons).toHaveLength(2);
    expect(reportButtons[0].textContent?.trim()).toBe("⚑");

    // One ellipsis trigger for the failed row, none for the completed one, and
    // no inline Resubmit/Skip buttons in the rows.
    expect(screen.getAllByRole("button", { name: "Actions" })).toHaveLength(1);
    // (The only Skip/Resubmit buttons left are the disabled bulk ones in the
    // table header.)
    for (const b of screen.getAllByRole("button", { name: "Skip" })) {
      expect((b as HTMLButtonElement).disabled).toBe(true);
    }

    fireEvent.click(screen.getByRole("button", { name: "Actions" }));
    const menu = screen.getByRole("menu");
    expect(
      within(menu).getByRole("menuitem", { name: /Resubmit/ }),
    ).toBeTruthy();
    expect(within(menu).getByRole("menuitem", { name: /Skip/ })).toBeTruthy();
  });
});

describe("EventsPanel payload URL filters", () => {
  it.each([403, 500])(
    "shows HTTP %s search failures instead of empty results",
    async (status) => {
      getByFilterMock.mockRejectedValue({
        status,
        response: "private diagnostics",
      });
      render(
        <MemoryRouter
          initialEntries={["/?payload=95f596ac-42ac-f111-aaab-6045bda15b3a"]}
        >
          <EventsPanel endpointId="ep-1" />
        </MemoryRouter>,
      );
      expect((await screen.findByRole("alert")).textContent).toContain(
        "Search failed",
      );
      expect(screen.queryByText("No events match your filters")).toBeNull();
      expect(screen.queryByText("private diagnostics")).toBeNull();
      const alertText = screen.getByRole("alert").textContent ?? "";
      expect(alertText).toContain(String(status));
      if (status === 403) {
        expect(alertText).toContain("You need read access to this endpoint.");
        expect(alertText).not.toContain("PiiReader");
      }
      expect(
        screen.queryByRole("button", { name: "Clear payload" }),
      ).toBeNull();
    },
  );

  const serverRefusalDetail =
    "Server explanation: payload search needs PiiReader granted by an administrator.";

  const payloadSearchRefusal = (detail?: string) => {
    const problem: Record<string, unknown> = {
      status: 403,
      title: "Forbidden",
      code: "PayloadSearchRequiresPiiReader",
    };
    if (detail !== undefined) problem.detail = detail;
    return new api.SwaggerException(
      "Forbidden",
      403,
      JSON.stringify(problem),
      {},
      api.ProblemDetails.fromJS(problem),
    );
  };

  it.each([
    ["a link", false],
    ["a saved filter", true],
  ])(
    "explains a refused payload search from %s and clears only the payload filter",
    async (_name, restored) => {
      window.sessionStorage.clear();
      getByFilterMock.mockImplementation(
        (_endpointId: string, body: api.SearchRequest) =>
          body.eventFilter?.payload
            ? Promise.reject(payloadSearchRefusal(serverRefusalDetail))
            : Promise.resolve({
                events: [
                  Object.assign(new api.Event(), {
                    eventId: "evt-kept",
                    sessionId: "s-1",
                    eventTypeId: "OrderPlaced",
                    lastMessageId: "msg-kept",
                    resolutionStatus: api.ResolutionStatus.Completed,
                  }),
                ],
                continuationToken: undefined,
              }),
      );
      if (restored) {
        window.sessionStorage.setItem(
          "endpoint-events-filter:ep-1",
          JSON.stringify({
            payload: "order-42",
            sessionId: "s-1",
          }),
        );
      }

      const LocationProbe = () => {
        const location = useLocation();
        return (
          <div data-testid="location">{location.pathname + location.search}</div>
        );
      };

      render(
        <MemoryRouter
          initialEntries={[restored ? "/" : "/?payload=order-42&sessionId=s-1"]}
        >
          <EventsPanel endpointId="ep-1" />
          <LocationProbe />
        </MemoryRouter>,
      );

      const alert = await screen.findByRole("alert");
      expect(alert.textContent).toContain("You can't search by payload");
      expect(alert.textContent).toContain(serverRefusalDetail);
      expect(screen.queryByText("No events match your filters")).toBeNull();

      fireEvent.click(
        within(alert).getByRole("button", { name: "Clear payload" }),
      );

      await waitFor(() => expect(screen.queryByRole("alert")).toBeNull());
      await waitFor(() =>
        expect(screen.getByText("OrderPlaced")).toBeTruthy(),
      );
      const lastRequest = getByFilterMock.mock.calls.at(-1)![1] as api.SearchRequest;
      expect(lastRequest.eventFilter?.payload).toBeUndefined();
      expect(lastRequest.eventFilter?.sessionId).toBe("s-1");
      const currentLocation = screen.getByTestId("location").textContent ?? "";
      expect(currentLocation).not.toContain("payload=");
      expect(currentLocation).not.toContain("order-42");
      expect(currentLocation).toContain("sessionId=s-1");
      const saved = window.sessionStorage.getItem("endpoint-events-filter:ep-1") ?? "";
      expect(saved).not.toContain("order-42");
      expect(saved).toContain("s-1");
    },
  );

  it("falls back to the page explanation when a payload search refusal omits detail", async () => {
    window.sessionStorage.clear();
    getByFilterMock.mockRejectedValue(payloadSearchRefusal());

    render(
      <MemoryRouter initialEntries={["/?payload=order-42"]}>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("You can't search by payload");
    expect(alert.textContent).toContain(
      "Searching message content requires PiiReader. A site Owner can grant it on the Access Control page. Clear the payload filter to continue with your other filters.",
    );
    expect(
      within(alert).getByRole("button", { name: "Clear payload" }),
    ).toBeDefined();
  });

  it.each([
    [
      "TestContactRecordForDynamicsIntegration+",
      "TestContactRecordForDynamicsIntegration",
    ],
    ["+++", undefined],
    ["+two+words+", "two words"],
  ])(
    "normalizes pasted whitespace in %s before searching",
    async (encoded, expected) => {
      getByFilterMock.mockResolvedValue({
        events: [],
        continuationToken: undefined,
      });
      render(
        <MemoryRouter initialEntries={[`/?payload=${encoded}`]}>
          <EventsPanel endpointId="ep-1" />
        </MemoryRouter>,
      );
      await waitFor(() => expect(getByFilterMock).toHaveBeenCalled());
      const request = getByFilterMock.mock.calls.at(-1)![1];
      expect(request.eventFilter?.payload).toBe(expected);
    },
  );
});

describe("EventsPanel status summary line", () => {
  // Shows where the summary links navigate to.
  const LocationProbe = () => {
    const location = useLocation();
    return (
      <div data-testid="location">{location.pathname + location.search}</div>
    );
  };

  const summaryItem = (name: RegExp) =>
    within(
      screen.getByRole("navigation", { name: "Endpoint status summary" }),
    ).getByRole("button", { name });

  const pageWithOneFailure = () =>
    getByFilterMock.mockResolvedValue({
      events: [
        Object.assign(new api.Event(), {
          eventId: "evt-tile",
          sessionId: "sess-tile",
          eventTypeId: "TileEvent",
          lastMessageId: "msg-tile",
          resolutionStatus: api.ResolutionStatus.Failed,
        }),
      ],
      continuationToken: undefined,
    });

  const endpointTotals = () =>
    // failedCount already includes DeadLettered and Unsupported; pendingCount
    // is Pending only, so the line shows both as sent.
    statusCountMock.mockResolvedValue({
      endpointId: "ep-1",
      failedCount: 13,
      unsupportedCount: 2,
      deferredCount: 3,
      pendingCount: 17,
    });

  const renderPanel = (url = "/") =>
    render(
      <MemoryRouter initialEntries={[url]}>
        <EventsPanel endpointId="ep-1" />
        <LocationProbe />
      </MemoryRouter>,
    );

  it("shows the endpoint's totals, not just the loaded page", async () => {
    window.sessionStorage.clear();
    pageWithOneFailure();
    endpointTotals();

    renderPanel();

    await waitFor(() => expect(summaryItem(/^13 failed$/)).toBeTruthy());
    expect(summaryItem(/^3 deferred$/)).toBeTruthy();
    expect(summaryItem(/^17 pending$/)).toBeTruthy();
    expect(statusCountMock).toHaveBeenCalledWith("ep-1");
  });

  it("falls back to the loaded page when the totals can't be read", async () => {
    window.sessionStorage.clear();
    pageWithOneFailure();
    statusCountMock.mockRejectedValue(new Error("unavailable"));

    renderPanel();

    await waitFor(() => expect(screen.getByText("TileEvent")).toBeTruthy());
    expect(summaryItem(/^1 failed$/)).toBeTruthy();
    expect(summaryItem(/^0 pending$/)).toBeTruthy();
  });

  it("disables zero counts", async () => {
    window.sessionStorage.clear();
    pageWithOneFailure();
    statusCountMock.mockResolvedValue({
      endpointId: "ep-1",
      failedCount: 1,
      deferredCount: 0,
      pendingCount: 0,
    });

    renderPanel();

    await waitFor(() =>
      expect(summaryItem(/^1 failed$/).hasAttribute("disabled")).toBe(false),
    );
    expect(summaryItem(/^0 deferred$/).hasAttribute("disabled")).toBe(true);
    expect(summaryItem(/^0 pending$/).hasAttribute("disabled")).toBe(true);
  });

  it("opens the endpoint's failures on the Failed page", async () => {
    window.sessionStorage.clear();
    pageWithOneFailure();
    endpointTotals();

    renderPanel();

    await waitFor(() => expect(summaryItem(/^13 failed$/)).toBeTruthy());
    fireEvent.click(summaryItem(/^13 failed$/));
    expect(screen.getByTestId("location").textContent).toBe(
      "/Failed?endpointId=ep-1",
    );
  });

  it.each([
    [/^3 deferred$/, api.ResolutionStatus.Deferred],
    [/^17 pending$/, api.ResolutionStatus.Pending],
  ])("filters the list when %s is clicked", async (name, status) => {
    window.sessionStorage.clear();
    pageWithOneFailure();
    endpointTotals();

    renderPanel();

    await waitFor(() => expect(summaryItem(name)).toBeTruthy());
    fireEvent.click(summaryItem(name));
    await waitFor(() => {
      const request = getByFilterMock.mock.calls.at(-1)![1];
      expect(request.eventFilter?.resolutionStatus).toEqual([status]);
    });
  });
});

describe("EventsPanel view", () => {
  it("offers only the list view, even for an old grouped-view link", async () => {
    window.sessionStorage.clear();
    getByFilterMock.mockResolvedValue({
      events: [
        Object.assign(new api.Event(), {
          eventId: "evt-old-link",
          sessionId: "sess-old-link",
          eventTypeId: "OldLinkEvent",
          lastMessageId: "msg-old-link",
          resolutionStatus: api.ResolutionStatus.Failed,
        }),
      ],
      continuationToken: undefined,
    });

    render(
      <MemoryRouter initialEntries={["/?viewMode=grouped"]}>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("OldLinkEvent")).toBeTruthy());
    expect(
      screen.queryByRole("button", { name: "Grouped by Error" }),
    ).toBeNull();
    expect(screen.queryByRole("button", { name: "List" })).toBeNull();
  });
});

describe("EventsPanel filter pills", () => {
  const emptyPage = () =>
    getByFilterMock.mockResolvedValue({
      events: [],
      continuationToken: undefined,
    });
  const lastFilter = () =>
    (getByFilterMock.mock.calls.at(-1)![1] as api.SearchRequest).eventFilter!;
  const renderPanel = (url = "/") =>
    render(
      <MemoryRouter initialEntries={[url]}>
        <EventsPanel endpointId="ep-1" />
      </MemoryRouter>,
    );

  it("starts an updated preset relative to now", async () => {
    window.sessionStorage.clear();
    emptyPage();
    const before = Date.now();
    renderPanel("/?updatedPeriod=1h");

    await waitFor(() => expect(getByFilterMock).toHaveBeenCalled());
    const start = lastFilter().updateAtFrom!.valueOf();
    expect(start).toBeGreaterThanOrEqual(before - 3_600_000);
    expect(start).toBeLessThanOrEqual(Date.now() - 3_600_000);
    expect(lastFilter().updatedAtTo).toBeUndefined();
  });

  it("applies the unresolved statuses from the Status pill", async () => {
    window.sessionStorage.clear();
    emptyPage();
    renderPanel();
    await waitFor(() => expect(getByFilterMock).toHaveBeenCalledTimes(1));

    fireEvent.click(screen.getByRole("button", { name: "Status" }));
    fireEvent.click(screen.getByRole("button", { name: "Unresolved" }));

    await waitFor(() => expect(getByFilterMock).toHaveBeenCalledTimes(2));
    expect(lastFilter().resolutionStatus).toEqual([
      api.ResolutionStatus.Failed,
      api.ResolutionStatus.DeadLettered,
      api.ResolutionStatus.Unsupported,
    ]);
  });

  it("searches a session from the search box", async () => {
    window.sessionStorage.clear();
    emptyPage();
    renderPanel();
    await waitFor(() => expect(getByFilterMock).toHaveBeenCalledTimes(1));

    const box = screen.getByRole("searchbox", { name: "Search events" });
    fireEvent.change(box, { target: { value: "session:s9" } });
    fireEvent.keyDown(box, { key: "Enter" });

    await waitFor(() => expect(getByFilterMock).toHaveBeenCalledTimes(2));
    expect(lastFilter().sessionId).toBe("s9");
    expect(lastFilter().eventId).toBeUndefined();
  });

  it("removes the payload filter from its pill", async () => {
    window.sessionStorage.clear();
    emptyPage();
    renderPanel("/?payload=orderId%3A4471");
    await waitFor(() => expect(lastFilter().payload).toBe("orderId:4471"));

    fireEvent.click(
      screen.getByRole("button", { name: "Remove Payload contains" }),
    );

    await waitFor(() => expect(lastFilter().payload).toBeUndefined());
  });

  it("stays on page 1 when turning off Hide reported after a failed Next fetch", async () => {
    window.sessionStorage.clear();
    const events = Array.from({ length: 22 }, (_, i) =>
      Object.assign(new api.Event(), {
        eventId: `evt-${String(i + 1).padStart(2, "0")}`,
        sessionId: `sess-${i + 1}`,
        eventTypeId: `OrderEvent${i + 1}`,
        lastMessageId: `msg-${i + 1}`,
        resolutionStatus: api.ResolutionStatus.Failed,
        isReported: i >= 20,
      }),
    );
    getByFilterMock
      .mockResolvedValueOnce({
        events,
        continuationToken: "ep-tok-2",
      })
      .mockRejectedValueOnce(new Error("transient network error"));

    renderPanel();
    await waitFor(() => expect(screen.getByText("OrderEvent1")).toBeTruthy());

    // Hide the 2 reported rows so exactly 20 rows (1 full page) remain visible.
    fireEvent.click(screen.getByRole("button", { name: "Add filter" }));
    fireEvent.click(
      screen.getByRole("checkbox", { name: "Hide reported events" }),
    );
    fireEvent.click(screen.getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.getByText(/Page 1 of 1/)).toBeDefined());

    // Clicking Next attempts a server fetch that fails without toggling isLoading.
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => expect(getByFilterMock).toHaveBeenCalledTimes(2));

    // Remove Reported pill -> 22 rows are now visible (2 local pages), must stay on Page 1.
    fireEvent.click(
      screen.getByRole("button", { name: "Remove Reported" }),
    );
    await waitFor(() => expect(screen.getByText(/Page 1 of 2/)).toBeDefined());
  });
});
