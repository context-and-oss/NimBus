import { describe, it, expect, afterEach, beforeEach, vi } from "vitest";
import {
  render,
  screen,
  cleanup,
  fireEvent,
  waitFor,
  within,
} from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import DataTable from "./data-table-new";
import type { ITableHeadCell, ITableRow } from "./types";

// DataTable uses react-router for row-level navigation when `route` is set,
// so wrap everything in a MemoryRouter. No-op the toast provider since the
// table reads from it for action feedback.
vi.mock("components/ui/toast", () => ({
  useToast: () => ({ addToast: () => {} }),
}));

// Spy on useNavigate so row-click navigation is observable; everything else
// (MemoryRouter included) stays real.
const navigateSpy = vi.fn();
vi.mock("react-router-dom", async (importOriginal) => {
  const actual = await importOriginal<typeof import("react-router-dom")>();
  return { ...actual, useNavigate: () => navigateSpy };
});

const headCells: ITableHeadCell[] = [
  { id: "name", label: "Name", numeric: false },
  { id: "count", label: "Count", numeric: true },
];

const makeRow = (id: string, name: string, count: number): ITableRow => ({
  id,
  data: new Map([
    ["name", { value: name, searchValue: name }],
    ["count", { value: count, searchValue: count }],
  ]),
});

const renderTable = (ui: React.ReactElement) =>
  render(<MemoryRouter>{ui}</MemoryRouter>);

afterEach(() => cleanup());

describe("DataTable (smoke)", () => {
  it("renders header labels for all configured columns", () => {
    renderTable(<DataTable headCells={headCells} rows={[]} />);
    expect(screen.getByText("Name")).toBeDefined();
    expect(screen.getByText("Count")).toBeDefined();
  });

  it("renders row cell values from the per-row data map", () => {
    const rows = [makeRow("r1", "alpha", 42), makeRow("r2", "beta", 7)];
    renderTable(<DataTable headCells={headCells} rows={rows} />);

    expect(screen.getByText("alpha")).toBeDefined();
    expect(screen.getByText("beta")).toBeDefined();
    expect(screen.getByText("42")).toBeDefined();
    expect(screen.getByText("7")).toBeDefined();
  });

  it("renders without crashing when rows is empty", () => {
    renderTable(<DataTable headCells={headCells} rows={[]} />);
    // Header still renders; body is empty — the noDataMessage default is
    // "No data" but the exact wording isn't part of this smoke contract.
    expect(screen.getByText("Name")).toBeDefined();
  });
});

