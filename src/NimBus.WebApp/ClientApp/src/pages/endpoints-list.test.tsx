import { describe, it, expect, afterEach, beforeEach, vi } from "vitest";
import { cleanup, render, waitFor, act, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import * as React from "react";
import * as api from "api-client";
import EndpointsList, { mapMomentInEndpointStatus } from "./endpoints-list";
import moment from "moment";

const FILTER_STORAGE_KEY = "endpointFilters";

it("hydrates ISO timestamps from endpoint state", () => {
  const raw = {
    eventTime: "2026-09-29T20:53:00Z",
    oldestFailureAt: "2026-09-28T19:00:00Z",
  } as unknown as api.EndpointStatusCount;
  const mapped = mapMomentInEndpointStatus(raw);
  expect(moment.isMoment(mapped.eventTime)).toBe(true);
  expect(mapped.eventTime?.toISOString()).toBe("2026-09-29T20:53:00.000Z");
  expect(mapped.oldestFailureAt?.toISOString()).toBe("2026-09-28T19:00:00.000Z");
});

it("does not reparse hydrated endpoint dates through Moment's string fallback", () => {
  const endpoint = new api.EndpointStatusCount({
    eventTime: moment("2026-09-29T20:53:00Z"),
  });
  const warning = vi.spyOn(console, "warn").mockImplementation(() => {});
  try {
    const mapped = mapMomentInEndpointStatus(endpoint);
    expect(mapped.eventTime?.valueOf()).toBe(endpoint.eventTime?.valueOf());
    expect(warning).not.toHaveBeenCalled();
  } finally {
    warning.mockRestore();
  }
});

// Shared fakes for the api-client calls the endpoints list makes while
// resolving which statuses to show. Declared via vi.hoisted so the hoisted
// vi.mock factory below can close over them and the test can assert on them.
const mocks = vi.hoisted(() => ({
  getEndpointsAll: vi.fn(),
  postApiEndpointStatusCount: vi.fn(),
  getAlertRulesFiring: vi.fn(),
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
vi.mock("components/data-table", () => ({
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

vi.mock("api-client", async () => {
  const actual: typeof import("api-client") =
    await vi.importActual("api-client");
  class FakeClient {
    getEndpointsAll = mocks.getEndpointsAll;
    postApiEndpointStatusCount = mocks.postApiEndpointStatusCount;
    getAlertRulesFiring = mocks.getAlertRulesFiring;
    postApiMetadatashort = vi.fn().mockResolvedValue([]);
    getEndpointStatusCountId = vi.fn();
    getMetadataEndpoint = vi.fn();
  }
  return { ...actual, Client: FakeClient, CookieAuth: () => ({}) };
});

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
  captured.rows = undefined;
  captured.checked = undefined;
  captured.isLoading = undefined;
  captured.onCheck = undefined;
  window.localStorage.clear();
  document.cookie = `${FILTER_STORAGE_KEY}=; path=/; max-age=0`;
  // Seed the initial "checked" filter with a single id so mount fetches only
  // ep1 and checking ep2/ep3 exercises the "fetch only missing ids" path.
  window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1");
  mocks.getEndpointsAll.mockReset().mockResolvedValue(["ep1", "ep2", "ep3"]);
  mocks.getAlertRulesFiring.mockReset().mockResolvedValue([]);
  mocks.postApiEndpointStatusCount
    .mockReset()
    .mockImplementation(async (ids: string[]) =>
      ids.map((id) =>
        Object.assign(new api.EndpointStatusCount(), {
          endpointId: id,
          failedCount: 0,
          deferredCount: 0,
          pendingCount: 0,
        }),
      ),
    );
});

afterEach(() => {
  cleanup();
});

describe("EndpointsList handleCheck (wave3)", () => {
  it("fetches only missing statuses on check, never refetches on uncheck, and never mutates state in place", async () => {
    await mount();

    // Mount fetches only the persisted filter id (ep1) into the status cache
    // and shows it; the checkbox list still spans every endpoint.
    expect(mocks.postApiEndpointStatusCount).toHaveBeenCalledTimes(1);
    expect(mocks.postApiEndpointStatusCount).toHaveBeenLastCalledWith(["ep1"]);
    expect(rowIds()).toEqual(["ep1"]);
    expect(captured.checked).toEqual(["ep1"]);

    // Check ep2: its status is fetched exactly once (ep1 is not refetched) and
    // it appears alongside ep1. Both the checked list and rows array are
    // brand-new references and the prior snapshots are untouched.
    const checkedBeforeCheck = captured.checked;
    const rowsBeforeCheck = captured.rows;
    await act(async () => {
      await captured.onCheck!("ep2", true);
    });
    expect(mocks.postApiEndpointStatusCount).toHaveBeenCalledTimes(2);
    expect(mocks.postApiEndpointStatusCount).toHaveBeenLastCalledWith(["ep2"]);
    expect(rowIds()).toEqual(["ep1", "ep2"]);
    expect(captured.checked).not.toBe(checkedBeforeCheck);
    expect(captured.rows).not.toBe(rowsBeforeCheck);
    // The prior snapshots were not mutated in place.
    expect(checkedBeforeCheck).toEqual(["ep1"]);
    expect((rowsBeforeCheck ?? []).map((r) => r.id)).toEqual(["ep1"]);

    // Check ep3: again only the newly-checked id is fetched.
    await act(async () => {
      await captured.onCheck!("ep3", true);
    });
    expect(mocks.postApiEndpointStatusCount).toHaveBeenCalledTimes(3);
    expect(mocks.postApiEndpointStatusCount).toHaveBeenLastCalledWith(["ep3"]);
    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);

    // Uncheck ep3: no refetch at all — the remaining rows come straight from
    // the cached statuses — and the checked set is a new array.
    const checkedBeforeUncheck = captured.checked;
    await act(async () => {
      await captured.onCheck!("ep3", false);
    });
    expect(mocks.postApiEndpointStatusCount).toHaveBeenCalledTimes(3);
    expect(rowIds()).toEqual(["ep1", "ep2"]);
    expect(captured.checked).toEqual(["ep1", "ep2"]);
    expect(captured.checked).not.toBe(checkedBeforeUncheck);
    expect(checkedBeforeUncheck).toEqual(["ep1", "ep2", "ep3"]);
  });
});

describe("EndpointsList filter persistence", () => {
  it("writes the ticked ids to localStorage so the filter survives navigation", async () => {
    await mount();

    await act(async () => {
      await captured.onCheck!("ep2", true);
    });

    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1,ep2");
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

    expect(mocks.postApiEndpointStatusCount).toHaveBeenLastCalledWith([
      "ep2",
      "ep3",
    ]);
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

  it("drops persisted ids the catalog no longer knows about", async () => {
    window.localStorage.setItem(FILTER_STORAGE_KEY, "ep1,gone");

    await mount();

    expect(mocks.postApiEndpointStatusCount).toHaveBeenLastCalledWith(["ep1"]);
    expect(captured.checked).toEqual(["ep1"]);
    expect(window.localStorage.getItem(FILTER_STORAGE_KEY)).toBe("ep1");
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
    mocks.getAlertRulesFiring.mockResolvedValue(["ep2"]);
    await mount();
    await waitFor(() =>
      expect(nameCell("ep2").queryByText("Firing")).toBeTruthy(),
    );

    expect(nameCell("ep1").queryByText("Firing")).toBeNull();
    expect(nameCell("ep3").queryByText("Firing")).toBeNull();
  });

  it("shows the list without markers when the firing lookup fails", async () => {
    window.localStorage.clear();
    mocks.getAlertRulesFiring.mockRejectedValue(new Error("boom"));
    await mount();
    await waitFor(() =>
      expect(mocks.getAlertRulesFiring).toHaveBeenCalledTimes(1),
    );

    expect(rowIds()).toEqual(["ep1", "ep2", "ep3"]);
    for (const id of ["ep1", "ep2", "ep3"]) {
      const cell = nameCell(id);
      expect(cell.getByText(id)).toBeTruthy();
      expect(cell.queryByText("Firing")).toBeNull();
    }
  });
});
