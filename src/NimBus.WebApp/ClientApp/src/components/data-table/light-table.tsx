import { useMemo, useState } from "react";
import { useNavigate } from "react-router-dom";
import { cn } from "lib/utils";
import { Spinner } from "components/ui/spinner";
import { Button } from "components/ui/button";
import { Input } from "components/ui/input";
import type { ITableHeadCell, ITableRow, SortDirection } from "./types";

interface LightDataTableProps {
  headCells: ITableHeadCell[];
  rows: ITableRow[];
  isLoading?: boolean;
  noDataMessage?: string;
  order?: SortDirection;
  orderBy?: string;
  styles?: React.CSSProperties;
  count?: number;
  endpointIds?: string[];
  checkedEndpointIds?: string[];
  checked?: (name: string, state: boolean) => void;
  dataRowsPerPage?: number;
}

// Reuse the locale rules across all comparisons in the initial name sort.
const nameOrder = new Intl.Collator(undefined, {
  numeric: true,
  sensitivity: "base",
});

function compareValues(a: string | number, b: string | number): number {
  if (typeof a === "number" && typeof b === "number") {
    return a - b;
  }
  return nameOrder.compare(String(a), String(b));
}

function openRowInNewTab(route: string): void {
  const opened = window.open(route, "_blank");
  if (opened) opened.opener = null;
}

function isInteractiveTarget(e: React.MouseEvent): boolean {
  const target = e.target as HTMLElement;
  return !!target.closest(
    'input, button, a, [role="button"], [role="checkbox"]',
  );
}

function SortIcon({ direction }: { direction: false | SortDirection }) {
  if (!direction) {
    return (
      <svg
        className="w-4 h-4 text-muted-foreground"
        fill="none"
        stroke="currentColor"
        viewBox="0 0 24 24"
      >
        <path
          strokeLinecap="round"
          strokeLinejoin="round"
          strokeWidth={2}
          d="M7 16V4m0 0L3 8m4-4l4 4m6 0v12m0 0l4-4m-4 4l-4-4"
        />
      </svg>
    );
  }
  return (
    <svg
      className={cn("w-4 h-4", direction === "asc" ? "rotate-180" : "")}
      fill="none"
      stroke="currentColor"
      viewBox="0 0 24 24"
    >
      <path
        strokeLinecap="round"
        strokeLinejoin="round"
        strokeWidth={2}
        d="M19 9l-7 7-7-7"
      />
    </svg>
  );
}

function EndpointFilter({
  endpointIds,
  checkedEndpointIds,
  checked,
}: {
  endpointIds: string[];
  checkedEndpointIds?: string[];
  checked: (name: string, state: boolean) => void;
}) {
  const [isOpen, setIsOpen] = useState(false);

  return (
    <div className="relative">
      <Button variant="outline" size="sm" onClick={() => setIsOpen(!isOpen)}>
        Filter Endpoints
        <svg
          className="w-4 h-4 ml-1"
          fill="none"
          stroke="currentColor"
          viewBox="0 0 24 24"
        >
          <path
            strokeLinecap="round"
            strokeLinejoin="round"
            strokeWidth={2}
            d="M19 9l-7 7-7-7"
          />
        </svg>
      </Button>
      {isOpen && (
        <div className="absolute right-0 mt-2 w-64 bg-popover text-popover-foreground rounded-lg shadow-lg border border-border z-20 max-h-64 overflow-auto">
          <div className="p-2">
            {endpointIds.map((id) => (
              <label
                key={id}
                className="flex items-center gap-2 px-2 py-1 hover:bg-accent rounded-sm cursor-pointer"
              >
                <input
                  type="checkbox"
                  checked={checkedEndpointIds?.includes(id) ?? false}
                  onChange={(e) => checked(id, e.target.checked)}
                  className="rounded-sm border-input text-primary focus:ring-primary"
                />
                <span className="text-sm truncate">{id}</span>
              </label>
            ))}
          </div>
        </div>
      )}
    </div>
  );
}

/**
 * Lightweight zero-dependency table matching DataTable's visual presentation,
 * sorting, search, pagination, and endpoint filter dropdown without pulling
 * `@tanstack/react-table` into the initial entry chunk.
 */
