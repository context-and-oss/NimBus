import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useState } from "react";
import { MemoryRouter } from "react-router-dom";
import LightDataTable from "./light-table";
import type { ITableHeadCell, ITableRow } from "./types";

const HEAD_CELLS: ITableHeadCell[] = [
  { id: "name", label: "Name", numeric: false },
  { id: "failed", label: "Failed", numeric: true },
];

const makeRow = (id: string, failed: number): ITableRow => ({
  id,
  route: `/Endpoints/Details/${id}`,
  data: new Map([
    ["name", { value: id, searchValue: id }],
    ["failed", { value: failed, searchValue: failed }],
  ]),
});

afterEach(() => cleanup());

describe("LightDataTable", () => {
  it("sorts columns ascending/descending and filters by search text", () => {
    const rows = [makeRow("Billing", 2), makeRow("Analytics", 10), makeRow("Crm", 0)];
    render(
      <MemoryRouter>
        <LightDataTable headCells={HEAD_CELLS} rows={rows} orderBy="name" />
      </MemoryRouter>,
    );

    const renderedNames = () =>
      screen
        .getAllByRole("row")
        .slice(1)
        .map((r) => r.cells[0].textContent);

    expect(renderedNames()).toEqual(["Analytics", "Billing", "Crm"]);

    // Click "Failed" header -> sorts numerically ascending (0, 2, 10)
    fireEvent.click(screen.getByText("Failed"));
    expect(renderedNames()).toEqual(["Crm", "Billing", "Analytics"]);

    // Click "Failed" header again -> sorts numerically descending (10, 2, 0)
    fireEvent.click(screen.getByText("Failed"));
    expect(renderedNames()).toEqual(["Analytics", "Billing", "Crm"]);

    // Search filters rows case-insensitively
    fireEvent.change(screen.getByPlaceholderText("Search..."), {
      target: { value: "bill" },
    });
    expect(renderedNames()).toEqual(["Billing"]);
  });

  it("goes back to the first page when the endpoint selection changes", () => {
    const ids = ["ep0", "ep1", "ep2", "ep3", "ep4", "ep5", "ep6", "ep7"];
    const Selectable = () => {
      const [ticked, setTicked] = useState(ids);
      return (
        <LightDataTable
          headCells={HEAD_CELLS}
          rows={ticked.map((id) => makeRow(id, 0))}
          orderBy="name"
          dataRowsPerPage={2}
          endpointIds={ids}
          checkedEndpointIds={ticked}
          checked={(id, on) =>
            setTicked((now) =>
              on ? [...now, id] : now.filter((other) => other !== id),
            )
          }
        />
      );
    };
    render(
      <MemoryRouter>
        <Selectable />
      </MemoryRouter>,
    );
    const pageLabel = () => screen.getByText(/^Page \d+ of \d+$/).textContent;
    for (let i = 0; i < 3; i++) {
      fireEvent.click(screen.getByRole("button", { name: "Next" }));
    }
    expect(pageLabel()).toBe("Page 4 of 4");

    fireEvent.click(screen.getByRole("button", { name: /Filter Endpoints/i }));
    for (const id of ["ep7", "ep6", "ep5", "ep4"]) {
      fireEvent.click(screen.getByLabelText(id));
    }
    expect(pageLabel()).toBe("Page 1 of 2");

    // No old page number is left behind: a longer list still starts at page 1.
    fireEvent.click(screen.getByLabelText("ep4"));
    fireEvent.click(screen.getByLabelText("ep5"));
    expect(pageLabel()).toBe("Page 1 of 3");
  });

  it("toggles the Filter Endpoints dropdown checkboxes", () => {
    const onCheck = vi.fn();
    render(
      <MemoryRouter>
        <LightDataTable
          headCells={HEAD_CELLS}
          rows={[makeRow("Billing", 0)]}
          endpointIds={["Billing", "Crm"]}
          checkedEndpointIds={["Billing"]}
          checked={onCheck}
        />
      </MemoryRouter>,
    );

    fireEvent.click(screen.getByRole("button", { name: /Filter Endpoints/i }));
    const crmBox = screen.getByLabelText("Crm") as HTMLInputElement;
    expect(crmBox.checked).toBe(false);

    fireEvent.click(crmBox);
    expect(onCheck).toHaveBeenCalledWith("Crm", true);
  });
});
