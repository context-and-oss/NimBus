import { describe, it, expect, afterEach, beforeEach, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, act, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import * as React from "react";
import EndpointsList from "./endpoints-list";
import { fetchEndpointStatusCounts, resetEndpointStatusStoreForTests } from "lib/endpoint-status-store";

const FILTER_STORAGE_KEY = "endpointFilters";

const mocks = vi.hoisted(() => ({
  statusCounts: { current: [] as Array<Record<string, unknown>> },
  firing: { current: [] as string[] },
  firingFails: { current: false },
  statusCountFails: { current: false },
  catalogFails: { current: false },
  postFails: { current: false },
  postFailedCount: { current: 0 },
  postLeavesOut: { current: [] as string[] },
  catalog: { current: [] as string[] },
  statusCountCalls: vi.fn(),
  postStatusCountCalls: vi.fn(),
  firingCalls: vi.fn(),
}));

// Capture the DataTable props instead of rendering the full TanStack table —
// the rows array, loading flag, checkedEndpointIds, and checked callback are
// all we need to assert what the user would see for a given checkbox state.
type CapturedRow = {
  id: string;
  data: Map<string, { value: React.ReactNode }>;
};
const captured: {
  rows?: CapturedRow[];
  checked?: string[];
  isLoading?: boolean;
  onCheck?: (endpointId: string, newState: boolean) => Promise<void> | void;
} = {};
vi.mock("components/data-table/light-table", () => ({
  default: (props: {
    rows: CapturedRow[];
    checkedEndpointIds?: string[];
    isLoading?: boolean;
    checked?: (endpointId: string, newState: boolean) => Promise<void> | void;
  }) => {
    captured.rows = props.rows;
    captured.checked = props.checkedEndpointIds;
    captured.isLoading = props.isLoading;
    captured.onCheck = props.checked;
    return <div data-testid="data-table-stub" />;
  },
}));

const rowIds = () => (captured.rows ?? []).map((r) => r.id).sort();

const mount = async () => {
  render(
    <MemoryRouter>
      <EndpointsList />
    </MemoryRouter>,
  );
  await waitFor(() => expect(captured.isLoading).toBe(false));
};

beforeEach(() => {
  resetEndpointStatusStoreForTests();
  captured.rows = undefined;
  captured.checked = undefined;
  captured.isLoading = undefined;
  captured.onCheck = undefined;
  window.localStorage.clear();
  document.cookie = `${FILTER_STORAGE_KEY}=; path=/; max-age=0`;
  window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1");

  mocks.statusCountCalls.mockReset();
  mocks.postStatusCountCalls.mockReset();
  mocks.firingCalls.mockReset();
  mocks.firing.current = [];
  mocks.firingFails.current = false;
  mocks.statusCountFails.current = false;
  mocks.catalogFails.current = false;
  mocks.postFails.current = false;
  mocks.postFailedCount.current = 0;
  mocks.postLeavesOut.current = [];
  mocks.catalog.current = ["ep1", "ep2", "ep3"];
  mocks.statusCounts.current = ["ep1", "ep2", "ep3"].map((id) => ({
    endpointId: id,
    failedCount: 0,
    deferredCount: 0,
    pendingCount: 0,
    eventTime: "2026-09-29T20:53:00Z",
  }));

  const fetchMock = vi.fn((url: RequestInfo | URL, init?: RequestInit) => {
    const path = String(url);
    const method = (init?.method ?? "GET").toUpperCase();
    if (path.endsWith("/api/v1/endpoint/status/count") && method === "GET") {
      mocks.statusCountCalls();
      if (mocks.statusCountFails.current) {
        return Promise.resolve(new Response("", { status: 503 }));
      }
      return Promise.resolve(
        new Response(JSON.stringify(mocks.statusCounts.current), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        }),
      );
    }
    if (path.endsWith("/api/v1/endpoint/status/count") && method === "POST") {
      const ids = JSON.parse(String(init?.body ?? "[]")) as string[];
      mocks.postStatusCountCalls(ids);
      if (mocks.postFails.current) {
        return Promise.resolve(new Response("", { status: 503 }));
      }
      return Promise.resolve(
        new Response(
          JSON.stringify(
            ids
              .filter((id) => !mocks.postLeavesOut.current.includes(id))
              .map((id) => ({
                endpointId: id,
                failedCount: mocks.postFailedCount.current,
                deferredCount: 0,
                pendingCount: 0,
              })),
          ),
          { status: 200, headers: { "Content-Type": "application/json" } },
        ),
      );
    }
    if (path.endsWith("/api/v1/endpoint/endpoints")) {
      return Promise.resolve(
        mocks.catalogFails.current
          ? new Response("", { status: 503 })
          : new Response(JSON.stringify(mocks.catalog.current), {
              status: 200,
              headers: { "Content-Type": "application/json" },
            }),
      );
    }
    if (path.endsWith("/api/v1/alert-rules/firing")) {
      mocks.firingCalls();
      if (mocks.firingFails.current) {
        return Promise.reject(new Error("boom"));
      }
      return Promise.resolve(
        new Response(JSON.stringify(mocks.firing.current), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        }),
      );
    }
    return Promise.resolve(
      new Response(JSON.stringify([]), {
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

describe("EndpointsList", () => {
  it("does not force layout when the initial status response arrives", async () => {
    const height = vi.spyOn(Element.prototype, "clientHeight", "get");
    try {
      await mount();
      expect(height).not.toHaveBeenCalled();
    } finally {
      height.mockRestore();
    }
  });

  it("loads all statuses in one shared request and asks again only for the endpoints a tick reveals, without in-place mutation", async () => {
    await mount();

    // One shared GET /api/v1/endpoint/status/count feeds all endpoints; no extra POST waterfall.
    expect(mocks.statusCountCalls).toHaveBeenCalledTimes(1);
    expect(mocks.postStatusCountCalls).not.toHaveBeenCalled();
    expect(rowIds()).toEqual(["ep1"]);
    expect(captured.checked).toEqual(["ep1"]);

    // Check ep2: hidden until now, so its counts are as old as the page. One request for
    // ep2 alone, and both the checked list and rows array are fresh references.
    const checkedBeforeCheck = captured.checked;
    const rowsBeforeCheck = captured.rows;
    await act(async () => {
      await captured.onCheck!("ep2", true);
    });
    expect(mocks.postStatusCountCalls.mock.calls).toEqual([[["ep2"]]]);
    expect(rowIds()).toEqual(["ep1", "ep2"]);
    expect(captured.checked).not.toBe(checkedBeforeCheck);
    expect(captured.rows).not.toBe(rowsBeforeCheck);
    expect(checkedBeforeCheck).toEqual(["ep1"]);
    expect((rowsBeforeCheck ?? []).map((r) => r.id)).toEqual(["ep1"]);

    // Check ep3: one request for ep3. Uncheck ep3: nothing new is shown, so no request.
    await act(async () => {
      await captured.onCheck!("ep3", true);
    });
    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
    expect(mocks.postStatusCountCalls.mock.calls).toEqual([
      [["ep2"]],
      [["ep3"]],
    ]);

    const checkedBeforeUncheck = captured.checked;
    await act(async () => {
      await captured.onCheck!("ep3", false);
    });
    expect(mocks.postStatusCountCalls).toHaveBeenCalledTimes(2);
    expect(rowIds()).toEqual(["ep1", "ep2"]);
    expect(captured.checked).toEqual(["ep1", "ep2"]);
    expect(captured.checked).not.toBe(checkedBeforeUncheck);
    expect(checkedBeforeUncheck).toEqual(["ep1", "ep2", "ep3"]);
  });
});

describe("EndpointsList filter persistence", () => {
  it("ignores an unknown saved id without deleting it when the data arrived before mount", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep2,gone");
    await fetchEndpointStatusCounts();
    await mount();
    expect(rowIds()).toEqual(["ep2"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep2,gone");
    expect(mocks.statusCountCalls).toHaveBeenCalledTimes(1);
  });

  it("renders a prefetched empty catalog immediately", async () => {
    mocks.statusCounts.current = [];
    await fetchEndpointStatusCounts();
    render(<MemoryRouter><EndpointsList /></MemoryRouter>);
    expect(captured.isLoading).toBe(false);
    expect(rowIds()).toEqual([]);
  });

  it("writes the ticked ids to localStorage so the filter survives navigation", async () => {
    await mount();

    await act(async () => {
      await captured.onCheck!("ep2", true);
    });

    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2");
  });

  it("keeps both of two ticks that arrive before the page renders again", async () => {
    await mount();

    await act(async () => {
      void captured.onCheck!("ep2", true);
      void captured.onCheck!("ep3", true);
    });

    expect(captured.checked).toEqual(["ep1", "ep2", "ep3"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2,ep3");
  });

  it("clears the persisted filter when the last box is unticked (show all)", async () => {
    await mount();

    await act(async () => {
      await captured.onCheck!("ep1", false);
    });

    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBeNull();
    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
  });

  it("restores the persisted filter on a fresh mount", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep2,ep3");

    await mount();

    expect(captured.checked).toEqual(["ep2", "ep3"]);
    expect(rowIds()).toEqual(["ep2", "ep3"]);
  });

  it("migrates a legacy endpointFilters cookie to localStorage on read", async () => {
    window.localStorage.clear();
    document.cookie = `${FILTER_STORAGE_KEY}=ep2,ep3; path=/`;

    await mount();

    expect(captured.checked).toEqual(["ep2", "ep3"]);
    expect(rowIds()).toEqual(["ep2", "ep3"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep2,ep3");
    expect(document.cookie).not.toContain("ep2,ep3");
  });

  it("keeps the legacy cookie intact when localStorage writes throw", async () => {
    window.localStorage.clear();
    document.cookie = `${FILTER_STORAGE_KEY}=ep1; path=/`;
    const setItemSpy = vi
      .spyOn(Storage.prototype, "setItem")
      .mockImplementation(() => {
        throw new Error("storage disabled");
      });

    try {
      await mount();
      await act(async () => {
        await captured.onCheck!("ep2", true);
      });

      expect(captured.checked).toEqual(["ep1", "ep2"]);
      expect(document.cookie).toContain(`${FILTER_STORAGE_KEY}=ep1`);
    } finally {
      setItemSpy.mockRestore();
    }
  });

  it("ignores persisted ids the catalog does not know without deleting them", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,gone");

    await mount();

    expect(captured.checked).toEqual(["ep1"]);
    expect(rowIds()).toEqual(["ep1"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,gone");
  });

  it("keeps the saved filter when the list comes back empty and applies it on the next visit", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,ep2");
    const statusCounts = mocks.statusCounts.current;
    mocks.statusCounts.current = [];
    await mount();
    expect(rowIds()).toEqual([]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2");

    cleanup();
    resetEndpointStatusStoreForTests();
    mocks.statusCounts.current = statusCounts;
    await mount();
    expect(rowIds()).toEqual(["ep1", "ep2"]);
  });

  it("shows every endpoint when none of the saved ids is known", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "gone,gone-too");

    await mount();

    expect(captured.checked).toEqual([]);
    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
  });

  it("keeps an unknown saved id when another endpoint is ticked or unticked", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,gone");
    await mount();

    await act(async () => {
      await captured.onCheck!("ep2", true);
    });
    expect(captured.checked).toEqual(["ep1", "ep2"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2,gone");

    await act(async () => {
      await captured.onCheck!("ep1", false);
    });
    expect(captured.checked).toEqual(["ep2"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep2,gone");
  });

  it("clears the whole saved filter when the last shown tick is removed", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,gone");
    await mount();

    await act(async () => {
      await captured.onCheck!("ep1", false);
    });

    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBeNull();
    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
  });
});

describe("EndpointsList when the endpoints cannot be read", () => {
  const renderList = () =>
    render(
      <MemoryRouter>
        <EndpointsList />
      </MemoryRouter>,
    );

  it("keeps the saved filter and shows an error instead of an empty list", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,ep2");
    mocks.statusCountFails.current = true;
    mocks.catalogFails.current = true;

    renderList();

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("Endpoints could not be loaded");
    expect(screen.queryByTestId("data-table-stub")).toBeNull();
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2");
  });

  it("loads the list with the saved filter and the firing markers on Try again", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,ep2");
    mocks.statusCountFails.current = true;
    mocks.catalogFails.current = true;
    mocks.firingFails.current = true;
    renderList();
    const retry = await screen.findByRole("button", { name: "Try again" });

    mocks.statusCountFails.current = false;
    mocks.catalogFails.current = false;
    mocks.firingFails.current = false;
    fireEvent.click(retry);

    await waitFor(() => expect(captured.isLoading).toBe(false));
    expect(screen.queryByRole("alert")).toBeNull();
    expect(captured.checked).toEqual(["ep1", "ep2"]);
    expect(rowIds()).toEqual(["ep1", "ep2"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2");
    expect(mocks.firingCalls).toHaveBeenCalledTimes(2);
  });

  it.each([
    ["not lists", {}],
    ["lists with an empty entry", [null]],
  ])("treats successful answers that are %s as an error, not as an empty list", async (_, answer) => {
    mocks.statusCounts.current = answer as never;
    mocks.catalog.current = answer as never;

    renderList();

    expect(await screen.findByRole("alert")).toBeDefined();
    expect(screen.queryByTestId("data-table-stub")).toBeNull();
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1");
  });

  it.each([[""], [5]])(
    "treats a list of endpoints with the invalid id %j as an error",
    async (id) => {
      mocks.statusCountFails.current = true;
      mocks.catalog.current = ["ep1", id] as never;

      renderList();

      expect(await screen.findByRole("alert")).toBeDefined();
      expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1");
    },
  );

  it("shows the error again when the retry fails too", async () => {
    mocks.statusCountFails.current = true;
    mocks.catalogFails.current = true;
    renderList();

    fireEvent.click(await screen.findByRole("button", { name: "Try again" }));

    await waitFor(() => expect(mocks.statusCountCalls).toHaveBeenCalledTimes(2));
    expect(await screen.findByRole("alert")).toBeDefined();
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1");
  });

  describe("but the catalog can", () => {
    const failedCount = (id: string) =>
      captured.rows?.find((r) => r.id === id)?.data.get("failed")?.value;
    const storageAvailable = (id: string) =>
      (
        captured.rows?.find((r) => r.id === id)?.data.get("actions")
          ?.value as React.ReactElement<{ storageAvailable: boolean }>
      ).props.storageAvailable;

    beforeEach(() => {
      mocks.statusCountFails.current = true;
    });

    it("requests the counts of the selected endpoints on their own", async () => {
      window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,gone");
      mocks.postFailedCount.current = 3;

      await mount();

      expect(mocks.postStatusCountCalls.mock.calls).toEqual([[["ep1"]]]);
      expect(rowIds()).toEqual(["ep1"]);
      expect(failedCount("ep1")).toBe(3);
      expect(storageAvailable("ep1")).toBe(true);
      expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,gone");
    });

    it("lists the selected endpoints as unavailable when that request fails too", async () => {
      mocks.postFails.current = true;

      await mount();

      expect(mocks.postStatusCountCalls.mock.calls).toEqual([[["ep1"]]]);
      expect(screen.queryByRole("alert")).toBeNull();
      expect(rowIds()).toEqual(["ep1"]);
      expect(storageAvailable("ep1")).toBe(false);
      expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1");
    });

    it("lists a selected endpoint the answer leaves out as unavailable, and its own checkbox asks again", async () => {
      mocks.catalog.current = ["ep1"];
      mocks.postLeavesOut.current = ["ep1"];
      await mount();
      expect(rowIds()).toEqual(["ep1"]);
      expect(storageAvailable("ep1")).toBe(false);
      expect(failedCount("ep1")).toBe("—");
      expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1");

      mocks.postLeavesOut.current = [];
      mocks.postFailedCount.current = 3;
      await act(async () => {
        await captured.onCheck!("ep1", false);
      });

      expect(mocks.postStatusCountCalls).toHaveBeenCalledTimes(2);
      expect(failedCount("ep1")).toBe(3);
    });

    it("lists every endpoint as unavailable without a saved filter", async () => {
      window.localStorage.clear();

      await mount();

      expect(mocks.postStatusCountCalls).not.toHaveBeenCalled();
      expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
      expect(storageAvailable("ep3")).toBe(false);
    });
  });
});

describe("EndpointsList firing alert rules", () => {
  // The name cell of a row, rendered on its own.
  const nameCell = (id: string) => {
    const row = (captured.rows ?? []).find((r) => r.id === id);
    const { container } = render(
      <MemoryRouter>{row?.data.get("name")?.value}</MemoryRouter>,
    );
    return within(container);
  };

  it("marks the endpoints that have a firing rule", async () => {
    window.localStorage.clear();
    mocks.firing.current = ["ep2"];
    await mount();
    await waitFor(() =>
      expect(nameCell("ep2").queryByText("Firing")).toBeTruthy(),
    );

    expect(nameCell("ep1").queryByText("Firing")).toBeNull();
    expect(nameCell("ep3").queryByText("Firing")).toBeNull();
  });

  it("shows the list without markers when the firing lookup fails", async () => {
    window.localStorage.clear();
    mocks.firingFails.current = true;
    await mount();
    await waitFor(() =>
      expect(mocks.firingCalls).toHaveBeenCalledTimes(1),
    );

    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
    for (const id of ["ep1", "ep2", "ep3"]) {
      const cell = nameCell(id);
      expect(cell.getByText(id)).toBeTruthy();
      expect(cell.queryByText("Firing")).toBeNull();
    }
  });
});
