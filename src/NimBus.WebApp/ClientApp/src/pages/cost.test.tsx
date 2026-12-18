import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import moment from "moment";
import * as api from "api-client";
import Cost from "./cost";
import { resetCostStatusCacheForTests } from "hooks/use-cost-status";

const mocks = vi.hoisted(() => ({
  access: { current: null as Record<string, unknown> | null },
  getAdminCostStatus: vi.fn(),
  getAdminCostSummary: vi.fn(),
  postAdminCostRefresh: vi.fn(),
  putAdminCostFilter: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    getAdminCostStatus = mocks.getAdminCostStatus;
    getAdminCostSummary = mocks.getAdminCostSummary;
    postAdminCostRefresh = mocks.postAdminCostRefresh;
    putAdminCostFilter = mocks.putAdminCostFilter;
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});
vi.mock("hooks/use-access", () => ({
  useAccess: () => ({ access: mocks.access.current }),
}));

// ResponsiveContainer in JSDOM has 0x0 size unless stubbed.
vi.mock("recharts", async () => {
  const actual: typeof import("recharts") = await vi.importActual("recharts");
  return {
    ...actual,
    ResponsiveContainer: ({ children }: { children: React.ReactNode }) => (
      <div style={{ width: 800, height: 240 }}>{children}</div>
    ),
  };
});

function sampleSummary(
  overrides: Partial<api.IAzureCostSummary> = {},
): api.AzureCostSummary {
  return new api.AzureCostSummary({
    status: "ok",
    hasData: true,
    truncated: false,
    currency: "USD",
    costType: "ActualCost",
    scope: new api.AzureCostScope({
      subscriptionId: "11111111-2222-3333-4444-555555555555",
      resourceGroupName: "rg-nimbus-prod",
    }),
    fetchedAtUtc: moment.utc().subtract(1, "hour"),
    expiresAtUtc: moment.utc().add(5, "hours"),
    nextRefreshAllowedAtUtc: moment.utc().subtract(5, "minutes"),
    stale: false,
    monthToDate: 144.75,
    forecastMonthEnd: 408.2,
    last30DaysTotal: 396.2,
    settledWindowDays: 28,
    handledMessagesSettledWindow: 12_480_000,
    costPerMillionMessages: 29.18,
    dailySeries: [
      new api.AzureCostDailyPoint({
        date: "2026-12-10",
        total: 12.84,
        byCategory: { service_bus: 6.4, database: 6.44 },
      }),
    ],
    byService: [
      new api.AzureCostServiceItem({
        serviceName: "Service Bus",
        category: "service_bus",
        monthToDate: 46.2,
        last30Days: 126.4,
      }),
    ],
    byResource: [
      new api.AzureCostResourceItem({
        resourceId:
          "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.ServiceBus/namespaces/sb-nimbus-prod",
        resourceName: "sb-nimbus-prod",
        resourceType: "Microsoft.ServiceBus/namespaces",
        serviceName: "Service Bus",
        category: "service_bus",
        monthToDate: 46.2,
        last30Days: 126.4,
        excluded: false,
      }),
      new api.AzureCostResourceItem({
        resourceId:
          "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.Synapse/workspaces/syn-analytics",
        resourceName: "syn-analytics",
        resourceType: "Microsoft.Synapse/workspaces",
        serviceName: "Azure Synapse Analytics",
        category: "other",
        monthToDate: 98.55,
        last30Days: 269.8,
        excluded: false,
      }),
    ],
    excludedResourceIds: [],
    ...overrides,
  });
}

const renderCost = () =>
  render(
    <MemoryRouter>
      <Cost />
    </MemoryRouter>,
  );

beforeEach(() => {
  resetCostStatusCacheForTests();
  mocks.access.current = { canManageAccessControl: true, endpointRoles: [] };
  mocks.getAdminCostStatus.mockReset().mockResolvedValue({
    enabled: true,
    configured: true,
    cacheTtlHours: 6,
    resourceGroupName: "rg-nimbus-prod",
  });
  mocks.getAdminCostSummary.mockReset().mockResolvedValue(sampleSummary());
  mocks.postAdminCostRefresh.mockReset().mockResolvedValue(sampleSummary());
  mocks.putAdminCostFilter.mockReset().mockResolvedValue(sampleSummary());
  const fetchMock = vi.fn(async (url: RequestInfo | URL) => {
    if (String(url).endsWith("/api/v1/admin/cost/status")) {
      const payload = await mocks.getAdminCostStatus();
      return new Response(JSON.stringify(payload), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      });
    }
    return new Response(JSON.stringify({}), {
      status: 200,
      headers: { "Content-Type": "application/json" },
    });
  });
  vi.stubGlobal("fetch", fetchMock);
  window.fetch = fetchMock as unknown as typeof fetch;
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  resetCostStatusCacheForTests();
});

