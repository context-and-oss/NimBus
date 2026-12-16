import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";

// The Approvals item carries the approval requests waiting on the endpoints this person may act
// on, from /api/v1/approvals. Every other request is answered `{}`.
const stubFetch = (approvals: { status: number; body: unknown }) => {
  const mock = vi.fn((url: RequestInfo | URL) => {
    const isApprovals = String(url).includes("/api/v1/approvals");
    return Promise.resolve(
      new Response(JSON.stringify(isApprovals ? approvals.body : {}), {
        status: isApprovals ? approvals.status : 200,
        headers: { "Content-Type": "application/json" },
      }),
    );
  });
  vi.stubGlobal("fetch", mock);
  window.fetch = mock as unknown as typeof fetch;
  return mock;
};

const renderSidebar = async () => {
  const { default: Sidebar } = await import("components/sidebar");
  render(
    <MemoryRouter>
      <Sidebar />
    </MemoryRouter>,
  );
};

describe("Sidebar Approvals badge", () => {
  beforeEach(() => {
    vi.resetModules();
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("shows how many requests wait, on a link to the inbox", async () => {
    const fetchMock = stubFetch({ status: 200, body: { items: [], pending: 3, mcpEnabled: true } });

    await renderSidebar();

    await waitFor(() => expect(screen.getByLabelText("3 approval requests waiting")).toBeTruthy());
    expect(screen.getByRole("link", { name: /Approvals/ }).getAttribute("href")).toBe("/Approvals");
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/api/v1/approvals?state=pending"))).toBe(true);
  });

  it("says one request, not one requests", async () => {
    stubFetch({ status: 200, body: { items: [], pending: 1, mcpEnabled: true } });

    await renderSidebar();

    await waitFor(() => expect(screen.getByLabelText("1 approval request waiting")).toBeTruthy());
  });

  it("shows the item with no badge when nothing waits", async () => {
    for (const answer of [{ status: 200, body: { items: [], pending: 0, mcpEnabled: true } }]) {
      const fetchMock = stubFetch(answer);
      await renderSidebar();

      await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/api/v1/approvals"))).toBe(true));
      expect(screen.getByRole("link", { name: /Approvals/ })).toBeTruthy();
      expect(screen.queryByLabelText(/approval requests? waiting/)).toBeNull();
      cleanup();
      vi.resetModules();
    }
  });
});

// Approval requests come only from agents over the operator MCP endpoint, so the inbox is shown
// only while MCP is on: the deployment serves /mcp and the site Owner's MCP access is enabled.
describe("Sidebar Approvals item without MCP", () => {
  beforeEach(() => {
    vi.resetModules();
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("hides Approvals when MCP access is off, when the deployment stores no requests, or when the list can't be read", async () => {
    for (const answer of [
      { status: 200, body: { items: [], pending: 2, mcpEnabled: false } },
      { status: 200, body: { items: [], pending: 0 } },
      { status: 501, body: { detail: "This deployment does not take approval requests." } },
      { status: 500, body: {} },
    ]) {
      const fetchMock = stubFetch(answer);
      await renderSidebar();

      await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/api/v1/approvals"))).toBe(true));
      // Other items still render.
      await waitFor(() => expect(screen.getByRole("link", { name: /Failed/ })).toBeTruthy());
      expect(screen.queryByRole("link", { name: /Approvals/ })).toBeNull();
      cleanup();
      vi.resetModules();
    }
  });
});
