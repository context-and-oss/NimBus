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

  it("does not overwrite endpoint B's audit when endpoint A's cleanup finishes late, and reports outcome naming A", async () => {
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
    fireEvent.click(
      within(dialog).getByRole("button", { name: /Permanently/ }),
    );
    await waitFor(() => expect(resolveCleanup).toBeDefined());

    // Switch to ErpEndpoint while CrmEndpoint's cleanup is still in flight.
    rerender(<TopologyAudit endpoint="ErpEndpoint" />);
    expect(
      await screen.findByRole("heading", { name: "erpendpoint" }),
    ).toBeDefined();

    // Now CrmEndpoint's cleanup finishes (and would still show deprecated items if re-audited).
    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["crmendpoint-old-sub"],
        deletedRules: [],
        errors: [],
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    // ErpEndpoint's inspector must stay intact (not overwritten by crmendpoint's audit or Remove Deprecated button).
    expect(screen.getByRole("heading", { name: "erpendpoint" })).toBeDefined();
    expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
    expect(
      screen.queryByRole("button", { name: "Remove Deprecated" }),
    ).toBeNull();

    // Outcome naming CrmEndpoint is surfaced to the operator.
    const status = await screen.findByRole("status");
    expect(status.textContent).toContain("CrmEndpoint");
  });

  it("keeps Remove Deprecated disabled when switching away and back to endpoint A while cleanup is still running", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    auditMock.mockImplementation(async (endpoint: string) =>
      drifting(endpoint.toLowerCase()),
    );

    let resolveCleanup!: (value: unknown) => void;
    removeDeprecatedMock.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveCleanup = resolve;
        }),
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
    fireEvent.click(
      within(dialog).getByRole("button", { name: /Permanently/ }),
    );
    await waitFor(() => expect(resolveCleanup).toBeDefined());

    // Switch to ErpEndpoint: single cleanup lock disables Remove Deprecated across endpoints.
    rerender(<TopologyAudit endpoint="ErpEndpoint" />);
    const erpBtn = (await screen.findByRole("button", {
      name: "Remove Deprecated",
    })) as HTMLButtonElement;
    expect(erpBtn.disabled).toBe(true);

    rerender(<TopologyAudit endpoint="CrmEndpoint" />);
    const crmBtn = (await screen.findByRole("button", {
      name: "Remove Deprecated",
    })) as HTMLButtonElement;
    expect(crmBtn.disabled).toBe(true);

    // Finish cleanup while back on CrmEndpoint -> refreshes CrmEndpoint's audit and re-enables cleanup.
    const crmAuditsBefore = auditMock.mock.calls.filter(
      ([ep]) => ep === "CrmEndpoint",
    ).length;
    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["crmendpoint-old-sub"],
        deletedRules: [],
        errors: [],
      });
      await Promise.resolve();
      await Promise.resolve();
    });
    await waitFor(() =>
      expect(
        auditMock.mock.calls.filter(([ep]) => ep === "CrmEndpoint").length,
      ).toBe(crmAuditsBefore + 1),
    );
    expect(
      (
        (await screen.findByRole("button", {
          name: "Remove Deprecated",
        })) as HTMLButtonElement
      ).disabled,
    ).toBe(false);
  });

  it("blocks a second cleanup across different casing while the first runs and re-enables afterwards", async () => {
    // Catalog still loading.
    configMock.mockImplementation(() => new Promise(() => {}));
    auditMock.mockImplementation(async (endpoint: string) =>
      drifting(endpoint.toLowerCase()),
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

    // Switch to lowercase "orders" while "Orders" cleanup is still running.
    rerender(<TopologyAudit endpoint="orders" />);
    const lowerBtn = (await screen.findByRole("button", {
      name: "Remove Deprecated",
    })) as HTMLButtonElement;
    expect(lowerBtn.disabled).toBe(true);

    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["orders-old-sub"],
        deletedRules: [],
        errors: [],
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    await waitFor(() =>
      expect(
        (
          screen.getByRole("button", {
            name: "Remove Deprecated",
          }) as HTMLButtonElement
        ).disabled,
      ).toBe(false),
    );
  });

  it("refreshes only A's summary row and reports partial failure naming A when switching to B after Audit all", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    auditMock
      .mockResolvedValueOnce(drifting("crmendpoint"))
      .mockResolvedValueOnce(inSync("erpendpoint"))
      .mockResolvedValueOnce(inSync("crmendpoint"));

    let resolveCleanup!: (value: unknown) => void;
    removeDeprecatedMock.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveCleanup = resolve;
        }),
    );

    render(<TopologyAudit />);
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

    // Switch to ErpEndpoint via the summary table while CrmEndpoint cleanup is running.
    await userEvent.click(
      within(summary).getByRole("button", { name: "ErpEndpoint" }),
    );
    expect(
      await screen.findByRole("heading", { name: "erpendpoint" }),
    ).toBeDefined();

    // Finish CrmEndpoint cleanup with a partial failure.
    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["crmendpoint-old-sub"],
        deletedRules: [],
        errors: ["Could not delete old-rule"],
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    // ErpEndpoint stays in the inspector; notice names CrmEndpoint with partial error count;
    // CrmEndpoint's summary row refreshes to In sync.
    expect(screen.getByRole("heading", { name: "erpendpoint" })).toBeDefined();
    const status = await screen.findByRole("status");
    expect(status.textContent).toContain("CrmEndpoint");
    expect(status.textContent).toContain("1 error(s)");
    await waitFor(() => {
      const crmRow = within(summary)
        .getByRole("button", { name: "CrmEndpoint" })
        .closest("tr")!;
      expect(within(crmRow).getByText("In sync")).toBeDefined();
    });
  });

  it("keeps the cleanup result inside the inspector when staying on the cleaned endpoint", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }],
    });
    auditMock
      .mockResolvedValueOnce(drifting("crmendpoint"))
      .mockResolvedValueOnce(inSync("crmendpoint"));
    removeDeprecatedMock.mockResolvedValueOnce({
      deletedSubscriptions: ["crmendpoint-old-sub"],
      deletedRules: [],
      errors: ["Could not delete old-rule"],
    });

    render(<TopologyAudit endpoint="CrmEndpoint" />);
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

    const inspector = screen.getByRole("complementary", { name: "Inspector" });
    expect(
      await within(inspector).findByText("Could not delete old-rule"),
    ).toBeDefined();
  });

  it("closes an open confirmation when a fresh audit reports In sync", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }],
    });
    auditMock
      .mockResolvedValueOnce(drifting("crmendpoint"))
      .mockResolvedValueOnce(inSync("crmendpoint"));

    render(<TopologyAudit endpoint="CrmEndpoint" />);
    fireEvent.click(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    );
    expect(
      await screen.findByRole("dialog", { name: "Remove Deprecated Topology" }),
    ).toBeDefined();

    fireEvent.click(screen.getByRole("button", { name: "Audit again" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(screen.queryByRole("button", { name: "Remove Deprecated" })).toBeNull();
  });

  it("does not let cleanup finishing first cancel an in-flight Audit all endpoints in standalone mode", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    let resolveCleanup!: (value: unknown) => void;
    removeDeprecatedMock.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveCleanup = resolve;
        }),
    );
    let resolveAllCrm!: (value: unknown) => void;
    auditMock
      .mockResolvedValueOnce(drifting("crmendpoint"))
      .mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            resolveAllCrm = resolve;
          }),
      )
      .mockResolvedValueOnce(inSync("erpendpoint"))
      .mockResolvedValueOnce(inSync("crmendpoint"));

    render(<TopologyAudit />);
    await waitFor(() => expect(configMock).toHaveBeenCalled());

    const input = screen.getByPlaceholderText("Select endpoint...");
    fireEvent.click(input);
    fireEvent.click(await screen.findByText("CrmEndpoint"));
    fireEvent.click(screen.getByRole("button", { name: "Audit Topology" }));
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

    // Start Audit all endpoints while cleanup is running.
    fireEvent.click(
      screen.getByRole("button", { name: "Audit all endpoints" }),
    );
    await waitFor(() => expect(resolveAllCrm).toBeDefined());

    // Cleanup finishes before Audit all finishes.
    await act(async () => {
      resolveCleanup({
        deletedSubscriptions: ["crmendpoint-old-sub"],
        deletedRules: [],
        errors: [],
      });
      await Promise.resolve();
      await Promise.resolve();
    });

    await act(async () => {
      resolveAllCrm(inSync("crmendpoint"));
      await Promise.resolve();
      await Promise.resolve();
    });

    const summary = await screen.findByRole("table", {
      name: "Catalog drift by endpoint",
    });
    expect(within(summary).getByRole("button", { name: "CrmEndpoint" })).toBeDefined();
    expect(within(summary).getByRole("button", { name: "ErpEndpoint" })).toBeDefined();
  });

  it("clears the old audit and loading state when the standalone picker changes endpoint", async () => {
    configMock.mockResolvedValue({
      endpoints: [{ name: "CrmEndpoint" }, { name: "ErpEndpoint" }],
    });
    let resolveSlowAudit!: (value: unknown) => void;
    auditMock
      .mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            resolveSlowAudit = resolve;
          }),
      )
      .mockResolvedValueOnce(drifting("crmendpoint"));

    render(<TopologyAudit />);
    await waitFor(() => expect(configMock).toHaveBeenCalled());

    // Open standalone combobox and select CrmEndpoint.
    const input = screen.getByPlaceholderText("Select endpoint...");
    fireEvent.click(input);
    fireEvent.click(await screen.findByText("CrmEndpoint"));

    fireEvent.click(screen.getByRole("button", { name: "Audit Topology" }));
    await waitFor(() => expect(resolveSlowAudit).toBeDefined());

    // Switch picker to ErpEndpoint while CrmEndpoint's audit is still running.
    fireEvent.click(input);
    fireEvent.click(await screen.findByText("ErpEndpoint"));

    expect(
      (screen.getByRole("button", { name: "Audit Topology" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);
    expect(
      (
        screen.getByRole("button", {
          name: "Audit all endpoints",
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(false);

    // Late CrmEndpoint audit resolves after picker moved to ErpEndpoint: must not appear or lock buttons.
    await act(async () => {
      resolveSlowAudit(drifting("crmendpoint"));
      await Promise.resolve();
    });
    expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
    expect(
      (screen.getByRole("button", { name: "Audit Topology" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);

    // Now audit CrmEndpoint to get a drifting audit, then switch picker to ErpEndpoint: old audit & button clear.
    fireEvent.click(input);
    fireEvent.click(await screen.findByText("CrmEndpoint"));
    fireEvent.click(screen.getByRole("button", { name: "Audit Topology" }));
    expect(
      await screen.findByRole("button", { name: "Remove Deprecated" }),
    ).toBeDefined();

    fireEvent.click(input);
    fireEvent.click(await screen.findByText("ErpEndpoint"));
    expect(screen.queryByRole("heading", { name: "crmendpoint" })).toBeNull();
    expect(
      screen.queryByRole("button", { name: "Remove Deprecated" }),
    ).toBeNull();
  });
});
