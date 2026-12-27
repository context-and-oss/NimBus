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
});
