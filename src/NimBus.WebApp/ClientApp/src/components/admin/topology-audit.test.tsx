import { afterEach, describe, expect, it, vi } from "vitest";
import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes, useNavigate, useSearchParams } from "react-router-dom";
import { ToastProvider } from "components/ui/toast";
import TopologyAudit from "./topology-audit";

const { configMock, auditMock, removeDeprecatedMock } = vi.hoisted(() => ({
  configMock: vi.fn(),
  auditMock: vi.fn(),
  removeDeprecatedMock: vi.fn(),
}));

vi.mock("api-client", async () => {
  const actual =
    await vi.importActual<typeof import("api-client")>("api-client");
  class Client {
    getAdminPlatformConfig = configMock;
    getAdminTopology = auditMock;
    postAdminTopologyRemoveDeprecated = removeDeprecatedMock;
  }
  return { ...actual, Client, CookieAuth: () => ({}) };
});

afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});

const inSync = (topic: string) => ({
  topicName: topic,
  hasDeprecated: false,
  subscriptions: [
    { name: topic, isDeprecated: false, rules: [{ name: "to-" + topic }] },
  ],
});

describe("TopologyAudit", () => {
  it("audits every endpoint at once and opens one endpoint's detail", async () => {
    configMock.mockResolvedValue({
      endpoints: [
        { name: "CrmEndpoint" },
        { name: "ErpEndpoint" },
        { name: "BrokenEndpoint" },
      ],
    });
    auditMock.mockImplementation(async (endpoint: string) => {
      if (endpoint === "BrokenEndpoint") throw new Error("Topic not found");
      if (endpoint === "CrmEndpoint") return inSync("crmendpoint");
      return {
        topicName: "erpendpoint",
        hasDeprecated: true,
        subscriptions: [
          {
            name: "oldsub",
            isDeprecated: true,
            rules: [{ name: "oldrule", isDeprecated: true }],
          },
          {
            name: "erpendpoint",
            isDeprecated: false,
            rules: [
              { name: "staleevent", isDeprecated: true },
              { name: "to-erpendpoint" },
            ],
          },
        ],
      };
    });
    render(<TopologyAudit />);

    await userEvent.click(
      await screen.findByRole("button", { name: "Audit all endpoints" }),
    );

    const summary = await screen.findByRole("table", {
      name: "Catalog drift by endpoint",
    });
    expect(auditMock).toHaveBeenCalledTimes(3);
    const rows = within(summary).getAllByRole("row").slice(1);
    // Endpoints needing attention come first.
    expect(
      rows.map((r) => within(r).getAllByRole("cell")[0].textContent),
    ).toEqual(["ErpEndpoint", "BrokenEndpoint", "CrmEndpoint"]);
    expect(within(rows[0]).getByText("2 deprecated")).toBeTruthy();
    expect(within(rows[1]).getByText("Topic not found")).toBeTruthy();
    expect(within(rows[2]).getByText("In sync")).toBeTruthy();
    expect(
      screen.getByText(
        "1 of 3 endpoints drift from the catalog; 1 could not be audited.",
      ),
    ).toBeTruthy();

    await userEvent.click(
      within(rows[0]).getByRole("button", { name: "ErpEndpoint" }),
    );
    expect(await screen.findByRole("heading", { name: "erpendpoint" })).toBeTruthy();
    expect(
      screen.getByRole("button", { name: "Remove Deprecated" }),
    ).toBeTruthy();
    // The detail reuses the result already fetched.
    expect(auditMock).toHaveBeenCalledTimes(3);
  });

  it("says when every endpoint matches the catalog", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    auditMock.mockImplementation(async (endpoint: string) =>
      inSync(endpoint.toLowerCase()),
    );
    render(<TopologyAudit />);

    await userEvent.click(
      await screen.findByRole("button", { name: "Audit all endpoints" }),
    );

    expect(
      await screen.findByText("All 2 audited endpoints match the catalog."),
    ).toBeTruthy();
    expect(screen.getAllByText("In sync")).toHaveLength(2);
  });
});

