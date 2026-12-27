import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { MemoryRouter, Route, Routes, useNavigate } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "api-client";
import Topology from "./topology";

const mocks = vi.hoisted(() => ({
  getAdminServicebusTopics: vi.fn(),
  getAdminServicebusSubscriptions: vi.fn(),
  postAdminServicebusSubscriptionPurge: vi.fn(),
  postAdminServicebusSubscriptionRecreate: vi.fn(),
  deleteAdminServicebusSubscription: vi.fn(),
  deleteAdminServicebusTopic: vi.fn(),
  getAdminServicebusResolverDeadletters: vi.fn(),
  postAdminServicebusResolverDeadlettersResubmit: vi.fn(),
}));

vi.mock("hooks/app-status", () => ({
  useStorageProvider: () => "SQL Server",
}));

vi.mock("components/admin/asyncapi-export", () => ({
  default: () => <div data-testid="asyncapi-stub" />,
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    getAdminServicebusTopics = mocks.getAdminServicebusTopics;
    getAdminServicebusSubscriptions = mocks.getAdminServicebusSubscriptions;
    postAdminServicebusSubscriptionPurge =
      mocks.postAdminServicebusSubscriptionPurge;
    postAdminServicebusSubscriptionRecreate =
      mocks.postAdminServicebusSubscriptionRecreate;
    deleteAdminServicebusSubscription = mocks.deleteAdminServicebusSubscription;
    deleteAdminServicebusTopic = mocks.deleteAdminServicebusTopic;
    getAdminServicebusResolverDeadletters =
      mocks.getAdminServicebusResolverDeadletters;
    postAdminServicebusResolverDeadlettersResubmit =
      mocks.postAdminServicebusResolverDeadlettersResubmit;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

function topicOverview(name: string) {
  return new api.ServiceBusTopicOverview({
    name,
    status: "Active",
    isKnownToPlatform: true,
    isSystemTopic: false,
    subscriptionCount: 2,
    activeMessageCount: name === "topic-b" ? 250 : 1,
    deadLetterMessageCount: 0,
    transferMessageCount: 0,
    transferDeadLetterMessageCount: 0,
    scheduledMessageCount: 0,
    sizeInBytes: 0,
  });
}

function subscriptionInfo(
  topicName: string,
  name: string,
  activeMessageCount: number,
  overrides: Record<string, unknown> = {},
) {
  return {
    name,
    topicName,
    status: "Active",
    requiresSession: false,
    forwardTo: null,
    expectedForwardTo: null,
    ruleNames: [],
    missingRuleNames: [],
    detachableRuleNames: [],
    canRecreate: true,
    activeMessageCount,
    deadLetterMessageCount: 0,
    transferMessageCount: 0,
    transferDeadLetterMessageCount: 0,
    totalMessageCount: activeMessageCount,
    ...overrides,
  };
}

let navigateRef: ReturnType<typeof useNavigate> | undefined;
function NavigationProbe() {
  navigateRef = useNavigate();
  return null;
}

const TOPICS = [topicOverview("topic-a"), topicOverview("topic-b")];

beforeEach(() => {
  navigateRef = undefined;
  mocks.getAdminServicebusTopics.mockReset().mockResolvedValue(TOPICS);
  mocks.getAdminServicebusSubscriptions
    .mockReset()
    .mockImplementation((topicName: string) =>
      topicName === "topic-a"
        ? Promise.resolve([
            subscriptionInfo("topic-a", "Deferred", 1),
            subscriptionInfo("topic-a", "topic-a-only-sub", 0),
          ])
        : Promise.resolve([
            subscriptionInfo("topic-b", "Deferred", 250),
            subscriptionInfo("topic-b", "topic-b-only-sub", 0),
          ]),
    );
  mocks.postAdminServicebusSubscriptionPurge
    .mockReset()
    .mockResolvedValue({ processed: 1, succeeded: 1, failed: 0, errors: [] });
  mocks.postAdminServicebusSubscriptionRecreate
    .mockReset()
    .mockResolvedValue({ succeeded: true });
  mocks.deleteAdminServicebusSubscription
    .mockReset()
    .mockResolvedValue({ succeeded: true });
  mocks.deleteAdminServicebusTopic
    .mockReset()
    .mockResolvedValue({ succeeded: true, message: "Deleted legacy-topic." });
  mocks.getAdminServicebusResolverDeadletters.mockReset().mockResolvedValue({
    totalMessageCount: 2,
    isTruncated: false,
    snapshotLimit: 500,
    reasons: [{ reason: "TransientError", count: 2 }],
  });
  mocks.postAdminServicebusResolverDeadlettersResubmit
    .mockReset()
    .mockResolvedValue({
      processed: 2,
      succeeded: 2,
      failed: 0,
      errors: [],
    });
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

function renderTopology(initialEntries: string[]) {
  return render(
    <MemoryRouter initialEntries={initialEntries}>
      <Routes>
        <Route path="/Topology/:view?" element={<Topology />} />
      </Routes>
      <NavigationProbe />
    </MemoryRouter>,
  );
}

describe("Topology topic switching safety", () => {
  it.each([
    { action: "Purge", dialogTitle: "Purge subscription" },
    { action: "Delete", dialogTitle: "Delete subscription" },
    {
      action: "Delete & recreate",
      dialogTitle: "Delete & recreate subscription",
    },
  ])(
    "dismisses the open $action confirmation when browser Back switches to another topic",
    async ({ action, dialogTitle }) => {
      renderTopology(["/Topology?topic=topic-b", "/Topology?topic=topic-a"]);

      // Wait for topic-a's Deferred subscription (1 message) to load and select it.
      const deferredButton = await screen.findByRole("button", {
        name: "Deferred",
      });
      fireEvent.click(deferredButton);

      const inspector = screen.getByRole("complementary", {
        name: "Inspector",
      });
      fireEvent.click(within(inspector).getByRole("button", { name: action }));

      expect(
        await screen.findByRole("dialog", { name: dialogTitle }),
      ).toBeDefined();

      // Navigate Back to topic-b while the confirmation modal is open.
      await act(async () => {
        navigateRef!(-1);
      });

      await waitFor(() =>
        expect(screen.getByText("topic-b-only-sub")).toBeDefined(),
      );
      expect(screen.queryByRole("dialog")).toBeNull();
      expect(mocks.postAdminServicebusSubscriptionPurge).not.toHaveBeenCalled();
      expect(
        mocks.postAdminServicebusSubscriptionRecreate,
      ).not.toHaveBeenCalled();
      expect(mocks.deleteAdminServicebusSubscription).not.toHaveBeenCalled();
    },
  );

  it("ignores a delayed manual refresh from topic A after switching to topic B", async () => {
    renderTopology(["/Topology?topic=topic-a"]);

    await screen.findByText("topic-a-only-sub");

    // Start a manual refresh on topic A whose topics call is delayed.
    let resolveDelayedTopics!: (value: unknown) => void;
    mocks.getAdminServicebusTopics.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveDelayedTopics = resolve;
        }),
    );

    fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
    await waitFor(() => expect(resolveDelayedTopics).toBeDefined());

    // While topic A's refresh is still waiting on topics, switch to topic B
    // and wait for topic B's subscriptions to finish loading.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    await screen.findByText("topic-b-only-sub");

    // Now release topic A's delayed topics request.
    await act(async () => {
      resolveDelayedTopics(TOPICS);
      await Promise.resolve();
      await Promise.resolve();
    });

    // Topic B's subscriptions must remain displayed; topic A's rows must never overwrite them.
    expect(screen.getByText("topic-b-only-sub")).toBeDefined();
    expect(screen.queryByText("topic-a-only-sub")).toBeNull();
  });

  it("retains auto-refresh and the platform membership filter across topic switches", async () => {
    mocks.getAdminServicebusTopics.mockResolvedValue([
      topicOverview("topic-a"),
      new api.ServiceBusTopicOverview({
        name: "external-topic",
        status: "Active",
        isKnownToPlatform: false,
        isSystemTopic: false,
        subscriptionCount: 1,
        activeMessageCount: 0,
        deadLetterMessageCount: 0,
        transferMessageCount: 0,
        transferDeadLetterMessageCount: 0,
        scheduledMessageCount: 0,
        sizeInBytes: 0,
      }),
    ]);

    renderTopology(["/Topology"]);
    const topicsTable = await screen.findByRole("table");
    await within(topicsTable).findByRole("button", {
      name: "external-topic",
    });

    const autoRefresh = screen.getByRole("checkbox", {
      name: "Auto-refresh counts every 10 seconds",
    }) as HTMLInputElement;
    fireEvent.click(autoRefresh);
    expect(autoRefresh.checked).toBe(true);

    const filter = screen.getByRole("combobox", {
      name: "Filter topics by platform membership",
    }) as HTMLSelectElement;
    fireEvent.change(filter, { target: { value: "platform" } });
    expect(filter.value).toBe("platform");

    // Switch to topic-a and back to All topics.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-a" }));
    await screen.findByText("topic-a-only-sub");
    expect(
      (
        screen.getByRole("checkbox", {
          name: "Auto-refresh counts every 10 seconds",
        }) as HTMLInputElement
      ).checked,
    ).toBe(true);

    fireEvent.click(within(chips).getByRole("button", { name: "All topics" }));
    await waitFor(() =>
      expect(
        (
          screen.getByRole("combobox", {
            name: "Filter topics by platform membership",
          }) as HTMLSelectElement
        ).value,
      ).toBe("platform"),
    );
    expect(
      (
        screen.getByRole("checkbox", {
          name: "Auto-refresh counts every 10 seconds",
        }) as HTMLInputElement
      ).checked,
    ).toBe(true);
  });

  it("reports a confirmed purge's outcome naming topic A after switching to topic B without refreshing A", async () => {
    let resolvePurge!: (value: unknown) => void;
    mocks.postAdminServicebusSubscriptionPurge.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolvePurge = resolve;
        }),
    );

    renderTopology(["/Topology?topic=topic-a"]);
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    const inspector = screen.getByRole("complementary", { name: "Inspector" });
    fireEvent.click(within(inspector).getByRole("button", { name: "Purge" }));

    const dialog = await screen.findByRole("dialog", {
      name: "Purge subscription",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("Deferred"), {
      target: { value: "Deferred" },
    });
    fireEvent.click(within(dialog).getByRole("button", { name: "Purge messages" }));
    await waitFor(() => expect(resolvePurge).toBeDefined());

    // Switch to topic B while A's purge is still running.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    await screen.findByText("topic-b-only-sub");
    const subCallsBeforeComplete =
      mocks.getAdminServicebusSubscriptions.mock.calls.length;

    await act(async () => {
      resolvePurge({ processed: 1, succeeded: 1, failed: 0, errors: [] });
      await Promise.resolve();
      await Promise.resolve();
    });

    const status = await screen.findByRole("status");
    expect(status.textContent).toContain("topic-a");
    expect(status.textContent).toContain("Deferred");
    expect(status.textContent).toContain("Purged 1 message(s).");
    expect(screen.getByText("topic-b-only-sub")).toBeDefined();
    expect(mocks.getAdminServicebusSubscriptions.mock.calls.length).toBe(
      subCallsBeforeComplete,
    );
  });

  it("blocks a second purge on topic A after switching away and back while the first runs, then refreshes A on completion", async () => {
    let resolvePurge!: (value: unknown) => void;
    mocks.postAdminServicebusSubscriptionPurge.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolvePurge = resolve;
        }),
    );

    renderTopology(["/Topology?topic=topic-a"]);
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    const inspector = screen.getByRole("complementary", { name: "Inspector" });
    fireEvent.click(within(inspector).getByRole("button", { name: "Purge" }));

    const dialog = await screen.findByRole("dialog", {
      name: "Purge subscription",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("Deferred"), {
      target: { value: "Deferred" },
    });
    fireEvent.click(within(dialog).getByRole("button", { name: "Purge messages" }));
    await waitFor(() => expect(resolvePurge).toBeDefined());

    // Leave topic A for topic B, then return to topic A before purge completes.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    await screen.findByText("topic-b-only-sub");

    fireEvent.click(within(chips).getByRole("button", { name: "topic-a" }));
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));

    const purgeButton = within(
      screen.getByRole("complementary", { name: "Inspector" }),
    ).getByRole("button", { name: "Purge" }) as HTMLButtonElement;
    expect(purgeButton.disabled).toBe(true);

    const callsBeforeComplete =
      mocks.getAdminServicebusSubscriptions.mock.calls.filter(
        ([name]) => name === "topic-a",
      ).length;

    await act(async () => {
      resolvePurge({ processed: 1, succeeded: 1, failed: 0, errors: [] });
      await Promise.resolve();
      await Promise.resolve();
    });

    await waitFor(() =>
      expect(
        mocks.getAdminServicebusSubscriptions.mock.calls.filter(
          ([name]) => name === "topic-a",
        ).length,
      ).toBe(callsBeforeComplete + 1),
    );
  });

  it("keeps the user on topic B and names topic A when deleting external topic A finishes late", async () => {
    const externalTopic = new api.ServiceBusTopicOverview({
      name: "legacy-topic",
      status: "Active",
      isKnownToPlatform: false,
      isSystemTopic: false,
      subscriptionCount: 1,
      activeMessageCount: 0,
      deadLetterMessageCount: 0,
      transferMessageCount: 0,
      transferDeadLetterMessageCount: 0,
      scheduledMessageCount: 0,
      sizeInBytes: 0,
    });
    mocks.getAdminServicebusTopics.mockResolvedValue([
      externalTopic,
      topicOverview("topic-b"),
    ]);
    let resolveDelete!: (value: unknown) => void;
    mocks.deleteAdminServicebusTopic.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveDelete = resolve;
        }),
    );

    renderTopology(["/Topology?topic=legacy-topic"]);
    const deleteBtn = await screen.findByRole("button", {
      name: "Delete topic",
    });
    fireEvent.click(deleteBtn);

    const dialog = await screen.findByRole("dialog", { name: "Delete topic" });
    fireEvent.change(within(dialog).getByPlaceholderText("legacy-topic"), {
      target: { value: "legacy-topic" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: "Delete topic permanently" }),
    );
    await waitFor(() => expect(resolveDelete).toBeDefined());

    // Switch to topic B while deletion of legacy-topic is in flight.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    await screen.findByText("topic-b-only-sub");

    await act(async () => {
      resolveDelete({ succeeded: true, message: "Deleted legacy-topic." });
      await Promise.resolve();
      await Promise.resolve();
    });

    // Must remain on topic B and surface the outcome naming legacy-topic.
    expect(screen.getByText("topic-b-only-sub")).toBeDefined();
    const status = await screen.findByRole("status");
    expect(status.textContent).toContain("legacy-topic");
  });

  it("preserves Resolver replay outcome and skips obsolete reads after switching away from Resolver", async () => {
    mocks.getAdminServicebusTopics.mockResolvedValue([
      topicOverview("Resolver"),
      topicOverview("topic-b"),
    ]);
    mocks.getAdminServicebusSubscriptions.mockImplementation((name: string) =>
      name === "Resolver"
        ? Promise.resolve([
            subscriptionInfo("Resolver", "Resolver", 0, {
              requiresSession: true,
              deadLetterMessageCount: 2,
            }),
          ])
        : Promise.resolve([
            subscriptionInfo("topic-b", "Deferred", 250),
            subscriptionInfo("topic-b", "topic-b-only-sub", 0),
          ]),
    );
    let resolveReplay!: (value: unknown) => void;
    mocks.postAdminServicebusResolverDeadlettersResubmit.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveReplay = resolve;
        }),
    );

    renderTopology(["/Topology?topic=Resolver"]);
    const subsTable = await screen.findByRole("table", {
      name: "Subscriptions",
    });
    fireEvent.click(
      await within(subsTable).findByRole("button", { name: "Resolver" }),
    );
    fireEvent.click(
      await screen.findByRole("button", { name: "Inspect dead letters" }),
    );
    const submitBtn = await screen.findByRole("button", {
      name: "Resubmit 2 messages",
    });
    fireEvent.click(submitBtn);
    await waitFor(() => expect(resolveReplay).toBeDefined());

    const deadletterCallsBeforeLeave =
      mocks.getAdminServicebusResolverDeadletters.mock.calls.length;
    const resolverSubCallsBeforeLeave =
      mocks.getAdminServicebusSubscriptions.mock.calls.filter(
        ([name]) => name === "Resolver",
      ).length;

    // Switch to topic B while replay is in flight.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    await screen.findByText("topic-b-only-sub");

    await act(async () => {
      resolveReplay({ processed: 2, succeeded: 2, failed: 0, errors: [] });
      await Promise.resolve();
      await Promise.resolve();
    });

    const status = await screen.findByRole("status");
    expect(status.textContent).toContain("Resolver");
    expect(status.textContent).toContain("Resubmitted 2 of 2 message(s).");
    expect(mocks.getAdminServicebusResolverDeadletters.mock.calls.length).toBe(
      deadletterCallsBeforeLeave,
    );
    expect(
      mocks.getAdminServicebusSubscriptions.mock.calls.filter(
        ([name]) => name === "Resolver",
      ).length,
    ).toBe(resolverSubCallsBeforeLeave);
  });

  it("clears typed confirmation text when opening the same subscription name on another topic", async () => {
    renderTopology(["/Topology?topic=topic-a"]);
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    fireEvent.click(
      within(screen.getByRole("complementary", { name: "Inspector" })).getByRole(
        "button",
        { name: "Purge" },
      ),
    );
    const dialogA = await screen.findByRole("dialog", {
      name: "Purge subscription",
    });
    fireEvent.change(within(dialogA).getByPlaceholderText("Deferred"), {
      target: { value: "Deferred" },
    });

    // Switch to topic B without closing, then open Purge on topic B's Deferred.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    fireEvent.click(
      within(screen.getByRole("complementary", { name: "Inspector" })).getByRole(
        "button",
        { name: "Purge" },
      ),
    );

    const dialogB = await screen.findByRole("dialog", {
      name: "Purge subscription",
    });
    const input = within(dialogB).getByPlaceholderText(
      "Deferred",
    ) as HTMLInputElement;
    expect(input.value).toBe("");
    expect(
      (
        within(dialogB).getByRole("button", {
          name: "Purge messages",
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(true);
  });

  it("blocks destructive actions on every topic and casing while one action runs, showing which topic is busy", async () => {
    mocks.getAdminServicebusTopics.mockResolvedValue([
      topicOverview("Orders"),
      topicOverview("topic-b"),
    ]);
    mocks.getAdminServicebusSubscriptions.mockImplementation((name: string) =>
      name.toLowerCase() === "orders"
        ? Promise.resolve([subscriptionInfo(name, "Deferred", 1)])
        : Promise.resolve([
            subscriptionInfo("topic-b", "Deferred", 250),
            subscriptionInfo("topic-b", "topic-b-only-sub", 0),
          ]),
    );
    let resolvePurge!: (value: unknown) => void;
    mocks.postAdminServicebusSubscriptionPurge.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolvePurge = resolve;
        }),
    );

    renderTopology(["/Topology?topic=Orders"]);
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    fireEvent.click(
      within(screen.getByRole("complementary", { name: "Inspector" })).getByRole(
        "button",
        { name: "Purge" },
      ),
    );
    const dialog = await screen.findByRole("dialog", {
      name: "Purge subscription",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("Deferred"), {
      target: { value: "Deferred" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: "Purge messages" }),
    );
    await waitFor(() => expect(resolvePurge).toBeDefined());

    // Switch to topic-b: the running note names Orders / Deferred and disables topic-b's actions.
    const chips = screen.getByRole("group", { name: "Topic" });
    fireEvent.click(within(chips).getByRole("button", { name: "topic-b" }));
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    expect(screen.getByText(/Purge running on/)).toBeDefined();
    expect(screen.getByText("Orders / Deferred")).toBeDefined();
    const inspectorB = screen.getByRole("complementary", { name: "Inspector" });
    expect(
      (within(inspectorB).getByRole("button", { name: "Purge" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);
    expect(
      (within(inspectorB).getByRole("button", { name: "Delete" }) as HTMLButtonElement)
        .disabled,
    ).toBe(true);

    // Navigate to lowercase "orders": still blocked while "Orders" purge runs.
    await act(async () => {
      navigateRef!("/Topology?topic=orders");
    });
    fireEvent.click(await screen.findByRole("button", { name: "Deferred" }));
    expect(
      (
        within(
          screen.getByRole("complementary", { name: "Inspector" }),
        ).getByRole("button", { name: "Purge" }) as HTMLButtonElement
      ).disabled,
    ).toBe(true);
    expect(mocks.postAdminServicebusSubscriptionPurge).toHaveBeenCalledTimes(1);

    // Finish the purge: controls re-enable.
    await act(async () => {
      resolvePurge({ processed: 1, succeeded: 1, failed: 0, errors: [] });
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(screen.queryByText(/Purge running on/)).toBeNull();
    expect(
      (
        within(
          screen.getByRole("complementary", { name: "Inspector" }),
        ).getByRole("button", { name: "Purge" }) as HTMLButtonElement
      ).disabled,
    ).toBe(false);
  });

  it("refreshes the Resolver dead-letter dialog after a partial replay and releases the lock before refresh finishes", async () => {
    mocks.getAdminServicebusTopics.mockResolvedValue([
      topicOverview("Resolver"),
      topicOverview("topic-b"),
    ]);
    mocks.getAdminServicebusSubscriptions.mockImplementation((name: string) =>
      name === "Resolver"
        ? Promise.resolve([
            subscriptionInfo("Resolver", "Resolver", 0, {
              requiresSession: true,
              deadLetterMessageCount: 2,
            }),
            subscriptionInfo("Resolver", "Resolver-2", 0, {
              requiresSession: true,
              deadLetterMessageCount: 1,
            }),
          ])
        : Promise.resolve([subscriptionInfo("topic-b", "Deferred", 250)]),
    );
    mocks.getAdminServicebusResolverDeadletters
      .mockResolvedValueOnce({
        totalMessageCount: 2,
        isTruncated: false,
        snapshotLimit: 500,
        reasons: [{ reason: "TransientError", count: 2 }],
      })
      .mockResolvedValueOnce({
        totalMessageCount: 1,
        isTruncated: false,
        snapshotLimit: 500,
        reasons: [{ reason: "TransientError", count: 1 }],
      });
    mocks.postAdminServicebusResolverDeadlettersResubmit.mockResolvedValueOnce({
      processed: 2,
      succeeded: 1,
      failed: 1,
      errors: [],
    });

    renderTopology(["/Topology?topic=Resolver"]);
    const subsTable = await screen.findByRole("table", {
      name: "Subscriptions",
    });
    fireEvent.click(
      await within(subsTable).findByRole("button", { name: "Resolver" }),
    );
    fireEvent.click(
      await screen.findByRole("button", { name: "Inspect dead letters" }),
    );
    const submitBtn = await screen.findByRole("button", {
      name: "Resubmit 2 messages",
    });

    // Post-replay topics refresh never answers; it must NOT leave controls locked.
    mocks.getAdminServicebusTopics.mockImplementationOnce(
      () => new Promise(() => {}),
    );

    fireEvent.click(submitBtn);

    const dialog = screen.getByRole("dialog");
    expect(
      await within(dialog).findByText(
        "Resubmitted 1 of 2 messages; 1 remain dead-lettered.",
      ),
    ).toBeDefined();
    expect(
      await within(dialog).findByRole("button", { name: "Resubmit 1 message" }),
    ).toBeDefined();

    const closeBtns = within(dialog).getAllByRole("button", {
      name: "Close",
    }) as HTMLButtonElement[];
    expect(closeBtns.every((button) => !button.disabled)).toBe(true);
    fireEvent.click(closeBtns[closeBtns.length - 1]);

    // Other Resolver subscriptions remain inspectable even while topics refresh is stalled.
    fireEvent.click(
      await within(subsTable).findByRole("button", { name: "Resolver-2" }),
    );
    const inspectOther = screen.getByRole("button", {
      name: "Inspect dead letters",
    }) as HTMLButtonElement;
    expect(inspectOther.disabled).toBe(false);
  });

  it("keeps the deletion result visible after returning to All topics when deleting the open external topic", async () => {
    const externalTopic = new api.ServiceBusTopicOverview({
      name: "legacy-topic",
      status: "Active",
      isKnownToPlatform: false,
      isSystemTopic: false,
      subscriptionCount: 1,
      activeMessageCount: 0,
      deadLetterMessageCount: 0,
      transferMessageCount: 0,
      transferDeadLetterMessageCount: 0,
      scheduledMessageCount: 0,
      sizeInBytes: 0,
    });
    mocks.getAdminServicebusTopics.mockResolvedValue([
      externalTopic,
      topicOverview("topic-b"),
    ]);

    renderTopology(["/Topology?topic=legacy-topic"]);
    fireEvent.click(
      await screen.findByRole("button", { name: "Delete topic" }),
    );
    const dialog = await screen.findByRole("dialog", { name: "Delete topic" });
    fireEvent.change(within(dialog).getByPlaceholderText("legacy-topic"), {
      target: { value: "legacy-topic" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: "Delete topic permanently" }),
    );

    // Wait until navigation back to All topics has settled; deletion result naming legacy-topic must still be visible.
    await screen.findByRole("combobox", {
      name: "Filter topics by platform membership",
    });
    const status = screen.getByRole("status");
    expect(status.textContent).toContain("legacy-topic");
    expect(status.textContent).toContain("Deleted legacy-topic.");
  });
});