describe("Cost page", () => {
  it("renders NotFoundPage for non-owners without calling any cost API", () => {
    mocks.access.current = { canManageAccessControl: false, endpointRoles: [] };
    renderCost();

    expect(
      screen.getByText("The page you are looking for does not exist."),
    ).toBeTruthy();
    expect(mocks.getAdminCostStatus).not.toHaveBeenCalled();
    expect(mocks.getAdminCostSummary).not.toHaveBeenCalled();
  });

  it("renders NotFoundPage for Site Owners when cost visibility is disabled", async () => {
    mocks.getAdminCostStatus.mockResolvedValue({
      enabled: false,
      configured: false,
      cacheTtlHours: 6,
    });
    renderCost();

    expect(
      await screen.findByText("The page you are looking for does not exist."),
    ).toBeTruthy();
    expect(mocks.getAdminCostSummary).not.toHaveBeenCalled();
  });

  it("renders KPIs, service/resource breakdown toggle, and handles 409 cooldown on refresh", async () => {
    renderCost();

    expect(await screen.findByText("rg-nimbus-prod")).toBeTruthy();
    expect(screen.getByRole("cell", { name: "Service Bus" })).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "By resource" }));
    expect(screen.getByText("sb-nimbus-prod")).toBeTruthy();
    expect(screen.getByText("Microsoft.ServiceBus/namespaces")).toBeTruthy();

    const retryAt = moment.utc().add(14, "minutes");
    mocks.postAdminCostRefresh.mockRejectedValueOnce(
      new api.SwaggerException(
        "Conflict",
        409,
        JSON.stringify({ nextRefreshAllowedAtUtc: retryAt.toISOString() }),
        {},
        { nextRefreshAllowedAtUtc: retryAt },
      ),
    );

    const refreshBtn = screen.getByRole("button", { name: "Refresh" });
    fireEvent.click(refreshBtn);

    await waitFor(() => {
      const cooldownBtn = screen.getByRole("button", {
        name: /Refresh in \d+m/,
      });
      expect(cooldownBtn.hasAttribute("disabled")).toBe(true);
    });
  });

  it("renders stale and truncated warning banners and low-volume unit-cost suppression", async () => {
    mocks.getAdminCostSummary.mockResolvedValue(
      sampleSummary({
        stale: true,
        staleReason: "throttled",
        truncated: true,
        costPerMillionMessages: undefined,
        handledMessagesSettledWindow: 12_000,
        unitCostUnavailableReason: "below_volume_floor",
      }),
    );
    renderCost();

    expect(
      await screen.findByText(/Showing cached snapshot \(stale\):/),
    ).toBeTruthy();
    expect(screen.getByText(/Partial results:/)).toBeTruthy();
    expect(screen.getByText(/hidden below 50k/)).toBeTruthy();
  });

  it("renders RBAC guidance on forbidden status", async () => {
    mocks.getAdminCostSummary.mockResolvedValue(
      sampleSummary({
        status: "forbidden",
        hasData: false,
        message: "WebApp identity lacks Cost Management Reader.",
      }),
    );
    renderCost();

    expect(
      await screen.findByText("WebApp identity cannot read Azure costs"),
    ).toBeTruthy();
    expect(screen.getByText(/--cost-visibility on/)).toBeTruthy();
  });

  it("renders billing policy guidance on cost_disabled status", async () => {
    mocks.getAdminCostSummary.mockResolvedValue(
      sampleSummary({
        status: "cost_disabled",
        hasData: false,
        message: "Cost data is not exposed for this subscription offer.",
      }),
    );
    renderCost();

    expect(
      await screen.findByText(
        "Cost data is not exposed for this subscription",
      ),
    ).toBeTruthy();
  });

  it("opens the Filter resources side panel, toggles a service, saves, and shows filtered forecast note", async () => {
    const synapseId =
      "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.Synapse/workspaces/syn-analytics";

    const filteredSummary = sampleSummary({
      monthToDate: 46.2,
      forecastMonthEnd: undefined,
      last30DaysTotal: 126.4,
      excludedResourceIds: [synapseId],
      byResource: [
        new api.AzureCostResourceItem({
          resourceId:
            "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.ServiceBus/namespaces/sb-nimbus-prod",
          resourceName: "sb-nimbus-prod",
          resourceType: "Microsoft.ServiceBus/namespaces",
          serviceName: "Service Bus",
          category: "service_bus",
          monthToDate: 46.2,
          last30Days: 126.4,
          excluded: false,
        }),
        new api.AzureCostResourceItem({
          resourceId: synapseId,
          resourceName: "syn-analytics",
          resourceType: "Microsoft.Synapse/workspaces",
          serviceName: "Azure Synapse Analytics",
          category: "other",
          monthToDate: 98.55,
          last30Days: 269.8,
          excluded: true,
        }),
      ],
    });
    mocks.putAdminCostFilter.mockResolvedValueOnce(filteredSummary);

    renderCost();
    expect(await screen.findByText("rg-nimbus-prod")).toBeDefined();

    fireEvent.click(screen.getByRole("button", { name: /Filter resources/ }));
    expect(screen.getByRole("dialog", { name: "Filter Azure resources" })).toBeDefined();

    // Quick-toggle the Azure Synapse Analytics service chip to exclude Synapse.
    fireEvent.click(
      screen.getByRole("button", { name: /Azure Synapse Analytics/ }),
    );
    fireEvent.click(screen.getByRole("button", { name: "Save filter" }));

    await waitFor(() => {
      expect(mocks.putAdminCostFilter).toHaveBeenCalledTimes(1);
    });
    const arg = mocks.putAdminCostFilter.mock.calls[0][0] as api.AzureCostFilterUpdate;
    expect(arg.excludedResourceIds).toEqual([synapseId]);

    expect(await screen.findByText(/Resource filter active:/)).toBeDefined();
    expect(screen.getByText("Unavailable when filtered")).toBeDefined();
    expect(screen.getByText("Filtered · 1 of 2 resources")).toBeDefined();

    // "Show all resources" clears exclusions.
    mocks.putAdminCostFilter.mockResolvedValueOnce(sampleSummary());
    fireEvent.click(screen.getByRole("button", { name: "Show all resources" }));
    await waitFor(() => {
      expect(mocks.putAdminCostFilter).toHaveBeenCalledTimes(2);
    });
    const clearArg = mocks.putAdminCostFilter.mock.calls[1][0] as api.AzureCostFilterUpdate;
    expect(clearArg.excludedResourceIds).toEqual([]);
  });

  it("toggles resource exclusion inline from the By resource table", async () => {
    const synapseId =
      "/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-nimbus-prod/providers/Microsoft.Synapse/workspaces/syn-analytics";
    mocks.putAdminCostFilter.mockResolvedValueOnce(
      sampleSummary({
        excludedResourceIds: [synapseId],
        forecastMonthEnd: undefined,
      }),
    );

    renderCost();
    expect(await screen.findByText("rg-nimbus-prod")).toBeDefined();

    fireEvent.click(screen.getByRole("button", { name: "By resource" }));
    const checkbox = screen.getByRole("checkbox", {
      name: "Exclude syn-analytics",
    });
    fireEvent.click(checkbox);

    await waitFor(() => {
      expect(mocks.putAdminCostFilter).toHaveBeenCalledTimes(1);
    });
    const arg = mocks.putAdminCostFilter.mock.calls[0][0] as api.AzureCostFilterUpdate;
    expect(arg.excludedResourceIds).toEqual([synapseId]);
  });
});
