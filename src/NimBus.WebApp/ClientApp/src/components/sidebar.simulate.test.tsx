import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import Sidebar from "./sidebar";
import { simulationStatus } from "../test-utils/simulation-fixtures";
import { resetEndpointStatusStoreForTests } from "lib/endpoint-status-store";

const mocks = vi.hoisted(() => ({
  access: { current: null as Record<string, unknown> | null },
  simulationResponse: { current: null as unknown },
  simulationCalls: vi.fn(),
}));

vi.mock("hooks/use-access", async (importOriginal) => ({
  ...(await importOriginal<typeof import("hooks/use-access")>()),
  useAccess: () => ({ access: mocks.access.current }),
}));
vi.mock("hooks/app-status", () => ({ useEnv: () => "dev" }));
vi.mock("components/sidebar-user-footer", () => ({ default: () => null }));

const renderSidebar = () =>
  render(
    <MemoryRouter>
      <Sidebar />
    </MemoryRouter>,
  );

beforeEach(() => {
  resetEndpointStatusStoreForTests();
  mocks.simulationCalls.mockReset();
  mocks.simulationResponse.current = simulationStatus({ state: "running" });
  const fetchMock = vi.fn((url: RequestInfo | URL) => {
    const path = String(url);
    if (path.endsWith("/api/v1/admin/simulation")) {
      mocks.simulationCalls();
      return Promise.resolve(
        new Response(JSON.stringify(mocks.simulationResponse.current), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        }),
      );
    }
    return Promise.resolve(
      new Response(JSON.stringify(path.endsWith("/api/v1/endpoint/status/count") ? [] : {}), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );
  });
  vi.stubGlobal("fetch", fetchMock);
  window.fetch = fetchMock as unknown as typeof fetch;
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  resetEndpointStatusStoreForTests();
});

describe("Sidebar Simulate item", () => {
  it("is hidden for a non-owner, who never fetches the simulator status", async () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };
    renderSidebar();

    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByRole("link", { name: /Simulate/ })).toBeNull();
    expect(mocks.simulationCalls).not.toHaveBeenCalled();
  });

  it("is hidden for an owner while simulate mode is disabled", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    mocks.simulationResponse.current = simulationStatus({ enabled: false });
    renderSidebar();

    await waitFor(() => expect(mocks.simulationCalls).toHaveBeenCalled());
    expect(screen.getByRole("link", { name: /Settings/ })).toBeTruthy();
    expect(screen.queryByRole("link", { name: /Simulate/ })).toBeNull();
  });

  it("is hidden for an owner when the environment blocks simulation", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    mocks.simulationResponse.current = simulationStatus({ allowed: false, blockedReason: "production" });
    renderSidebar();

    await waitFor(() => expect(mocks.simulationCalls).toHaveBeenCalled());
    expect(screen.queryByRole("link", { name: /Simulate/ })).toBeNull();
  });

  it("shows the item with a state badge for an owner when enabled and allowed", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    renderSidebar();

    const link = await screen.findByRole("link", { name: /Simulate/ });
    expect(link.getAttribute("href")).toBe("/Simulate");
    expect(link.textContent).toContain("run");
  });
});