// The Topology page lists the topics beside this view and chooses the endpoint.
describe("TopologyAudit with the endpoint chosen by the page", () => {
  it("audits the given endpoint at once, without the picker", async () => {
    configMock.mockResolvedValue({ endpoints: [{ name: "CrmEndpoint" }] });
    auditMock.mockResolvedValue(inSync("crmendpoint"));

    render(<TopologyAudit endpoint="CrmEndpoint" />);

    expect(await screen.findByRole("heading", { name: "crmendpoint" })).toBeTruthy();
    expect(auditMock).toHaveBeenCalledWith("CrmEndpoint");
    expect(screen.queryByRole("button", { name: "Audit Topology" })).toBeNull();
    expect(screen.getByRole("button", { name: "Audit again" })).toBeTruthy();
  });

  it("shows only the newest endpoint's audit when the page switches quickly", async () => {
    configMock.mockResolvedValue({ endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }] });
    let resolveCrm: (value: unknown) => void = () => {};
    auditMock.mockImplementation((endpoint: string) =>
      endpoint === "CrmEndpoint"
        ? new Promise((resolve) => {
            resolveCrm = resolve;
          })
        : Promise.resolve(inSync("erpendpoint")),
    );

    const { rerender } = render(<TopologyAudit endpoint="CrmEndpoint" />);
    rerender(<TopologyAudit endpoint="ErpEndpoint" />);
    expect(await screen.findByRole("heading", { name: "erpendpoint" })).toBeTruthy();
    resolveCrm(inSync("crmendpoint"));

    await new Promise((r) => setTimeout(r, 0));
    expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
  });

  it("says a topic outside the catalog has nothing to compare", async () => {
    configMock.mockResolvedValue({ endpoints: [{ name: "CrmEndpoint" }] });
    auditMock.mockRejectedValue(new Error("Topic not found"));

    render(<TopologyAudit endpoint="legacy-bridge" />);

    expect(await screen.findByText(/isn.t an endpoint in the catalog/)).toBeTruthy();
    expect(screen.queryByText("Topic not found")).toBeNull();
  });

  it("asks the page to open an endpoint from the all-endpoints summary", async () => {
    configMock.mockResolvedValue({ endpoints: [{ name: "CrmEndpoint" }] });
    auditMock.mockResolvedValue(inSync("crmendpoint"));
    const onEndpointChange = vi.fn();

    render(<TopologyAudit endpoint={null} onEndpointChange={onEndpointChange} />);
    await userEvent.click(await screen.findByRole("button", { name: "Audit all endpoints" }));
    const summary = await screen.findByRole("table", { name: "Catalog drift by endpoint" });
    await userEvent.click(within(summary).getByRole("button", { name: "CrmEndpoint" }));

    expect(onEndpointChange).toHaveBeenCalledWith("CrmEndpoint");
    expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
  });
});

describe("TopologyAudit in the workspace", () => {
  it("lists the audited endpoint as the table's one selected row and reports the drift count", async () => {
    configMock.mockResolvedValue({ endpoints: [{ name: "CrmEndpoint" }] });
    auditMock.mockResolvedValue(inSync("crmendpoint"));
    const onDriftCount = vi.fn();

    render(<TopologyAudit endpoint="CrmEndpoint" onDriftCount={onDriftCount} />);

    const summary = await screen.findByRole("table", { name: "Catalog drift by endpoint" });
    expect(within(summary).getByRole("button", { name: "CrmEndpoint" }).getAttribute("aria-pressed")).toBe("true");
    const inspector = screen.getByRole("complementary", { name: "Inspector" });
    expect(within(inspector).getByText(/match the declared catalog/)).toBeTruthy();
    // One endpoint's audit says nothing about the others.
    expect(onDriftCount).toHaveBeenLastCalledWith(undefined);
  });

  it("reports how many endpoints drift once all are audited", async () => {
    configMock.mockResolvedValue({ endpoints: [{ name: "CrmEndpoint" }] });
    auditMock.mockResolvedValue(inSync("crmendpoint"));
    const onDriftCount = vi.fn();

    render(<TopologyAudit endpoint={null} onDriftCount={onDriftCount} />);
    expect(screen.getByText("Audit the endpoints, then select one to see its subscriptions and rules.")).toBeTruthy();
    await userEvent.click(await screen.findByRole("button", { name: "Audit all endpoints" }));

    await screen.findByRole("table", { name: "Catalog drift by endpoint" });
    expect(onDriftCount).toHaveBeenLastCalledWith(0);
  });
});