// ---------------------------------------------------------------------------
// Row navigation (ported from DIS 5adc92b7) — plain click navigates in place;
// Ctrl/Cmd-click and middle-click open the row's route in a new tab.
// ---------------------------------------------------------------------------
describe("DataTable row navigation", () => {
  const ROUTE = "/Message/Index/Bob/event-1/0";

  const routedRows: ITableRow[] = [
    {
      id: "row-1",
      route: ROUTE,
      data: new Map([
        ["name", { value: "AliceSaidHello", searchValue: "AliceSaidHello" }],
        ["count", { value: 1, searchValue: 1 }],
      ]),
    },
  ];

  let openedTab: { opener: unknown };

  beforeEach(() => {
    navigateSpy.mockReset();
    openedTab = { opener: {} };
    vi.stubGlobal(
      "open",
      vi.fn(() => openedTab),
    );
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  function getRow(): HTMLElement {
    renderTable(
      <DataTable headCells={headCells} rows={routedRows} withToolbar={false} />,
    );
    return screen.getByText("AliceSaidHello").closest("tr") as HTMLElement;
  }

  function auxClick(row: HTMLElement, button: number) {
    fireEvent(
      row,
      new MouseEvent("auxclick", { bubbles: true, cancelable: true, button }),
    );
  }

  it("navigates in the same tab on a plain click", () => {
    const row = getRow();

    fireEvent.click(row);

    expect(navigateSpy).toHaveBeenCalledWith(ROUTE);
    expect(window.open).not.toHaveBeenCalled();
  });

  it("opens a new tab on Ctrl+click and nulls the opener", () => {
    const row = getRow();

    fireEvent.click(row, { ctrlKey: true });

    expect(window.open).toHaveBeenCalledWith(ROUTE, "_blank");
    expect(openedTab.opener).toBeNull();
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it("opens a new tab on Cmd+click (metaKey)", () => {
    const row = getRow();

    fireEvent.click(row, { metaKey: true });

    expect(window.open).toHaveBeenCalledWith(ROUTE, "_blank");
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it("opens a new tab on middle-click", () => {
    const row = getRow();

    auxClick(row, 1);

    expect(window.open).toHaveBeenCalledWith(ROUTE, "_blank");
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it("ignores a right-button auxclick (button 2)", () => {
    const row = getRow();

    auxClick(row, 2);

    expect(window.open).not.toHaveBeenCalled();
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it("calls row.onClick on plain click while Ctrl-click still opens route in a new tab", () => {
    const onRowClick = vi.fn();
    const clickableRow: ITableRow = {
      ...makeRow("r1", "alpha", 1),
      route: ROUTE,
      onClick: onRowClick,
    };
    cleanup();
    renderTable(<DataTable headCells={headCells} rows={[clickableRow]} />);
    const row = screen.getByText("alpha").closest("tr")!;

    fireEvent.click(row);
    expect(onRowClick).toHaveBeenCalledWith(clickableRow);
    expect(navigateSpy).not.toHaveBeenCalled();

    fireEvent.click(row, { ctrlKey: true });
    expect(window.open).toHaveBeenCalledWith(ROUTE, "_blank");
  });
});

describe("DataTable row actions menu", () => {
  beforeEach(() => navigateSpy.mockReset());
  const actionRows = (onResubmit: () => boolean): ITableRow[] => [
    {
      ...makeRow("r1", "failed-row", 1),
      route: "/rows/r1",
      bodyActions: [
        {
          name: "Resubmit",
          description: "Send the message again",
          onClick: onResubmit,
        },
        { name: "Skip", onClick: () => false },
      ],
    },
    { ...makeRow("r2", "completed-row", 2), route: "/rows/r2" },
  ];

  it("shows a single ellipsis trigger only on rows that have actions", () => {
    renderTable(
      <DataTable
        headCells={headCells}
        rows={actionRows(() => false)}
        rowActions="menu"
      />,
    );

    expect(screen.getAllByRole("button", { name: "Actions" })).toHaveLength(1);
    expect(screen.queryByRole("button", { name: "Resubmit" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Skip" })).toBeNull();
  });

  it("opens a dropdown listing the actions and runs the chosen one", () => {
    const onResubmit = vi.fn(() => false);
    renderTable(
      <DataTable
        headCells={headCells}
        rows={actionRows(onResubmit)}
        rowActions="menu"
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Actions" }));
    const menu = screen.getByRole("menu");
    expect(screen.queryByRole("dialog")).toBeNull();
    // Compact menu: the description is a tooltip, not inline text.
    expect(menu.textContent).not.toContain("Send the message again");
    expect(
      screen.getByRole("menuitem", { name: "Resubmit" }).getAttribute("title"),
    ).toBe("Send the message again");
    expect(screen.getByRole("menuitem", { name: "Skip" })).toBeDefined();

    fireEvent.click(screen.getByRole("menuitem", { name: /Resubmit/ }));

    expect(onResubmit).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("menu")).toBeNull();
    // Choosing an action must not also navigate the row.
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it("keeps inline buttons by default", () => {
    renderTable(
      <DataTable headCells={headCells} rows={actionRows(() => false)} />,
    );

    expect(screen.queryByRole("button", { name: "Actions" })).toBeNull();
    expect(screen.getByRole("button", { name: "Resubmit" })).toBeDefined();
  });

  it("disables headActions with tooltip when disabledReason returns a message", () => {
    const onBulk = vi.fn(() => false);
    renderTable(
      <DataTable
        headCells={headCells}
        rows={actionRows(() => false)}
        withCheckboxes={true}
        rowActions="menu"
        headActions={[
          {
            name: "Resubmit",
            disabledReason: (selected) =>
              selected.every((r) => r.id === "r1")
                ? "Requires Contributor access on the selected endpoints"
                : undefined,
            onClick: onBulk,
          },
        ]}
      />,
    );

    const checkboxes = screen.getAllByRole("checkbox");
    fireEvent.click(checkboxes[1]); // select r1 only
    const btn = screen.getByRole("button", {
      name: "Resubmit",
    }) as HTMLButtonElement;
    expect(btn.disabled).toBe(true);
    expect(btn.getAttribute("title")).toBe(
      "Requires Contributor access on the selected endpoints",
    );
    fireEvent.click(btn);
    expect(onBulk).not.toHaveBeenCalled();
  });
});

// Characterizes the @tanstack/react-table behaviors the table relies on, so a
// library upgrade that changes sorting, filtering, paging or selection fails here.
describe("DataTable (table behavior)", () => {
  const rows = (): ITableRow[] => [
    makeRow("a", "item 10", 3),
    makeRow("b", "item 2", 1),
    makeRow("c", "other", 2),
  ];

  const bodyRows = () => screen.getAllByRole("row").slice(1);
  const firstCellText = (cellIndex = 0) =>
    bodyRows().map((r) => within(r).getAllByRole("cell")[cellIndex].textContent);

  it("sorts text columns ascending first, then descending", () => {
    const words = [
      makeRow("a", "beta", 1),
      makeRow("b", "alpha", 2),
      makeRow("c", "gamma", 3),
    ];
    renderTable(<DataTable headCells={headCells} rows={words} />);

    fireEvent.click(screen.getByRole("columnheader", { name: /Name/ }));
    expect(firstCellText()).toEqual(["alpha", "beta", "gamma"]);

    fireEvent.click(screen.getByRole("columnheader", { name: /Name/ }));
    expect(firstCellText()).toEqual(["gamma", "beta", "alpha"]);
  });

  // react-table 8 chose the automatic sort function from the rows after the
  // tenth (a slice(10) bug), so tables of up to ten rows compared text with `<`
  // and put "item 10" before "item 2". From 9 it samples the first ten rows.
  it("sorts text with numbers in natural order, even in short tables", () => {
    renderTable(<DataTable headCells={headCells} rows={rows()} />);

    fireEvent.click(screen.getByRole("columnheader", { name: /Name/ }));
    expect(firstCellText()).toEqual(["item 2", "item 10", "other"]);
  });

  it("sorts number columns descending first", () => {
    renderTable(<DataTable headCells={headCells} rows={rows()} />);

    fireEvent.click(screen.getByRole("columnheader", { name: /Count/ }));
    expect(firstCellText()).toEqual(["item 10", "other", "item 2"]);
  });

  it("filters rows from the search box across cells", () => {
    renderTable(<DataTable headCells={headCells} rows={rows()} />);

    fireEvent.change(screen.getByPlaceholderText("Search..."), {
      target: { value: "OTH" },
    });
    expect(firstCellText()).toEqual(["other"]);
  });

  it("pages rows and reports the visible range", () => {
    renderTable(
      <DataTable headCells={headCells} rows={rows()} dataRowsPerPage={2} />,
    );

    expect(bodyRows()).toHaveLength(2);
    expect(screen.getByText(/Showing 1 to 2 of 3 results/)).toBeDefined();
    expect(screen.getByText(/Page 1 of 2/)).toBeDefined();

    fireEvent.click(screen.getByRole("button", { name: "Next" }));

    expect(bodyRows()).toHaveLength(1);
    expect(screen.getByText(/Showing 3 to 3 of 3 results/)).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement).disabled,
    ).toBe(true);
  });

  it("shows select-all as indeterminate only while some, not all, rows are selected", () => {
    renderTable(<DataTable headCells={headCells} rows={rows()} withCheckboxes />);
    const selectAll = () =>
      screen.getByRole("checkbox", { name: "Select all" }) as HTMLInputElement;
    const rowBoxes = () =>
      screen.getAllByRole("checkbox", { name: "Select row" }) as HTMLInputElement[];

    fireEvent.click(rowBoxes()[0]);
    expect(selectAll().checked).toBe(false);
    expect(selectAll().indeterminate).toBe(true);

    fireEvent.click(selectAll());
    expect(rowBoxes().every((b) => b.checked)).toBe(true);
    expect(selectAll().checked).toBe(true);
    expect(selectAll().indeterminate).toBe(false);
  });

  it("selects only the clicked row on Shift+click, not a range", () => {
    renderTable(<DataTable headCells={headCells} rows={rows()} withCheckboxes />);
    const rowBoxes = () =>
      screen.getAllByRole("checkbox", { name: "Select row" }) as HTMLInputElement[];

    fireEvent.click(rowBoxes()[0]);
    fireEvent.click(rowBoxes()[2], { shiftKey: true });

    expect(rowBoxes().map((b) => b.checked)).toEqual([true, false, true]);
  });

  it("passes the selected rows to a head action and clears the selection", () => {
    const onBulk = vi.fn((_selected: ITableRow[]) => true);
    const withActions = rows().map((r) => ({
      ...r,
      bodyActions: [{ name: "Skip", onClick: () => false }],
    }));
    renderTable(
      <DataTable
        headCells={headCells}
        rows={withActions}
        withCheckboxes
        headActions={[{ name: "Skip selected", onClick: onBulk }]}
      />,
    );
    const rowBoxes = () =>
      screen.getAllByRole("checkbox", { name: "Select row" }) as HTMLInputElement[];

    fireEvent.click(rowBoxes()[0]);
    fireEvent.click(rowBoxes()[2]);
    fireEvent.click(screen.getByRole("button", { name: "Skip selected" }));

    expect(onBulk).toHaveBeenCalledTimes(1);
    expect(onBulk.mock.calls[0][0].map((r) => r.id)).toEqual(["a", "c"]);
    expect(rowBoxes().some((b) => b.checked)).toBe(false);
  });

  it("shows truthful page labels and scope note in opt-in serverPaging mode", () => {
    const page1 = [makeRow("r1", "one", 1), makeRow("r2", "two", 2)];
    const page2 = [makeRow("r3", "three", 3)];
    const onNext = vi.fn();
    const onPrevious = vi.fn();

    const { rerender } = renderTable(
      <DataTable
        headCells={headCells}
        rows={page1}
        serverPaging={{
          pageIndex: 0,
          pageCount: 1,
          hasMore: true,
          canPrevious: false,
          canNext: true,
          rangeStart: 1,
          rangeEnd: 2,
          totalLoaded: 2,
          onPrevious,
          onNext,
        }}
      />,
    );

    expect(screen.getByText("Page 1")).toBeDefined();
    expect(screen.queryByText("Page 1 of 1")).toBeNull();
    expect(screen.getByText("Showing 1 to 2")).toBeDefined();
    expect(
      screen.getByText("Sorting and search apply to this page"),
    ).toBeDefined();

    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(onNext).toHaveBeenCalledTimes(1);

    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={page2}
          serverPaging={{
            pageIndex: 1,
            pageCount: 2,
            hasMore: false,
            canPrevious: true,
            canNext: false,
            rangeStart: 3,
            rangeEnd: 3,
            totalLoaded: 3,
            onPrevious,
            onNext,
          }}
        />
      </MemoryRouter>,
    );

    expect(firstCellText()).toEqual(["three"]);
    expect(screen.getByText("Page 2 of 2")).toBeDefined();
    expect(screen.getByText("Showing 3 to 3 of 3 results")).toBeDefined();
    expect(
      (screen.getByRole("button", { name: "Next" }) as HTMLButtonElement).disabled,
    ).toBe(true);
    expect(
      (screen.getByRole("button", { name: "Previous" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);
  });

  it("hides the page-scope note in serverPaging mode when only one page exists", () => {
    renderTable(
      <DataTable
        headCells={headCells}
        rows={[makeRow("r1", "one", 1)]}
        serverPaging={{
          pageIndex: 0,
          pageCount: 1,
          hasMore: false,
          canPrevious: false,
          canNext: false,
          rangeStart: 1,
          rangeEnd: 1,
          totalLoaded: 1,
          onPrevious: vi.fn(),
          onNext: vi.fn(),
        }}
      />,
    );

    expect(screen.getByText("Page 1 of 1")).toBeDefined();
    expect(
      screen.queryByText("Sorting and search apply to this page"),
    ).toBeNull();
  });

  it("counts filtered rows consistently with the table for a whitespace-only search in serverPaging mode", () => {
    renderTable(
      <DataTable
        headCells={headCells}
        rows={[
          makeRow("r1", "with space", 1),
          makeRow("r2", "nospace", 2),
        ]}
        serverPaging={{
          pageIndex: 0,
          pageCount: 1,
          hasMore: true,
          canPrevious: false,
          canNext: true,
          rangeStart: 1,
          rangeEnd: 2,
          totalLoaded: 2,
          onPrevious: vi.fn(),
          onNext: vi.fn(),
        }}
      />,
    );

    fireEvent.change(screen.getByPlaceholderText("Search..."), {
      target: { value: " " },
    });

    expect(firstCellText()).toEqual(["with space"]);
    expect(screen.getByText("Showing 1 matching of 2 on this page")).toBeDefined();
  });

  it("links the scope note with aria-describedby, announces pages politely, and restores focus after loading", () => {
    const page1 = [makeRow("r1", "one", 1), makeRow("r2", "two", 2)];
    const page2 = [makeRow("r3", "three", 3)];
    const onNext = vi.fn();
    const onPrevious = vi.fn();

    const { rerender } = renderTable(
      <DataTable
        headCells={headCells}
        rows={page1}
        isLoading={false}
        serverPaging={{
          pageIndex: 0,
          pageCount: 1,
          hasLoaded: true,
          hasMore: true,
          canPrevious: false,
          canNext: true,
          rangeStart: 1,
          rangeEnd: 2,
          totalLoaded: 2,
          onPrevious,
          onNext,
        }}
      />,
    );

    const searchInput = screen.getByPlaceholderText("Search...");
    const note = screen.getByText("Sorting and search apply to this page");
    expect(note.id).toBeTruthy();
    expect(searchInput.getAttribute("aria-describedby")).toBe(note.id);
    expect(screen.getByText("Page 1").getAttribute("aria-live")).toBe("polite");

    const nextBtn = screen.getByRole("button", { name: "Next" });
    nextBtn.focus();
    fireEvent.click(nextBtn);

    // Loading disables Next (simulating browser focus drop to body).
    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={page1}
          isLoading={true}
          serverPaging={{
            pageIndex: 0,
            pageCount: 1,
            hasLoaded: true,
            hasMore: true,
            canPrevious: false,
            canNext: true,
            rangeStart: 1,
            rangeEnd: 2,
            totalLoaded: 2,
            onPrevious,
            onNext,
          }}
        />
      </MemoryRouter>,
    );
    expect(screen.getByText("Loading…")).toBeDefined();
    expect(screen.queryByText(/Showing /)).toBeNull();
    (document.activeElement as HTMLElement | null)?.blur?.();

    // Final page arrives: Next is disabled, so focus moves to Previous instead of staying on body.
    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={page2}
          isLoading={false}
          serverPaging={{
            pageIndex: 1,
            pageCount: 2,
            hasLoaded: true,
            hasMore: false,
            canPrevious: true,
            canNext: false,
            rangeStart: 3,
            rangeEnd: 3,
            totalLoaded: 3,
            onPrevious,
            onNext,
          }}
        />
      </MemoryRouter>,
    );
    expect(document.activeElement).toBe(
      screen.getByRole("button", { name: "Previous" }),
    );
  });

  it("moves focus to the page status label when both paging buttons become disabled after loading", () => {
    const page1 = [makeRow("r1", "one", 1), makeRow("r2", "two", 2)];
    const onNext = vi.fn();
    const onPrevious = vi.fn();

    const { rerender } = renderTable(
      <DataTable
        headCells={headCells}
        rows={page1}
        isLoading={false}
        serverPaging={{
          pageIndex: 0,
          pageCount: 1,
          hasLoaded: true,
          hasMore: true,
          canPrevious: false,
          canNext: true,
          rangeStart: 1,
          rangeEnd: 2,
          totalLoaded: 2,
          onPrevious,
          onNext,
        }}
      />,
    );

    const nextBtn = screen.getByRole("button", { name: "Next" });
    nextBtn.focus();
    fireEvent.click(nextBtn);

    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={page1}
          isLoading={true}
          serverPaging={{
            pageIndex: 0,
            pageCount: 1,
            hasLoaded: true,
            hasMore: true,
            canPrevious: false,
            canNext: true,
            rangeStart: 1,
            rangeEnd: 2,
            totalLoaded: 2,
            onPrevious,
            onNext,
          }}
        />
      </MemoryRouter>,
    );
    (document.activeElement as HTMLElement | null)?.blur?.();

    // Terminal empty response leaves page 1 as the only page: both Previous and Next are disabled.
    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={page1}
          isLoading={false}
          serverPaging={{
            pageIndex: 0,
            pageCount: 1,
            hasLoaded: true,
            hasMore: false,
            canPrevious: false,
            canNext: false,
            rangeStart: 1,
            rangeEnd: 2,
            totalLoaded: 2,
            onPrevious,
            onNext,
          }}
        />
      </MemoryRouter>,
    );
    expect(document.activeElement).toBe(screen.getByText("Page 1 of 1"));
  });

  it("keeps standard client-side hasMoreRows behavior when serverPaging is omitted", () => {
    const initial = [makeRow("r1", "one", 1)];
    const more = [makeRow("r2", "two", 2), makeRow("r3", "three", 3)];
    const onPageChange = vi.fn();

    const { rerender } = renderTable(
      <DataTable
        headCells={headCells}
        rows={initial}
        dataRowsPerPage={2}
        hasMoreRows={true}
        onPageChange={onPageChange}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(onPageChange).toHaveBeenCalledTimes(1);

    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={[...initial, ...more]}
          dataRowsPerPage={2}
          hasMoreRows={false}
          onPageChange={onPageChange}
        />
      </MemoryRouter>,
    );

    expect(firstCellText()).toEqual(["one", "two"]);
    expect(screen.getByText(/Page 1 of 2/)).toBeDefined();
  });

  it("returns to page 1 when sorting from page 2", async () => {
    renderTable(
      <DataTable headCells={headCells} rows={rows()} dataRowsPerPage={2} />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(screen.getByText(/Page 2 of 2/)).toBeDefined();

    fireEvent.click(screen.getByRole("columnheader", { name: /Name/ }));
    await waitFor(() => expect(screen.getByText(/Page 1 of 2/)).toBeDefined());
  });

  it("does not unexpectedly advance to page 2 when rows grow after a failed Next without isLoading", () => {
    const initial = [makeRow("r1", "one", 1), makeRow("r2", "two", 2)];
    const revealedByUnfilter = [
      ...initial,
      makeRow("r3", "three", 3),
    ];
    const onPageChange = vi.fn();

    const { rerender } = renderTable(
      <DataTable
        headCells={headCells}
        rows={initial}
        dataRowsPerPage={2}
        hasMoreRows={true}
        isLoading={false}
        onPageChange={onPageChange}
      />,
    );

    // Next fails silently without toggling isLoading (as Endpoint Events does).
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(onPageChange).toHaveBeenCalledTimes(1);

    // Later, a client-side filter is removed, exposing row 3.
    rerender(
      <MemoryRouter>
        <DataTable
          headCells={headCells}
          rows={revealedByUnfilter}
          dataRowsPerPage={2}
          hasMoreRows={true}
          isLoading={false}
          onPageChange={onPageChange}
        />
      </MemoryRouter>,
    );

    expect(screen.getByText(/Page 1 of 2/)).toBeDefined();
  });
});
