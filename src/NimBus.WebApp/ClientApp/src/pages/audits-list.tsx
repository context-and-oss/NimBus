import { useState, useCallback, useMemo } from "react";
import * as api from "api-client";
import { formatMoment } from "functions/endpoint.functions";
import DataTable, { ITableRow, ITableHeadCell } from "components/data-table";
import Page from "components/page";
import { SettingsLink } from "components/settings/settings-link";
import { useAccess } from "hooks/use-access";
import TruncatedGuid from "components/common/truncated-guid";
import { Badge } from "components/ui/badge";
import { notifyInfo } from "functions/notifications.functions";
import AuditFilterBar, {
  EMPTY_AUDIT_FILTER,
  type AuditFilterValues,
  toAuditSearchFilter,
} from "components/audits/audit-filter-bar";
import { useUrlFilters } from "hooks/use-url-filters";
import { useServerPagedList } from "hooks/use-server-paged-list";
import { formatAuditType } from "functions/audit.functions";

enum Column {
  createdAt = "createdAt",
  auditType = "auditType",
  auditorName = "auditorName",
  eventId = "eventId",
  eventTypeId = "eventTypeId",
  endpointId = "endpointId",
  data = "data",
}

const headCells: ITableHeadCell[] = [
  { id: Column.createdAt, label: "Timestamp", numeric: false },
  { id: Column.auditType, label: "Action", numeric: false },
  { id: Column.auditorName, label: "Auditor", numeric: false },
  { id: Column.eventId, label: "Event ID", numeric: false },
  { id: Column.eventTypeId, label: "Event Type", numeric: false },
  { id: Column.endpointId, label: "Endpoint", numeric: false },
  {
    id: Column.data,
    label: "Detail",
    numeric: false,
    info: "Structured context recorded with the action (click to copy)",
  },
];

// The audit row records *which* operation ran inside `data` (subscription admin
// writes `{ topicName, subscriptionName, action }`). Without it every operator
// action on the log reads as a bare category — a purge is indistinguishable from
// a detached rule.
function copyAuditData(data: string) {
  navigator.clipboard
    ?.writeText(data)
    .then(() => notifyInfo("Audit detail copied to clipboard"))
    .catch(() => {
      /* clipboard unavailable — ignore */
    });
}

function mapAuditToRow(entry: api.AuditEntry): ITableRow {
  const createdSortValue = entry.createdAt?.valueOf() ?? 0;
  const endpointId = entry.endpointId ?? "";
  const route = endpointId && entry.eventId
    ? `/Message/Index/${endpointId}/${entry.eventId}/0`
    : undefined;

  return {
    id: `${entry.eventId}-${entry.createdAt?.toISOString()}`,
    route,
    data: new Map([
      [
        Column.createdAt,
        {
          value: formatMoment(entry.createdAt),
          searchValue: createdSortValue,
        },
      ],
      [
        Column.auditType,
        {
          value: formatAuditType(entry.auditType),
          searchValue: entry.auditType ?? "",
        },
      ],
      [
        Column.auditorName,
        {
          value: entry.auditorName ?? "-",
          searchValue: entry.auditorName ?? "",
        },
      ],
      [
        Column.eventId,
        {
          value: entry.eventId ? (
            <TruncatedGuid guid={entry.eventId} />
          ) : (
            "-"
          ),
          searchValue: entry.eventId ?? "",
        },
      ],
      [
        Column.eventTypeId,
        {
          value: entry.eventTypeId ?? "-",
          searchValue: entry.eventTypeId ?? "",
        },
      ],
      [
        Column.endpointId,
        {
          value: endpointId || "-",
          searchValue: endpointId,
        },
      ],
      [
        Column.data,
        {
          value: (
            <span className="inline-flex min-w-0 items-center gap-2">
              {entry.accessDenied && (
                <Badge variant="failed" size="sm" withDot={false}>
                  Denied
                </Badge>
              )}
              {entry.data ? (
                <button
                  type="button"
                  onClick={(e) => {
                    e.stopPropagation();
                    copyAuditData(entry.data!);
                  }}
                  title={entry.data}
                  className="max-w-[280px] truncate text-left font-mono text-[11.5px] text-muted-foreground hover:text-foreground"
                >
                  {entry.data}
                </button>
              ) : (
                "-"
              )}
            </span>
          ),
          searchValue: `${entry.accessDenied ? "denied " : ""}${entry.data ?? ""}`,
        },
      ],
    ]),
  };
}

