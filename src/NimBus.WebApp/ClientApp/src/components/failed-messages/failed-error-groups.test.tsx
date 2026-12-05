import { afterEach, describe, expect, it, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  within,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import { ToastProvider } from "components/ui";
import FailedErrorGroupsView, {
  type FailedErrorGroupsProps,
} from "./failed-error-groups";

const ref = (eventId: string, endpointId = "Crm") =>
  new api.FailedEventRef({
    eventId,
    lastMessageId: `m-${eventId}`,
    endpointId,
    sessionId: `s-${eventId}`,
    eventTypeId: "OrderPlaced",
    resolutionStatus: "Failed",
    updatedAt: moment("2026-09-25T10:00:00Z"),
    errorText: `HttpRequestException: 503 for ${eventId}`,
  });

const sub = (pattern: string, events: api.FailedEventRef[]) =>
  new api.FailedErrorSubGroup({
    normalizedPattern: pattern,
    count: events.length,
    endpoints: ["Crm"],
    eventTypes: ["OrderPlaced"],
    latestOccurrence: moment("2026-09-25T10:00:00Z"),
    exampleErrorText: pattern,
    events,
  });

const groups = new api.FailedErrorGroups({
  total: 4,
  truncated: false,
  groups: [
    new api.FailedErrorGroup({
      errorCategory: "HttpRequestException",
      count: 3,
      endpoints: ["Crm"],
      eventTypes: ["OrderPlaced"],
      latestOccurrence: moment("2026-09-25T10:00:00Z"),
      exampleErrorText: "HttpRequestException: 503",
      subGroups: [
        sub("HttpRequestException: 503 for <value>", [
          ref("aaaa1111"),
          ref("bbbb2222"),
        ]),
        sub("HttpRequestException: timeout", [ref("cccc3333")]),
      ],
    }),
    new api.FailedErrorGroup({
      errorCategory: "Unsupported",
      count: 1,
      endpoints: ["Erp"],
      eventTypes: ["OrderPlaced"],
      latestOccurrence: moment("2026-09-25T09:00:00Z"),
      exampleErrorText: "Unsupported: no handler for this event type",
      subGroups: [
        sub("Unsupported: no handler for this event type", [
          ref("dddd4444", "Erp"),
        ]),
      ],
    }),
  ],
});

const renderView = (overrides: Partial<FailedErrorGroupsProps> = {}) => {
  const onAct = overrides.onAct ?? vi.fn();
  render(
    <ToastProvider>
      <MemoryRouter>
        <FailedErrorGroupsView
          groups={groups}
          isLoading={false}
          onAct={onAct}
          {...overrides}
        />
      </MemoryRouter>
    </ToastProvider>,
  );
  return onAct;
};

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("FailedErrorGroupsView", () => {
  it("expands a category into its patterns, and a pattern into its failures with ?from=failed links", () => {
    const onOpen = vi.fn();
    renderView({ onOpen });
    expect(screen.queryByText("HttpRequestException: timeout")).toBeNull();

    fireEvent.click(screen.getByText("HttpRequestException"));
    expect(screen.getByText("2 patterns")).toBeTruthy();
    // The pattern cell comes before its identical example-error cell.
    const pattern = screen.getAllByText("HttpRequestException: timeout")[0];
    expect(screen.queryByText("cccc3333…")).toBeNull();

    fireEvent.click(pattern);
    const link = screen.getByText("cccc3333…").closest("a");
    expect(link?.getAttribute("href")).toBe(
      "/Message/Index/Crm/cccc3333/0?from=failed",
    );

    fireEvent.click(link!);
    expect(onOpen).toHaveBeenCalledWith(
      expect.objectContaining({ eventId: "cccc3333", endpointId: "Crm" }),
    );
  });

  it("expands a single-pattern category straight to its failures", () => {
    renderView();

    fireEvent.click(screen.getByText("Unsupported"));

    expect(screen.getByText("dddd4444…")).toBeTruthy();
  });

  it("resubmits every failure of a category after confirming via modal", () => {
    const onAct = renderView();

    fireEvent.click(screen.getByRole("button", { name: "Resubmit 3" }));

    const dialog = screen.getByRole("dialog", { name: "Confirm resubmit" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Resubmit 3" }));

    expect(onAct).toHaveBeenCalledTimes(1);
    const [action, events] = onAct.mock.calls[0];
    expect(action).toBe("Resubmit");
    expect(events.map((e: api.FailedEventRef) => e.eventId)).toEqual([
      "aaaa1111",
      "bbbb2222",
      "cccc3333",
    ]);
  });

  it("does nothing when the bulk action modal is cancelled", () => {
    const onAct = renderView();

    fireEvent.click(screen.getByRole("button", { name: "Resubmit 3" }));
    const dialog = screen.getByRole("dialog", { name: "Confirm resubmit" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));

    expect(onAct).not.toHaveBeenCalled();
  });

  it("confirms even a single Skip action and disables read-only endpoint actions", () => {
    const onAct = renderView({ canAct: (ep) => ep === "Erp" });

    // Crm group has no writable endpoints -> actions disabled
    const firstRow = screen
      .getByText("HttpRequestException")
      .closest("tr")!;
    expect(
      (
        within(firstRow).getByRole("button", {
          name: "Resubmit",
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(true);

    // Erp group has 1 writable failure -> Skip still asks for confirmation
    const erpRow = screen.getByText("Unsupported").closest("tr")!;
    fireEvent.click(within(erpRow).getByRole("button", { name: "Skip" }));
    const dialog = screen.getByRole("dialog", { name: "Confirm skip" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Skip" }));
    expect(onAct).toHaveBeenCalledWith("Skip", [
      expect.objectContaining({ eventId: "dddd4444" }),
    ]);
  });

  it("auto-expands the group and pattern containing expandEventId and marks paused endpoints", () => {
    renderView({
      expandEventId: "cccc3333",
      pausedEndpoints: new Set(["crm"]),
    });

    expect(screen.getByText("cccc3333…")).toBeTruthy();
    expect(screen.getAllByText("Crm · paused").length).toBeGreaterThan(0);
  });

  it("does not reopen a collapsed auto-expanded group when the groups reload", () => {
    const tree = (g: api.FailedErrorGroups) => (
      <ToastProvider>
        <MemoryRouter>
          <FailedErrorGroupsView
            groups={g}
            isLoading={false}
            onAct={vi.fn()}
            expandEventId="cccc3333"
          />
        </MemoryRouter>
      </ToastProvider>
    );
    const { rerender } = render(tree(groups));
    expect(screen.getByText("cccc3333…")).toBeTruthy();

    fireEvent.click(screen.getByText("HttpRequestException"));
    expect(screen.queryByText("cccc3333…")).toBeNull();

    // A refresh hands the view a new groups object holding the same failure.
    rerender(tree(new api.FailedErrorGroups({ ...groups })));
    expect(screen.queryByText("cccc3333…")).toBeNull();
  });

  it("renders reported ticket deep-links and Reported… label on enriched grouped rows", () => {
    const reportedRef = new api.FailedEventRef({
      ...ref("dddd4444", "Erp"),
      isReported: true,
      ticketId: "OPS-88",
      reportedBy: "alice",
    });
    const onReport = vi.fn();
    renderView({
      groups: new api.FailedErrorGroups({
        total: 1,
        truncated: false,
        groups: [
          new api.FailedErrorGroup({
            errorCategory: "Unsupported",
            count: 1,
            endpoints: ["Erp"],
            eventTypes: ["OrderPlaced"],
            latestOccurrence: moment("2026-09-25T09:00:00Z"),
            exampleErrorText: "Unsupported: no handler",
            subGroups: [sub("Unsupported: no handler", [reportedRef])],
          }),
        ],
      }),
      ticketLinkTemplate: "https://tickets.example.com/{ticket}",
      onReport,
    });

    fireEvent.click(screen.getByText("Unsupported"));
    const link = screen.getByText("OPS-88").closest("a");
    expect(link?.getAttribute("href")).toBe(
      "https://tickets.example.com/OPS-88",
    );
    const expandedRow = screen.getByText("dddd4444…").closest("tr")!;
    fireEvent.click(within(expandedRow).getByRole("button", { name: "Reported…" }));
    expect(onReport).toHaveBeenCalledWith([reportedRef]);
  });

  it("pages a large pattern twenty failures at a time", () => {
    const many = Array.from({ length: 25 }, (_, i) =>
      ref(`e${String(i).padStart(7, "0")}`),
    );
    render(
      <ToastProvider>
        <MemoryRouter>
          <FailedErrorGroupsView
            groups={
              new api.FailedErrorGroups({
                total: 25,
                truncated: false,
                groups: [
                  new api.FailedErrorGroup({
                    errorCategory: "TimeoutException",
                    count: 25,
                    subGroups: [sub("TimeoutException: slow", many)],
                  }),
                ],
              })
            }
            isLoading={false}
            onAct={vi.fn()}
          />
        </MemoryRouter>
      </ToastProvider>,
    );

    fireEvent.click(screen.getByText("TimeoutException"));
    expect(screen.getAllByText(/^e\d{7}…$/)).toHaveLength(20);

    fireEvent.click(screen.getByRole("button", { name: "Show 5 more" }));
    expect(screen.getAllByText(/^e\d{7}…$/)).toHaveLength(25);
  });
});
