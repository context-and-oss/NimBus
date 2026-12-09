import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import AgentAnomalyBanner from "components/agent-anomaly-banner";
import { AgentAnomaliesProvider } from "hooks/use-agent-anomalies";
import type { AgentApiAnomalyReportData } from "components/admin/agent-keys-model";

const mocks = vi.hoisted(() => ({
  access: { current: { canManageAccessControl: true } as { canManageAccessControl?: boolean } | null },
}));

vi.mock("hooks/use-access", () => ({
  useAccess: () => ({ access: mocks.access.current }),
}));

const originalFetch = globalThis.fetch;

const anomalyReport = (overrides: Partial<AgentApiAnomalyReportData> = {}): AgentApiAnomalyReportData => ({
  windowMinutes: 5,
  hasCritical: true,
  anomalies: [
    {
      id: "abcdefghijkl:agent_id_mismatch",
      keyId: "abcdefghijkl",
      agentId: "enrichment-agent",
      claimedAgentId: "wrong-agent",
      reason: "agent_id_mismatch",
      httpStatus: 403,
      severity: "critical",
      countInWindow: 298,
      ratePerMinute: 59.6,
      firstSeenUtc: "2026-10-11T11:55:00Z",
      lastSeenUtc: "2026-10-11T12:00:00Z",
    },
  ],
  ...overrides,
});

beforeEach(() => {
  mocks.access.current = { canManageAccessControl: true };
});

afterEach(() => {
  cleanup();
  globalThis.fetch = originalFetch;
  vi.useRealTimers();
});

describe("AgentAnomalyBanner", () => {
  it("shows the worst offender, link to Settings -> Agent keys, and dismisses cleanly", async () => {
    const fetchMock = vi.fn().mockResolvedValue(Response.json(anomalyReport()));
    globalThis.fetch = fetchMock as unknown as typeof fetch;
    const user = userEvent.setup();

    render(
      <MemoryRouter>
        <AgentAnomaliesProvider pollMs={0}>
          <AgentAnomalyBanner />
        </AgentAnomaliesProvider>
      </MemoryRouter>,
    );

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("Agent traffic alert:");
    expect(alert.textContent).toContain("enrichment-agent");
    expect(alert.textContent).toContain("403 Agent ID mismatch");
    expect(alert.textContent).toContain("X-Agent-Id: wrong-agent");
    expect(alert.textContent).toContain("~60/min");

    const link = screen.getByRole("link", { name: /Inspect & Revoke/ });
    expect(link.getAttribute("href")).toBe("/Settings/agent-keys");

    await user.click(screen.getByRole("button", { name: "Dismiss agent traffic alert" }));
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("never polls anomalies for a non-Owner", async () => {
    mocks.access.current = { canManageAccessControl: false };
    const fetchMock = vi.fn();
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    render(
      <MemoryRouter>
        <AgentAnomaliesProvider pollMs={0}>
          <AgentAnomalyBanner />
        </AgentAnomaliesProvider>
      </MemoryRouter>,
    );

    await new Promise((r) => setTimeout(r, 20));
    expect(fetchMock).not.toHaveBeenCalled();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("re-opens a dismissed banner when severity escalates on a later poll", async () => {
    const warning = anomalyReport({
      hasCritical: false,
      anomalies: [
        {
          id: "abcdefghijkl:agent_id_mismatch",
          keyId: "abcdefghijkl",
          agentId: "enrichment-agent",
          claimedAgentId: "wrong-agent",
          reason: "agent_id_mismatch",
          httpStatus: 403,
          severity: "warning",
          countInWindow: 5,
          ratePerMinute: 1.0,
          firstSeenUtc: "2026-10-11T11:55:00Z",
          lastSeenUtc: "2026-10-11T12:00:00Z",
        },
      ],
    });
    const critical = anomalyReport();

    let escalated = false;
    const fetchMock = vi.fn(() => Promise.resolve(Response.json(escalated ? critical : warning)));
    globalThis.fetch = fetchMock as unknown as typeof fetch;
    const user = userEvent.setup();

    render(
      <MemoryRouter>
        <AgentAnomaliesProvider pollMs={30}>
          <AgentAnomalyBanner />
        </AgentAnomaliesProvider>
      </MemoryRouter>,
    );

    expect(await screen.findByRole("alert")).toBeTruthy();
    await user.click(screen.getByRole("button", { name: "Dismiss agent traffic alert" }));
    expect(screen.queryByRole("alert")).toBeNull();

    // Flip server response to escalated critical anomaly -> next poll reopens the banner.
    escalated = true;
    await waitFor(() => expect(screen.getByRole("alert").textContent).toContain("298"));
  });
});
