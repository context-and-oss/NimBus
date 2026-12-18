import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import Sidebar from "./sidebar";
import { resetCostStatusCacheForTests } from "hooks/use-cost-status";
import { resetEndpointStatusStoreForTests } from "lib/endpoint-status-store";

const mocks = vi.hoisted(() => ({
  access: { current: null as Record<string, unknown> | null },
  costStatusResponse: { current: null as unknown },
  costStatusCalls: vi.fn(),
}));

vi.mock("hooks/use-access", async (importOriginal) => ({
  ...(await importOriginal<typeof import("hooks/use-access")>()),
  useAccess: () => ({ access: mocks.access.current }),
}));
vi.mock("hooks/app-status", () => ({ useEnv: () => "prod" }));
vi.mock("components/sidebar-user-footer", () => ({ default: () => null }));

const renderSidebar = () =>
  render(
    <MemoryRouter>
      <Sidebar />
    </MemoryRouter>,
  );

beforeEach(() => {
  resetCostStatusCacheForTests();
  resetEndpointStatusStoreForTests();
  mocks.costStatusCalls.mockReset();
  mocks.costStatusResponse.current = {
    enabled: true,
    configured: true,
    cacheTtlHours: 6,
    resourceGroupName: "rg-nimbus-prod",
  };
  const fetchMock = vi.fn((url: RequestInfo | URL) => {
    const path = String(url);
    if (path.endsWith("/api/v1/admin/cost/status")) {
      mocks.costStatusCalls();
      return Promise.resolve(
        new Response(JSON.stringify(mocks.costStatusResponse.current), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        }),
      );
    }
    if (path.endsWith("/api/v1/admin/simulation")) {
      return Promise.resolve(
        new Response(JSON.stringify({ allowed: false, enabled: false }), {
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
  resetCostStatusCacheForTests();
  resetEndpointStatusStoreForTests();
});

describe("Sidebar Cost item", () => {
  it("is hidden for a non-owner, who never calls /api/v1/admin/cost/status", async () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };
    renderSidebar();

    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByRole("link", { name: /^Cost$/ })).toBeNull();
    expect(mocks.costStatusCalls).not.toHaveBeenCalled();
  });

  it("is hidden for a Site Owner when Azure cost visibility is disabled", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    mocks.costStatusResponse.current = {
      enabled: false,
      configured: false,
      cacheTtlHours: 6,
    };
    renderSidebar();

    await waitFor(() => expect(mocks.costStatusCalls).toHaveBeenCalledTimes(1));
    expect(screen.getByRole("link", { name: /Settings/ })).toBeTruthy();
    expect(screen.queryByRole("link", { name: /^Cost$/ })).toBeNull();
  });

  it("shows the Cost item under Manage for a Site Owner when enabled", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    renderSidebar();

    const link = await screen.findByRole("link", { name: /^Cost$/ });
    expect(link.getAttribute("href")).toBe("/Cost");
    expect(mocks.costStatusCalls).toHaveBeenCalledTimes(1);
  });
});