describe("TopologyAudit topic-switch safety", () => {
  const drifting = (topic: string) => ({
    topicName: topic,
    hasDeprecated: true,
    subscriptions: [
      {
        name: `${topic}-old-sub`,
        isDeprecated: true,
        rules: [{ name: "old-rule", isDeprecated: true }],
      },
    ],
  });

  it("dismisses an open Remove Deprecated dialog and clears typed confirmation when switching endpoints", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    auditMock.mockImplementation(async (endpoint: string) =>
      drifting(endpoint.toLowerCase()),
    );

    const { rerender } = render(<TopologyAudit endpoint="CrmEndpoint" />);
    fireEvent.click(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    );
    const dialog = await screen.findByRole("dialog", {
      name: "Remove Deprecated Topology",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("CrmEndpoint"), {
      target: { value: "CrmEndpoint" },
    });

    // Switch to ErpEndpoint while the confirmation dialog is open.
    rerender(<TopologyAudit endpoint="ErpEndpoint" />);

    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(removeDeprecatedMock).not.toHaveBeenCalled();

    // Opening Remove Deprecated on ErpEndpoint starts with an empty confirmation input.
    fireEvent.click(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    );
    const dialogB = await screen.findByRole("dialog", {
      name: "Remove Deprecated Topology",
    });
    expect(
      (within(dialogB).getByPlaceholderText("ErpEndpoint") as HTMLInputElement)
        .value,
    ).toBe("");
  });

  it("does not overwrite endpoint B's audit when endpoint A's cleanup finishes late, toasts A (including partial failure), and leaves the summary unchanged", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    auditMock.mockImplementation(async (endpoint: string) =>
      endpoint === "CrmEndpoint"
        ? drifting("crmendpoint")
        : inSync("erpendpoint"),
    );

    let resolveCleanup!: (value: unknown) => void;
    removeDeprecatedMock.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveCleanup = resolve;
        }),
    );

    render(
      <ToastProvider>
        <TopologyAudit />
      </ToastProvider>,
    );
    await userEvent.click(
      await screen.findByRole("button", { name: "Audit all endpoints" }),
    );
    const summary = await screen.findByRole("table", {
      name: "Catalog drift by endpoint",
    });
    await userEvent.click(
      within(summary).getByRole("button", { name: "CrmEndpoint" }),
    );
    fireEvent.click(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    );
    const dialog = await screen.findByRole("dialog", {
      name: "Remove Deprecated Topology",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("CrmEndpoint"), {
      target: { value: "CrmEndpoint" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: /Permanently/ }),
    );
    await waitFor(() => expect(resolveCleanup).toBeDefined());

    // Switch to ErpEndpoint while CrmEndpoint's cleanup is still in flight.
    await userEvent.click(
      within(summary).getByRole("button", { name: "ErpEndpoint" }),
    );
    expect(
      await screen.findByRole("heading", { name: "erpendpoint" }),
    ).toBeDefined();
    const auditCallsBeforeFinish = auditMock.mock.calls.length;

    // CrmEndpoint's cleanup finishes with a partial failure while ErpEndpoint is shown.
    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["crmendpoint-old-sub"],
        deletedRules: [],
        errors: ["Could not delete old-rule"],
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    // ErpEndpoint's inspector stays untouched, no refresh audit ran for CrmEndpoint,
    // a toast names CrmEndpoint and the error count, and the summary row and total stay unchanged.
    expect(screen.getByRole("heading", { name: "erpendpoint" })).toBeDefined();
    expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
    expect(
      screen.queryByRole("button", { name: "Remove Deprecated" }),
    ).toBeNull();
    expect(auditMock.mock.calls.length).toBe(auditCallsBeforeFinish);
    expect(
      await screen.findByText(
        "Removed 1 deprecated item(s) with 1 error(s).",
      ),
    ).toBeDefined();
    expect(
      screen.getByText("1 of 2 endpoints drift from the catalog."),
    ).toBeDefined();
    const crmRow = within(summary)
      .getByRole("button", { name: "CrmEndpoint" })
      .closest("tr")!;
    expect(within(crmRow).getByText("1 deprecated")).toBeDefined();
  });

  it("toasts endpoint A's cleanup error without showing it on endpoint B", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    auditMock.mockImplementation(async (endpoint: string) =>
      endpoint === "CrmEndpoint"
        ? drifting("crmendpoint")
        : inSync("erpendpoint"),
    );

    let rejectCleanup!: (err: Error) => void;
    removeDeprecatedMock.mockImplementationOnce(
      () =>
        new Promise((_, reject) => {
          rejectCleanup = reject;
        }),
    );

    const { rerender } = render(
      <ToastProvider>
        <TopologyAudit endpoint="CrmEndpoint" />
      </ToastProvider>,
    );
    fireEvent.click(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    );
    const dialog = await screen.findByRole("dialog", {
      name: "Remove Deprecated Topology",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("CrmEndpoint"), {
      target: { value: "CrmEndpoint" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: /Permanently/ }),
    );
    await waitFor(() => expect(rejectCleanup).toBeDefined());

    rerender(
      <ToastProvider>
        <TopologyAudit endpoint="ErpEndpoint" />
      </ToastProvider>,
    );
    expect(
      await screen.findByRole("heading", { name: "erpendpoint" }),
    ).toBeDefined();

    await act(async () => {
      rejectCleanup(new Error("Service Bus timeout"));
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByRole("heading", { name: "erpendpoint" })).toBeDefined();
    expect(await screen.findByText("CrmEndpoint")).toBeDefined();
    expect(screen.getByText("Service Bus timeout")).toBeDefined();
  });

  it("keeps master's in-inspector result and refresh across A -> B -> A (including case changes)", async () => {
    // Catalog still loading, so both Orders and orders stay open.
    configMock.mockImplementation(() => new Promise(() => {}));
    auditMock.mockImplementation(async (endpoint: string) =>
      endpoint.toLowerCase() === "orders"
        ? drifting("orders")
        : inSync("erpendpoint"),
    );

    let resolveCleanup!: (value: unknown) => void;
    removeDeprecatedMock.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveCleanup = resolve;
        }),
    );

    const { rerender } = render(<TopologyAudit endpoint="Orders" />);
    fireEvent.click(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    );
    const dialog = await screen.findByRole("dialog", {
      name: "Remove Deprecated Topology",
    });
    fireEvent.change(within(dialog).getByPlaceholderText("Orders"), {
      target: { value: "Orders" },
    });
    fireEvent.click(
      within(dialog).getByRole("button", { name: /Permanently/ }),
    );
    await waitFor(() => expect(resolveCleanup).toBeDefined());

    // Switch A -> B -> A (different casing) while cleanup is running.
    rerender(<TopologyAudit endpoint="ErpEndpoint" />);
    expect(
      await screen.findByRole("heading", { name: "erpendpoint" }),
    ).toBeDefined();

    rerender(<TopologyAudit endpoint="orders" />);
    const ordersBtn = (await screen.findByRole("button", {
      name: "Remove Deprecated",
    })) as HTMLButtonElement;
    expect(ordersBtn.disabled).toBe(true);

    const ordersAuditsBefore = auditMock.mock.calls.filter(
      ([ep]) => ep.toLowerCase() === "orders",
    ).length;

    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["orders-old-sub"],
        deletedRules: [],
        errors: ["Could not delete old-rule"],
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    await waitFor(() =>
      expect(
        auditMock.mock.calls.filter(([ep]) => ep.toLowerCase() === "orders")
          .length,
      ).toBe(ordersAuditsBefore + 1),
    );
    const inspector = screen.getByRole("complementary", { name: "Inspector" });
    expect(
      await within(inspector).findByText("Could not delete old-rule"),
    ).toBeDefined();
    expect(
      (
        (await screen.findByRole("button", {
          name: "Remove Deprecated",
        })) as HTMLButtonElement
      ).disabled,
    ).toBe(false);
  });

  describe("completion during topic switch (before B finishes rendering)", () => {
    // Run the switch under React's real async scheduler (not act's sync flush loop)
    // so microtasks queued when B's audit starts run before B's passive-effect re-render,
    // matching production React.
    async function withoutActBatching(fn: () => Promise<void>) {
      const env = globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean };
      const prev = env.IS_REACT_ACT_ENVIRONMENT;
      env.IS_REACT_ACT_ENVIRONMENT = false;
      try {
        await fn();
      } finally {
        env.IS_REACT_ACT_ENVIRONMENT = prev;
      }
    }

    function RoutedDriftHarness() {
      const [searchParams] = useSearchParams();
      const navigate = useNavigate();
      const topic = searchParams.get("topic") || null;
      const selectTopic = (next: string | null) =>
        navigate(next ? `/Topology/drift?topic=${encodeURIComponent(next)}` : "/Topology/drift");
      return (
        <ToastProvider>
          <div role="group" aria-label="Topic">
            <button type="button" onClick={() => selectTopic("CrmEndpoint")}>
              Chip CrmEndpoint
            </button>
            <button type="button" onClick={() => selectTopic("ErpEndpoint")}>
              Chip ErpEndpoint
            </button>
            <button type="button" onClick={() => navigate(-1)}>
              Browser Back
            </button>
          </div>
          <TopologyAudit endpoint={topic} onEndpointChange={selectTopic} />
        </ToastProvider>
      );
    }

    it.each(["chip", "row", "back"] as const)(
      "keeps A's post-cleanup refresh off B when it completes during switch via %s",
      async (via) => {
        configMock.mockResolvedValue({
          endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
        });

        let cleanupStarted = false;
        let resolveRefreshA: ((value: unknown) => void) | undefined;
        let resolveAuditB: ((value: unknown) => void) | undefined;
        let switchingToB = false;

        auditMock.mockImplementation((endpoint: string) => {
          if (endpoint === "CrmEndpoint") {
            if (cleanupStarted) {
              return new Promise((resolve) => {
                resolveRefreshA = resolve;
              });
            }
            return Promise.resolve(drifting("crmendpoint"));
          }
          if (switchingToB) {
            // A's post-cleanup refresh lands right when B's audit starts during the switch.
            resolveRefreshA?.({
              topicName: "crmendpoint",
              hasDeprecated: true,
              subscriptions: [
                { name: "crmendpoint-stale-sub", isDeprecated: true, rules: [] },
              ],
            });
            return new Promise((resolve) => {
              resolveAuditB = resolve;
            });
          }
          return Promise.resolve(inSync("erpendpoint"));
        });

        removeDeprecatedMock.mockImplementationOnce(async () => {
          cleanupStarted = true;
          return {
            deletedSubscriptions: ["crmendpoint-old-sub"],
            deletedRules: [],
            errors: [],
          };
        });

        const initialEntries =
          via === "back"
            ? ["/Topology/drift?topic=ErpEndpoint", "/Topology/drift?topic=CrmEndpoint"]
            : via === "row"
              ? ["/Topology/drift"]
              : ["/Topology/drift?topic=CrmEndpoint"];

        render(
          <MemoryRouter initialEntries={initialEntries}>
            <Routes>
              <Route path="/Topology/drift" element={<RoutedDriftHarness />} />
            </Routes>
          </MemoryRouter>,
        );

        if (via === "row") {
          await userEvent.click(await screen.findByRole("button", { name: "Audit all endpoints" }));
          const summary = await screen.findByRole("table", { name: "Catalog drift by endpoint" });
          await userEvent.click(within(summary).getByRole("button", { name: "CrmEndpoint" }));
        }

        // Start cleanup on CrmEndpoint; cleanup resolves immediately and enters post-cleanup refresh.
        fireEvent.click(await screen.findByRole("button", { name: "Remove Deprecated" }));
        const dialog = await screen.findByRole("dialog", { name: "Remove Deprecated Topology" });
        fireEvent.change(within(dialog).getByPlaceholderText("CrmEndpoint"), {
          target: { value: "CrmEndpoint" },
        });
        fireEvent.click(within(dialog).getByRole("button", { name: /Permanently/ }));
        await waitFor(() => expect(resolveRefreshA).toBeDefined());

        const switchTarget =
          via === "chip"
            ? screen.getByRole("button", { name: "Chip ErpEndpoint" })
            : via === "row"
              ? within(screen.getByRole("table", { name: "Catalog drift by endpoint" })).getByRole(
                  "button",
                  { name: "ErpEndpoint" },
                )
              : screen.getByRole("button", { name: "Browser Back" });

        switchingToB = true;
        await withoutActBatching(async () => {
          switchTarget.click();
          await waitFor(() => expect(resolveAuditB).toBeDefined());
          await new Promise((r) => setTimeout(r, 20));
        });

        // While B's audit is still pending, A's deprecated subscriptions must NOT appear on B.
        expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
        expect(screen.queryByText("crmendpoint-stale-sub")).toBeNull();
        expect(screen.queryByRole("button", { name: "Remove Deprecated" })).toBeNull();

        await act(async () => {
          resolveAuditB?.(inSync("erpendpoint"));
          await Promise.resolve();
          await Promise.resolve();
        });
        expect(await screen.findByRole("heading", { name: "erpendpoint" })).toBeDefined();
      },
    );

    it.each(["chip", "row", "back"] as const)(
      "toasts A's cleanup success instead of refreshing A onto B when cleanup settles during switch via %s",
      async (via) => {
        configMock.mockResolvedValue({
          endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
        });

        let resolveCleanupA: ((value: unknown) => void) | undefined;
        let resolveAuditB: ((value: unknown) => void) | undefined;
        let switchingToB = false;

        auditMock.mockImplementation((endpoint: string) => {
          if (endpoint === "CrmEndpoint") return Promise.resolve(drifting("crmendpoint"));
          if (switchingToB) {
            resolveCleanupA?.({
              deletedSubscriptions: ["crmendpoint-old-sub"],
              deletedRules: [],
              errors: [],
            });
            return new Promise((resolve) => {
              resolveAuditB = resolve;
            });
          }
          return Promise.resolve(inSync("erpendpoint"));
        });

        removeDeprecatedMock.mockImplementationOnce(
          () =>
            new Promise((resolve) => {
              resolveCleanupA = resolve;
            }),
        );

        const initialEntries =
          via === "back"
            ? ["/Topology/drift?topic=ErpEndpoint", "/Topology/drift?topic=CrmEndpoint"]
            : via === "row"
              ? ["/Topology/drift"]
              : ["/Topology/drift?topic=CrmEndpoint"];

        render(
          <MemoryRouter initialEntries={initialEntries}>
            <Routes>
              <Route path="/Topology/drift" element={<RoutedDriftHarness />} />
            </Routes>
          </MemoryRouter>,
        );

        if (via === "row") {
          await userEvent.click(await screen.findByRole("button", { name: "Audit all endpoints" }));
          const summary = await screen.findByRole("table", { name: "Catalog drift by endpoint" });
          await userEvent.click(within(summary).getByRole("button", { name: "CrmEndpoint" }));
        }

        fireEvent.click(await screen.findByRole("button", { name: "Remove Deprecated" }));
        const dialog = await screen.findByRole("dialog", { name: "Remove Deprecated Topology" });
        fireEvent.change(within(dialog).getByPlaceholderText("CrmEndpoint"), {
          target: { value: "CrmEndpoint" },
        });
        fireEvent.click(within(dialog).getByRole("button", { name: /Permanently/ }));
        await waitFor(() => expect(resolveCleanupA).toBeDefined());

        const crmAuditsBeforeSwitch = auditMock.mock.calls.filter(([ep]) => ep === "CrmEndpoint").length;
        const switchTarget =
          via === "chip"
            ? screen.getByRole("button", { name: "Chip ErpEndpoint" })
            : via === "row"
              ? within(screen.getByRole("table", { name: "Catalog drift by endpoint" })).getByRole(
                  "button",
                  { name: "ErpEndpoint" },
                )
              : screen.getByRole("button", { name: "Browser Back" });

        switchingToB = true;
        await withoutActBatching(async () => {
          switchTarget.click();
          await waitFor(() => expect(resolveAuditB).toBeDefined());
          await new Promise((r) => setTimeout(r, 20));
        });

        // Cleanup settled during switch to B: must toast A, not write cleanupResult or re-audit A on B.
        expect(await screen.findByText("Removed 1 deprecated item(s).")).toBeDefined();
        expect(auditMock.mock.calls.filter(([ep]) => ep === "CrmEndpoint").length).toBe(crmAuditsBeforeSwitch);
        expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
      },
    );

    it("toasts A's cleanup error instead of showing it on B when cleanup rejects during switch", async () => {
      configMock.mockResolvedValue({
        endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
      });

      let rejectCleanupA: ((err: Error) => void) | undefined;
      let resolveAuditB: ((value: unknown) => void) | undefined;
      let switchingToB = false;

      auditMock.mockImplementation((endpoint: string) => {
        if (endpoint === "CrmEndpoint") return Promise.resolve(drifting("crmendpoint"));
        if (switchingToB) {
          rejectCleanupA?.(new Error("Service Bus timeout during switch"));
          return new Promise((resolve) => {
            resolveAuditB = resolve;
          });
        }
        return Promise.resolve(inSync("erpendpoint"));
      });

      removeDeprecatedMock.mockImplementationOnce(
        () =>
          new Promise((_, reject) => {
            rejectCleanupA = reject;
          }),
      );

      render(
        <MemoryRouter initialEntries={["/Topology/drift?topic=CrmEndpoint"]}>
          <Routes>
            <Route path="/Topology/drift" element={<RoutedDriftHarness />} />
          </Routes>
        </MemoryRouter>,
      );

      fireEvent.click(await screen.findByRole("button", { name: "Remove Deprecated" }));
      const dialog = await screen.findByRole("dialog", { name: "Remove Deprecated Topology" });
      fireEvent.change(within(dialog).getByPlaceholderText("CrmEndpoint"), {
        target: { value: "CrmEndpoint" },
      });
      fireEvent.click(within(dialog).getByRole("button", { name: /Permanently/ }));
      await waitFor(() => expect(rejectCleanupA).toBeDefined());

      const switchTarget = screen.getByRole("button", { name: "Chip ErpEndpoint" });
      switchingToB = true;
      await withoutActBatching(async () => {
        switchTarget.click();
        await waitFor(() => expect(resolveAuditB).toBeDefined());
        await new Promise((r) => setTimeout(r, 20));
      });

      // Must surface as a toast naming CrmEndpoint, not an inline error banner on ErpEndpoint.
      expect(await screen.findByText("CrmEndpoint")).toBeDefined();
      expect(screen.getByText("Service Bus timeout during switch")).toBeDefined();
      expect(document.querySelector(".bg-red-50")).toBeNull();
    });
  });
});
