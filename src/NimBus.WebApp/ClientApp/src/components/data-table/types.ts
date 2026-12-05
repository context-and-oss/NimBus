import type { ReactNode } from "react";

export interface ITableData {
  value: ReactNode;
  searchValue: string | number;
}

export interface ITableBodyAction {
  name: string;
  // Optional one-liner shown under the name when actions are presented in
  // the row actions modal (DataTable rowActions="menu").
  description?: string;
  disabled?: boolean;
  onClick: () => boolean;
}

export interface ITableHeadAction {
  name: string;
  /** Disables the header action statically or for the currently selected rows. */
  disabled?: boolean | ((selectedRows: ITableRow[]) => boolean);
  /** Optional tooltip explaining why the action is disabled (also disables when non-empty). */
  disabledReason?: string | ((selectedRows: ITableRow[]) => string | undefined);
  onClick: (selectedRows: ITableRow[]) => boolean;
}

export interface ITableRow {
  id: string;
  route?: string;
  /** Optional click handler for plain row clicks (Ctrl/Cmd/middle click still opens `route`). */
  onClick?: (row: ITableRow) => void;
  data: Map<string, ITableData>;
  bodyActions?: ITableBodyAction[];
  hoverText?: string;
  // Optional row tint. "reported" gives reported events a subtle green
  // background so they stand out at a glance.
  tone?: "reported";
}

export interface ITableHeadCell {
  id: string;
  label: string;
  numeric: boolean;
  width?: number | string;
  // Optional help text shown via an info icon next to the column label.
  info?: string;
}

export type SortDirection = "asc" | "desc";
