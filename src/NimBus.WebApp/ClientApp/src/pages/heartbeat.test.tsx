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
import { MemoryRouter } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import Heartbeat from "./heartbeat";

const mocks = vi.hoisted(() => ({
  getHeartbeatPage: vi.fn(),
  subscribeHeartbeatUpdates: vi.fn(),
  heartbeatUpdate: undefined as (() => void) | undefined,
  access: { current: null as Record<string, unknown> | null },
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    getHeartbeatPage = mocks.getHeartbeatPage;
  }

  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

vi.mock("lib/grid-events-connection", () => ({
  subscribeHeartbeatUpdates: mocks.subscribeHeartbeatUpdates,
}));

vi.mock("hooks/use-access", () => ({
  useAccess: () => ({ access: mocks.access.current }),
}));

vi.mock("components/admin/platform-services-card", () => ({
  default: () => <section aria-label="Platform services" />,
}));

function page(overrides: Record<string, unknown> = {}) {
  return {
    windowDays: 30,
    adaptersTotal: 2,
    adaptersReporting: 1,
    fleetUptime: 0.975,
    missedBeatsToday: 3,
    longestGap: 5400,
    adaptersNeedingAttention: ["erp"],
    adapters: [
      {
        endpointId: "crm",
        status: "Unsupported",
        liveness: "alive",
        uptime: 0.95,
        days: [
          {
            dayUtc: moment.utc("2026-08-16T00:00:00Z"),
            state: "partial",
            expected: 20,
            received: 19,
            missed: 1,
            coverage: 0.5,
          },
        ],
      },
    ],
    gaps: [
      {
        endpointId: "erp",
        fromUtc: moment.utc("2026-08-16T08:00:00Z"),
        durationSeconds: 5400,
        ongoing: true,
        cause: "No response",
      },
    ],
    ...overrides,
  };
}

beforeEach(() => {
  mocks.access.current = null;
  mocks.getHeartbeatPage.mockReset().mockResolvedValue(page());
  mocks.heartbeatUpdate = undefined;
  mocks.subscribeHeartbeatUpdates
    .mockReset()
    .mockImplementation((onUpdate: () => void) => {
      mocks.heartbeatUpdate = onUpdate;
      return { dispose: vi.fn() };
    });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("Heartbeat page", () => {
  it("renders fleet history without treating an unsupported responder as offline", async () => {
    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    expect(await screen.findByText("1/2")).toBeTruthy();
    expect(screen.getByText("97.5%")).toBeTruthy();
    expect(screen.getByText("Unsupported")).toBeTruthy();
    expect(screen.getByText("pre-heartbeat SDK")).toBeTruthy();
    expect(screen.getByLabelText("16 Aug: partial")).toBeTruthy();
    expect(screen.getAllByText("1.5h")).toHaveLength(1);
    expect(screen.queryByText("Recent gaps")).toBeNull();
    expect(screen.queryByText("ongoing")).toBeNull();
    expect(mocks.getHeartbeatPage).toHaveBeenCalledWith(30);
  });

  it("reloads with the selected history window", async () => {
    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    await screen.findByText("1/2");
    fireEvent.click(screen.getByRole("button", { name: "7d" }));

    await waitFor(() =>
      expect(mocks.getHeartbeatPage).toHaveBeenLastCalledWith(7),
    );
  });

  it("offers only the 7 and 30 day history windows", async () => {
    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    await screen.findByText("1/2");
    const windows = within(
      screen.getByLabelText("Heartbeat history window"),
    ).getAllByRole("button");
    expect(windows.map((button) => button.textContent)).toEqual(["7d", "30d"]);
  });

  it("surfaces load failures", async () => {
    mocks.getHeartbeatPage.mockRejectedValue(new Error("history unavailable"));

    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    expect((await screen.findByRole("alert")).textContent).toContain(
      "history unavailable",
    );
  });

  it("refreshes when the heartbeat hub publishes an update", async () => {
    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    await screen.findByText("1/2");
    expect(mocks.heartbeatUpdate).toBeTypeOf("function");
    act(() => mocks.heartbeatUpdate?.());

    await waitFor(() =>
      expect(mocks.getHeartbeatPage).toHaveBeenCalledTimes(2),
    );
  });
  // Platform services moved here from Admin → Health. Its API is
  // site-Owner only, so everyone else sees the page as before.
  it("shows Platform services to a site Owner", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };

    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    expect(await screen.findByRole("region", { name: "Platform services" })).toBeTruthy();
  });

  it("hides Platform services from everyone else", async () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };

    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    await screen.findByText("1/2");
    expect(screen.queryByRole("region", { name: "Platform services" })).toBeNull();
  });

  // The probing settings are one click away for those who can change them.
  it("links a site Owner to the probing settings", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };

    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    const link = await screen.findByRole("link", { name: /Configure probing/ });
    expect(link.getAttribute("href")).toBe("/Settings/heartbeat");
  });

  it("does not offer the probing settings to anyone else", async () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };

    render(
      <MemoryRouter>
        <Heartbeat />
      </MemoryRouter>,
    );

    await screen.findByText("1/2");
    expect(screen.queryByRole("link", { name: /Configure probing/ })).toBeNull();
  });

  describe("UTC calendar day labels across time zones", () => {
    const originalTz = process.env.TZ;

    afterEach(() => {
      if (originalTz === undefined) delete process.env.TZ;
      else process.env.TZ = originalTz;
    });

    it.each([
      ["west of UTC", "America/Los_Angeles"],
      ["east of UTC", "Asia/Tokyo"],
    ])(
      "labels deserialized UTC days by their UTC calendar date %s (%s)",
      async (_side, timeZone) => {
        process.env.TZ = timeZone;
        const deserializedDay = api.HeartbeatDay.fromJS({
          dayUtc: "2026-08-16T00:00:00Z",
          state: "full",
          expected: 24,
          received: 24,
          missed: 0,
          coverage: 1,
        });
        mocks.getHeartbeatPage.mockResolvedValue(
          page({
            adapters: [
              {
                endpointId: "crm",
                status: "On",
                liveness: "alive",
                uptime: 1,
                days: [deserializedDay],
              },
            ],
          }),
        );

        render(
          <MemoryRouter>
            <Heartbeat />
          </MemoryRouter>,
        );

        const cell = await screen.findByLabelText("16 Aug: full");
        expect(cell.getAttribute("title")).toBe(
          "16 Aug: full; 24h observed; 0 missed",
        );
      },
    );
  });
});