// Page-size options for the Audit Log search. Server clamps to [1, 200].
const PAGE_SIZE_OPTIONS = [25, 50, 100, 200] as const;
const DEFAULT_PAGE_SIZE = 50;

export default function AuditsList() {
  // Only site Owners can change what is recorded.
  const canManageSite = useAccess().access?.canManageAccessControl ?? false;
  // URL is the source of truth for the applied filter; browser Back/forward restores it for free.
  const { applied, applyFilters, resetFilters } =
    useUrlFilters<AuditFilterValues>(EMPTY_AUDIT_FILTER);

  const [pageSize, setPageSize] = useState<number>(DEFAULT_PAGE_SIZE);
  // Bumped on explicit Search with unchanged filters so operators can restart
  // from page 1 (matching MessagesList and giving a clean recovery path from a
  // failed/refused continuation token).
  const [searchNonce, setSearchNonce] = useState(0);

  const apiFilter = useMemo(() => toAuditSearchFilter(applied), [applied]);

  const fetchPage = useCallback(
    async (continuationToken: string | undefined, size: number) => {
      const client = new api.Client(api.CookieAuth());
      const request = new api.AuditSearchRequest();
      request.filter = apiFilter;
      request.continuationToken = continuationToken;
      request.maxItemCount = size;

      const response = await client.postAuditsSearch(request);
      return {
        items: response.audits ?? [],
        continuationToken: response.continuationToken ?? undefined,
      };
    },
    [apiFilter],
  );

  const {
    items: audits,
    loading,
    error,
    serverPaging,
  } = useServerPagedList({
    pageSize,
    fetchPage,
    refreshNonce: searchNonce,
    errorMessage: "Failed to load audit entries. Try again.",
  });

  const rows = useMemo(() => audits.map(mapAuditToRow), [audits]);

  return (
    <Page
      title="Audit Log"
      actions={
        canManageSite ? (
          <SettingsLink to="/Settings/audit">Configure recording</SettingsLink>
        ) : undefined
      }
    >
      <div className="flex flex-col w-full">
        <AuditFilterBar
          value={applied}
          onSearch={(next) => {
            const unchanged = (
              Object.keys(EMPTY_AUDIT_FILTER) as (keyof AuditFilterValues)[]
            ).every((key) => next[key] === applied[key]);
            if (unchanged) setSearchNonce((n) => n + 1);
            else applyFilters(next);
          }}
          onReset={resetFilters}
          isLoading={loading}
        />
        <div className="flex justify-end items-center gap-2 px-2 py-1 text-sm text-muted-foreground">
          <label htmlFor="audits-page-size">Rows per page:</label>
          <select
            id="audits-page-size"
            className="bg-card text-foreground border border-border rounded-sm px-2 py-1"
            value={pageSize}
            onChange={(e) => setPageSize(Number(e.target.value))}
            disabled={loading}
          >
            {PAGE_SIZE_OPTIONS.map((n) => (
              <option key={n} value={n}>
                {n}
              </option>
            ))}
          </select>
        </div>
        {error && (
          <div
            role="alert"
            className="mb-2 bg-status-danger-50 border border-status-danger/30 dark:bg-red-950/30 dark:border-red-900/60 rounded-nb-md px-4 py-2.5 text-sm text-status-danger-ink dark:text-red-200"
          >
            {error}
          </div>
        )}
        <DataTable
          headCells={headCells}
          rows={rows}
          noDataMessage={
            error ? "Could not load audit entries." : "No audit entries found"
          }
          isLoading={loading}
          orderBy={Column.createdAt}
          order="desc"
          dataRowsPerPage={pageSize}
          count={rows.length}
          serverPaging={serverPaging}
        />
      </div>
    </Page>
  );
}