export default function LightDataTable({
  headCells,
  rows,
  isLoading = false,
  noDataMessage = "No data available",
  order = "asc",
  orderBy = "",
  styles,
  count,
  endpointIds,
  checkedEndpointIds,
  checked,
  dataRowsPerPage = 20,
}: LightDataTableProps) {
  const navigate = useNavigate();
  const [sortCol, setSortCol] = useState<string>(orderBy);
  const [sortDir, setSortDir] = useState<SortDirection>(order);
  const [globalFilter, setGlobalFilter] = useState("");
  const [pageIndex, setPageIndex] = useState(0);

  const toggleSort = (colId: string) => {
    if (sortCol !== colId) {
      setSortCol(colId);
      setSortDir("asc");
    } else if (sortDir === "asc") {
      setSortDir("desc");
    } else {
      setSortCol("");
    }
    setPageIndex(0);
  };

  const filteredAndSorted = useMemo(() => {
    const query = globalFilter.trim().toLowerCase();
    const filtered = query
      ? rows.filter((row) => {
          for (const cell of row.data.values()) {
            if (cell.searchValue.toString().toLowerCase().includes(query)) {
              return true;
            }
          }
          return false;
        })
      : rows;

    if (!sortCol) return filtered;

    const dir = sortDir === "desc" ? -1 : 1;
    return [...filtered].sort((a, b) => {
      const av = a.data.get(sortCol)?.searchValue ?? "";
      const bv = b.data.get(sortCol)?.searchValue ?? "";
      return compareValues(av, bv) * dir;
    });
  }, [rows, globalFilter, sortCol, sortDir]);

  const pageCount = Math.max(
    1,
    Math.ceil(filteredAndSorted.length / dataRowsPerPage),
  );
  const safePageIndex = Math.min(pageIndex, pageCount - 1);
  const pageRows = useMemo(
    () =>
      filteredAndSorted.slice(
        safePageIndex * dataRowsPerPage,
        (safePageIndex + 1) * dataRowsPerPage,
      ),
    [filteredAndSorted, safePageIndex, dataRowsPerPage],
  );

  const handleRowClick = (e: React.MouseEvent, rowData: ITableRow) => {
    if (isInteractiveTarget(e)) return;
    if ((e.ctrlKey || e.metaKey) && rowData.route) {
      openRowInNewTab(rowData.route);
      return;
    }
    if (rowData.onClick) {
      rowData.onClick(rowData);
      return;
    }
    if (rowData.route) navigate(rowData.route);
  };

  const handleRowAuxClick = (e: React.MouseEvent, rowData: ITableRow) => {
    if (!rowData.route || e.button !== 1 || isInteractiveTarget(e)) return;
    e.preventDefault();
    openRowInNewTab(rowData.route);
  };

  return (
    <div className="w-full" style={styles}>
      <div className="flex items-center justify-between px-4 py-3">
        <div className="w-1/2">
          <Input
            type="text"
            placeholder="Search..."
            value={globalFilter}
            onChange={(e) => {
              setGlobalFilter(e.target.value);
              setPageIndex(0);
            }}
            leftElement={
              <svg
                className="w-4 h-4"
                fill="none"
                stroke="currentColor"
                viewBox="0 0 24 24"
              >
                <path
                  strokeLinecap="round"
                  strokeLinejoin="round"
                  strokeWidth={2}
                  d="M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z"
                />
              </svg>
            }
          />
        </div>
        {endpointIds && checked && (
          <EndpointFilter
            endpointIds={endpointIds}
            checkedEndpointIds={checkedEndpointIds}
            checked={(id, state) => {
              checked(id, state);
              setPageIndex(0);
            }}
          />
        )}
      </div>

      <div className="overflow-auto bg-card border border-border rounded-nb-md">
        <table className="w-full text-[13px]">
          <thead className="bg-muted sticky top-0 z-10 border-b border-border">
            <tr>
              {headCells.map((cell) => {
                const dir = sortCol === cell.id ? sortDir : false;
                return (
                  <th
                    key={cell.id}
                    className={cn(
                      "px-3.5 py-3 text-left font-semibold text-muted-foreground",
                      "text-[11px] uppercase tracking-[0.06em] whitespace-nowrap",
                      "bg-muted border-b border-border",
                      "cursor-pointer select-none hover:text-foreground",
                    )}
                    style={cell.width ? { width: cell.width } : undefined}
                    onClick={() => toggleSort(cell.id)}
                  >
                    <div className="flex items-center gap-1">
                      {cell.label}
                      <SortIcon direction={dir} />
                    </div>
                  </th>
                );
              })}
            </tr>
          </thead>
          <tbody className="divide-y divide-border">
            {isLoading ? (
              <tr>
                <td colSpan={headCells.length} className="py-8">
                  <div className="flex justify-center">
                    <Spinner size="lg" />
                  </div>
                </td>
              </tr>
            ) : pageRows.length === 0 ? (
              <tr>
                <td
                  colSpan={headCells.length}
                  className="px-4 py-8 text-muted-foreground"
                >
                  {noDataMessage}
                </td>
              </tr>
            ) : (
              pageRows.map((rowData) => {
                const clickable = Boolean(rowData.onClick || rowData.route);
                return (
                  <tr
                    key={rowData.id}
                    className={cn(
                      "group hover:bg-primary-tint dark:hover:bg-primary/15 transition-colors",
                      rowData.tone === "reported" &&
                        "bg-green-50/60 dark:bg-green-900/15",
                      clickable && "cursor-pointer",
                    )}
                    onClick={
                      clickable ? (e) => handleRowClick(e, rowData) : undefined
                    }
                    onAuxClick={
                      rowData.route
                        ? (e) => handleRowAuxClick(e, rowData)
                        : undefined
                    }
                    title={rowData.hoverText}
                  >
                    {headCells.map((cell) => (
                      <td
                        key={cell.id}
                        className="px-3.5 py-2.5 border-b border-border text-foreground tabular-nums"
                      >
                        {rowData.data.get(cell.id)?.value ?? ""}
                      </td>
                    ))}
                  </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>

      <div className="flex items-center justify-between px-4 py-3 border-t border-border">
        <div className="text-sm text-muted-foreground">
          {filteredAndSorted.length > 0 && (
            <>
              Showing {safePageIndex * dataRowsPerPage + 1} to{" "}
              {Math.min(
                (safePageIndex + 1) * dataRowsPerPage,
                filteredAndSorted.length,
              )}{" "}
              of {count ?? filteredAndSorted.length} results
            </>
          )}
        </div>
        <div className="flex items-center gap-2">
          <Button
            variant="outline"
            size="sm"
            onClick={() => setPageIndex((p) => Math.max(0, p - 1))}
            disabled={safePageIndex <= 0}
          >
            Previous
          </Button>
          <span className="text-sm text-muted-foreground">
            Page {safePageIndex + 1} of {pageCount}
          </span>
          <Button
            variant="outline"
            size="sm"
            onClick={() => setPageIndex((p) => Math.min(pageCount - 1, p + 1))}
            disabled={safePageIndex >= pageCount - 1}
          >
            Next
          </Button>
        </div>
      </div>
    </div>
  );
}
