import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import Sidebar from "./sidebar";
import { simulationStatus } from "components/simulate/simulation-fixtures";

const mocks = vi.hoisted(() => ({
  access: { current: { canManageAccessControl: true, endpointRoles: [] } as Record<string, unknown> | null },
  getAdminSimulation: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") = await vi.importActual("api-client");
  class FakeClient {
    getAdminSimulation = mocks.getAdminSimulation;
    getEndpointStatusCountAll = vi.fn().mockResolvedValue([]);
    getApprovals = vi.fn().mockResolvedValue({ items: [], pending: 0 });
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});
vi.mock("hooks/use-access", () => ({ useAccess: () => ({ access: mocks.access.current }) }));
vi.mock("hooks/app-status", () => ({ useEnv: () => "dev" }));
vi.mock("components/sidebar-user-footer", () => ({ default: () => null }));

const originalFetch = globalThis.fetch;

beforeEach(() => {
  mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
  mocks.getAdminSimulation.mockReset().mockResolvedValue(simulationStatus({ enabled: false }));
});

afterEach(() => {
  cleanup();
  globalThis.fetch = originalFetch;
});

describe("Sidebar Settings anomaly badge", () => {
  it("shows a danger attention pill on Settings when critical agent anomalies exist", async () => {
    globalThis.fetch = vi.fn().mockResolvedValue(
      Response.json({
        windowMinutes: 5,
        hasCritical: true,
        anomalies: [
          {
            id: "k1:agent_id_mismatch",
            keyId: "k1",
            agentId: "enrichment-agent",
            claimedAgentId: "wrong-agent",
            reason: "agent_id_mismatch",
            httpStatus: 403,
            severity: "critical",
            countInWindow: 60,
            ratePerMinute: 12,
            firstSeenUtc: "2026-10-11T11:55:00Z",
            lastSeenUtc: "2026-10-11T12:00:00Z",
          },
        ],
      }),
    ) as unknown as typeof fetch;

    render(
      <MemoryRouter>
        <Sidebar />
      </MemoryRouter>,
    );

    const pill = await screen.findByLabelText("1 agent traffic anomaly");
    expect(pill.className).toContain("bg-status-danger");
    expect(pill.textContent).toBe("1");
  });

  it("shows a warning pill when only warning anomalies exist", async () => {
    globalThis.fetch = vi.fn().mockResolvedValue(
      Response.json({
        windowMinutes: 5,
        hasCritical: false,
        anomalies: [
          {
            id: "k1:revoked_key",
            keyId: "k1",
            agentId: "enrichment-agent",
            claimedAgentId: null,
            reason: "revoked_key",
            httpStatus: 401,
            severity: "warning",
            countInWindow: 4,
            ratePerMinute: 0.8,
            firstSeenUtc: "2026-10-11T11:55:00Z",
            lastSeenUtc: "2026-10-11T12:00:00Z",
          },
          {
            id: "anonymous:unknown_key",
            keyId: null,
            agentId: null,
            claimedAgentId: null,
            reason: "unknown_key",
            httpStatus: 401,
            severity: "warning",
            countInWindow: 12,
            ratePerMinute: 2.4,
            firstSeenUtc: "2026-10-11T11:55:00Z",
            lastSeenUtc: "2026-10-11T12:00:00Z",
          },
        ],
      }),
    ) as unknown as typeof fetch;

    render(
      <MemoryRouter>
        <Sidebar />
      </MemoryRouter>,
    );

    const pill = await screen.findByLabelText("2 agent traffic anomalies");
    expect(pill.className).toContain("bg-status-warning-50");
    expect(pill.textContent).toBe("2");
  });

  it("does not poll anomalies for non-Owners", async () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };
    const fetchMock = vi.fn();
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    render(
      <MemoryRouter>
        <Sidebar />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("NimBus")).toBeTruthy());
    expect(fetchMock).not.toHaveBeenCalled();
    expect(screen.queryByLabelText(/agent traffic anomal/)).toBeNull();
  });
});
