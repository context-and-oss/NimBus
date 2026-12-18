import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import Sidebar from "./sidebar";
import { resetEndpointStatusStoreForTests } from "lib/endpoint-status-store";

const mocks = vi.hoisted(() => ({
  access: { current: { canManageAccessControl: true, endpointRoles: [] } as Record<string, unknown> | null },
}));

vi.mock("hooks/use-access", async (importOriginal) => ({
  ...(await importOriginal<typeof import("hooks/use-access")>()),
  useAccess: () => ({ access: mocks.access.current }),
}));
vi.mock("hooks/app-status", () => ({ useEnv: () => "dev" }));
vi.mock("components/sidebar-user-footer", () => ({ default: () => null }));

const originalFetch = globalThis.fetch;

const stubFetch = (anomaliesBody: unknown) => {
  const mock = vi.fn((url: RequestInfo | URL) => {
    const path = String(url);
    const body = path.includes("/agent-keys/anomalies")
      ? anomaliesBody
      : path.endsWith("/api/v1/endpoint/status/count")
        ? []
        : {};
    return Promise.resolve(
      new Response(JSON.stringify(body), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );
  });
  globalThis.fetch = mock as unknown as typeof fetch;
  return mock;
};

beforeEach(() => {
  resetEndpointStatusStoreForTests();
  mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
});

afterEach(() => {
  cleanup();
  globalThis.fetch = originalFetch;
  resetEndpointStatusStoreForTests();
});

describe("Sidebar Settings anomaly badge", () => {
  it("shows a danger attention pill on Settings when critical agent anomalies exist", async () => {
    stubFetch({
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
    });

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
    stubFetch({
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
    });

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
    const fetchMock = stubFetch({ windowMinutes: 5, hasCritical: true, anomalies: [] });

    render(
      <MemoryRouter>
        <Sidebar />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByText("NimBus")).toBeTruthy());
    expect(
      fetchMock.mock.calls.some(([url]) => String(url).includes("/agent-keys/anomalies")),
    ).toBe(false);
    expect(screen.queryByLabelText(/agent traffic anomal/)).toBeNull();
  });
});
