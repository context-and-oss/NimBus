import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import Sidebar from "./sidebar";
import { resetCostStatusCacheForTests } from "hooks/use-cost-status";

const mocks = vi.hoisted(() => ({
  access: { current: null as Record<string, unknown> | null },
  getAdminCostStatus: vi.fn(),
  getAdminSimulation: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    getAdminCostStatus = mocks.getAdminCostStatus;
    getAdminSimulation = mocks.getAdminSimulation;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});
vi.mock("hooks/use-access", () => ({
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
  mocks.getAdminSimulation
    .mockReset()
    .mockResolvedValue({ allowed: false, enabled: false });
  mocks.getAdminCostStatus
    .mockReset()
    .mockResolvedValue({
      enabled: true,
      configured: true,
      cacheTtlHours: 6,
      resourceGroupName: "rg-nimbus-prod",
    });
});

afterEach(() => {
  cleanup();
  resetCostStatusCacheForTests();
});

describe("Sidebar Cost item", () => {
  it("is hidden for a non-owner, who never calls /api/v1/admin/cost/status", async () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };
    renderSidebar();

    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByRole("link", { name: /^Cost$/ })).toBeNull();
    expect(mocks.getAdminCostStatus).not.toHaveBeenCalled();
  });

  it("is hidden for a Site Owner when Azure cost visibility is disabled", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    mocks.getAdminCostStatus.mockResolvedValue({
      enabled: false,
      configured: false,
      cacheTtlHours: 6,
    });
    renderSidebar();

    await waitFor(() => expect(mocks.getAdminCostStatus).toHaveBeenCalledTimes(1));
    expect(screen.getByRole("link", { name: /Settings/ })).toBeTruthy();
    expect(screen.queryByRole("link", { name: /^Cost$/ })).toBeNull();
  });

  it("shows the Cost item under Manage for a Site Owner when enabled", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    renderSidebar();

    const link = await screen.findByRole("link", { name: /^Cost$/ });
    expect(link.getAttribute("href")).toBe("/Cost");
    expect(mocks.getAdminCostStatus).toHaveBeenCalledTimes(1);
  });
});
