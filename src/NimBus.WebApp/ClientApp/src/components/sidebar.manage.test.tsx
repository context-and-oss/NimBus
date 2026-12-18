import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import * as api from "api-client";
import Sidebar from "./sidebar";
import { simulationStatus } from "../test-utils/simulation-fixtures";
import { resetEndpointStatusStoreForTests } from "lib/endpoint-status-store";

const mocks = vi.hoisted(() => ({
  access: { current: null as Record<string, unknown> | null },
  simulationCalls: vi.fn(),
}));

vi.mock("hooks/use-access", async (importOriginal) => ({
  ...(await importOriginal<typeof import("hooks/use-access")>()),
  useAccess: () => ({ access: mocks.access.current }),
}));
vi.mock("hooks/app-status", () => ({ useEnv: () => "dev" }));
vi.mock("components/sidebar-user-footer", () => ({ default: () => null }));

const renderSidebar = (path = "/Endpoints") =>
  render(
    <MemoryRouter initialEntries={[path]}>
      <Sidebar />
    </MemoryRouter>,
  );

const MANAGE_PAGES = {
  Operations: "/Operations",
  Topology: "/Topology",
  Settings: "/Settings",
};

beforeEach(() => {
  resetEndpointStatusStoreForTests();
  mocks.simulationCalls.mockReset();
  const fetchMock = vi.fn((url: RequestInfo | URL) => {
    const path = String(url);
    if (path.endsWith("/api/v1/admin/simulation")) {
      mocks.simulationCalls();
      return Promise.resolve(
        new Response(JSON.stringify(simulationStatus({ enabled: false })), {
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

// The Admin page is split into three site-Owner pages.
describe("Sidebar Manage pages", () => {
  it("shows Operations, Topology and Settings to a site Owner, and no Admin item", async () => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    renderSidebar();

    await waitFor(() => expect(mocks.simulationCalls).toHaveBeenCalled());
    for (const [name, href] of Object.entries(MANAGE_PAGES)) {
      expect(screen.getByRole("link", { name }).getAttribute("href")).toBe(href);
    }
    expect(screen.queryByRole("link", { name: /Admin/ })).toBeNull();
  });

  it("hides them from an endpoint Owner, who keeps Access Control", async () => {
    mocks.access.current = {
      canManageAccessControl: false,
      endpointRoles: [{ endpointId: "crm", role: api.EndpointRoleInfoRole.Owner }],
    };
    renderSidebar();

    expect(await screen.findByRole("link", { name: "Access Control" })).toBeTruthy();
    for (const name of Object.keys(MANAGE_PAGES)) {
      expect(screen.queryByRole("link", { name })).toBeNull();
    }
  });

  it.each([
    ["/Topology/drift", "Topology"],
    ["/Settings/mcp", "Settings"],
  ])("keeps the page highlighted on %s", async (path, name) => {
    mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
    renderSidebar(path);

    const link = await screen.findByRole("link", { name });
    expect(link.getAttribute("aria-current")).toBe("page");
  });
});
