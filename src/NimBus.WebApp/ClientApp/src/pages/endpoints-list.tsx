import * as React from "react";
import { useCallback, useEffect, useMemo, useReducer, useRef } from "react";
import { Tooltip } from "components/ui/tooltip";
import { Badge } from "components/ui/badge";
import { Button } from "components/ui/button";
import { EmptyState } from "components/ui/empty-state";
import {
  EndpointStatus,
  getEndpointStatus,
} from "functions/endpoint.functions";
import { fetchJson, requireList } from "lib/fetch-json";
import {
  consumeBootstrapPrefetch,
  consumeBootstrapPrefetchData,
} from "lib/bootstrap-prefetch";
import { formatRelativeTime } from "lib/relative-time";
import type { EndpointStatusCountSummary } from "lib/failure-counts";
import {
  fetchEndpointStatusCounts,
  getCachedEndpointStatusCounts,
  updateCachedEndpointStatusCount,
} from "lib/endpoint-status-store";
import LightDataTable from "components/data-table/light-table";
import type { ITableRow, ITableHeadCell } from "components/data-table/types";
import Page from "components/page";
import EndpointRowActions from "components/endpoint-list/endpoint-row-actions";
import EndpointStatusIcon from "components/endpoint-list/endpoint-status-icon";

const FILTER_STORAGE_KEY = "endpointFilters";

enum ITableData {
  name = "name",
  failed = "failed",
  deferred = "deferred",
  pending = "pending",
  lastUpdated = "lastUpdated",
  status = "status",
  subscriptionstatus = "subscription",
  actions = "actions",
}

const HEAD_CELLS: ITableHeadCell[] = [
  { id: ITableData.name, label: "Name", numeric: false },
  { id: ITableData.failed, label: "Failed", numeric: true },
  { id: ITableData.deferred, label: "Deferred", numeric: true },
  { id: ITableData.pending, label: "Pending", numeric: true },
  { id: ITableData.lastUpdated, label: "Last updated", numeric: false },
  { id: ITableData.status, label: "Status", numeric: false },
  {
    id: ITableData.actions,
    label: "Actions",
    numeric: false,
    width: "15%",
  },
];

type State = {
  endpointIds: string[];
  // Loaded endpoint statuses keyed by endpoint id. Acts as an accumulating
  // cache so checking/unchecking never refetches a status we already hold.
  statusById: Record<string, EndpointStatusCountSummary>;
  loading: boolean;
  // Neither the statuses nor the endpoint catalog could be read.
  loadFailed: boolean;
  // Raised by "Try again" to run the initial load once more.
  loadAttempt: number;
  // The set of endpoint ids whose checkbox is ticked. Empty means "show all".
  checked: string[];
  // Endpoints with a firing alert rule. Empty when the lookup fails.
  firing: string[];
  firingLoaded: boolean;
};

type Action =
  | {
      type: "initialLoaded";
      endpointIds: string[];
      checked: string[];
      endpoints: EndpointStatusCountSummary[];
    }
  | { type: "loadFailed" }
  | { type: "retryLoad" }
  | {
      type: "checkedUpdated";
      checked: string[];
      endpoints: EndpointStatusCountSummary[];
    }
  | { type: "endpointRefreshed"; endpoint: EndpointStatusCountSummary }
  | { type: "firingLoaded"; firing: string[] }
  | { type: "setLoading"; loading: boolean };

// Immutably merge freshly fetched statuses into an existing id->status map.
function mergeStatuses(
  existing: Record<string, EndpointStatusCountSummary>,
  endpoints: EndpointStatusCountSummary[],
): Record<string, EndpointStatusCountSummary> {
  if (endpoints.length === 0) {
    return existing;
  }
  const next = { ...existing };
  for (const endpoint of endpoints) {
    if (endpoint.endpointId) {
      next[endpoint.endpointId] = endpoint;
    }
  }
  return next;
}

function reducer(state: State, action: Action): State {
  switch (action.type) {
    case "initialLoaded":
      return {
        ...state,
        endpointIds: action.endpointIds,
        checked: action.checked,
        statusById: mergeStatuses(state.statusById, action.endpoints),
        loading: false,
      };
    case "loadFailed":
      return { ...state, loading: false, loadFailed: true };
    case "retryLoad":
      // The Firing lookup usually failed in the same outage, so it runs again too.
      return {
        ...state,
        loading: true,
        loadFailed: false,
        firingLoaded: false,
        loadAttempt: state.loadAttempt + 1,
      };
    case "checkedUpdated":
      return {
        ...state,
        checked: action.checked,
        statusById: mergeStatuses(state.statusById, action.endpoints),
      };
    case "endpointRefreshed":
      return {
        ...state,
        statusById: mergeStatuses(state.statusById, [action.endpoint]),
        loading: false,
      };
    case "firingLoaded":
      return { ...state, firing: action.firing, firingLoaded: true };
    case "setLoading":
      return { ...state, loading: action.loading };
  }
}

function readLegacyFilterCookie(): string | null {
  if (typeof document === "undefined") {
    return null;
  }
  const prefix = `${FILTER_STORAGE_KEY}=`;
  const match = document.cookie
    .split("; ")
    .find((part) => part.startsWith(prefix));
  if (!match) {
    return null;
  }
  try {
    return decodeURIComponent(match.slice(prefix.length));
  } catch {
    return match.slice(prefix.length);
  }
}

function clearLegacyFilterCookie(): void {
  if (typeof document === "undefined") {
    return;
  }
  document.cookie = `${FILTER_STORAGE_KEY}=; path=/; max-age=0; SameSite=Lax`;
}

// Pure read of the persisted filter (localStorage first, falling back to any
// legacy cookie from earlier releases). Does not mutate storage.
function readPersistedFilter(): string[] {
  let raw: string | null;
  try {
    raw = window.localStorage.getItem(FILTER_STORAGE_KEY);
  } catch {
    raw = null;
  }
  if (raw === null) {
    raw = readLegacyFilterCookie();
  }
  if (!raw) {
    return [];
  }
  return raw.split(",").filter((id) => id.length > 0);
}

// One-time migration from the legacy endpointFilters cookie to localStorage.
// Clears the cookie only after localStorage.setItem succeeds so restricted
// storage environments keep their fallback cookie intact.
function migrateLegacyFilterCookie(): void {
  try {
    if (window.localStorage.getItem(FILTER_STORAGE_KEY) !== null) {
      return;
    }
    const legacy = readLegacyFilterCookie();
    if (!legacy) {
      return;
    }
    window.localStorage.setItem(FILTER_STORAGE_KEY, legacy);
    clearLegacyFilterCookie();
  } catch {
    // Keep the legacy cookie when localStorage is unavailable.
  }
}

function persistFilter(checked: string[]): void {
  try {
    if (checked.length === 0) {
      window.localStorage.removeItem(FILTER_STORAGE_KEY);
    } else {
      window.localStorage.setItem(FILTER_STORAGE_KEY, checked.join(","));
    }
    clearLegacyFilterCookie();
  } catch {
    // Leave any fallback cookie untouched when localStorage throws.
  }
}

async function postStatusCounts(
  endpointIds: string[],
): Promise<EndpointStatusCountSummary[]> {
  return requireList(
    await fetchJson<EndpointStatusCountSummary[]>(
      "/api/v1/endpoint/status/count",
      {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(endpointIds),
      },
    ),
  );
}

// The all-endpoints request fails as a whole when one endpoint's counts cannot
// be read, so ask for the selected endpoints on their own before calling them
// unavailable. Endpoints outside the selection get no row here.
async function readSelectedCounts(
  endpointIds: string[],
  selected: string[],
): Promise<EndpointStatusCountSummary[]> {
  if (selected.length > 0) {
    try {
      return await postStatusCounts(selected);
    } catch {
      // Fall through to the unavailable rows.
    }
  }
  return (selected.length > 0 ? selected : endpointIds).map((id) => ({
    endpointId: id,
    storageStatus: "unavailable",
  }));
}

function mapStatusToIcon(status: EndpointStatus): React.JSX.Element {
  return (
    <Tooltip content={status} position="top">
      <EndpointStatusIcon status={status} />
    </Tooltip>
  );
}

function createInitialState(): State {
  const persisted = readPersistedFilter();
  const cached = getCachedEndpointStatusCounts();
  const hydratedFiring = consumeBootstrapPrefetchData<string[]>("firing");
  const firingLoaded = hydratedFiring !== null;
  const initialFiring = Array.isArray(hydratedFiring) ? hydratedFiring : [];
  if (cached) {
    const endpointIds = cached
      .map((c) => c.endpointId)
      .filter((id): id is string => Boolean(id));
    const known = new Set(endpointIds);
    const validChecked = persisted.filter((id) => known.has(id));
    return {
      endpointIds,
      statusById: mergeStatuses({}, cached),
      loading: false,
      loadFailed: false,
      loadAttempt: 0,
      checked: validChecked,
      firing: initialFiring,
      firingLoaded,
    };
  }
  return {
    endpointIds: [],
    statusById: {},
    loading: true,
    loadFailed: false,
    loadAttempt: 0,
    checked: persisted,
    firing: initialFiring,
    firingLoaded,
  };
}

export default function EndpointsList() {
  const [state, dispatch] = useReducer(reducer, undefined, createInitialState);
  const stateRef = useRef<State>(state);

  useEffect(() => {
    stateRef.current = state;
  }, [state]);

  useEffect(() => {
    let cancelled = false;
    migrateLegacyFilterCookie();

    // The Firing markers are a hint: a failed lookup leaves the list without them.
    // Skip when already hydrated synchronously from /prefetch.js.
    if (!stateRef.current.firingLoaded) {
      const prefetchedFiring = consumeBootstrapPrefetch<string[]>("firing");
      (prefetchedFiring ?? fetchJson<string[]>("/api/v1/alert-rules/firing"))
        .then((result) => {
          if (!cancelled) {
            dispatch({
              type: "firingLoaded",
              firing: Array.isArray(result) ? result : [],
            });
          }
        })
        .catch(() => {
          if (!cancelled) {
            dispatch({ type: "firingLoaded", firing: [] });
          }
        });
    }

    // Already hydrated synchronously on initial render from /prefetch.js or cache.
    if (!stateRef.current.loading) {
      return () => {
        cancelled = true;
      };
    }

    async function loadInitial(): Promise<void> {
      const persisted = readPersistedFilter();

      let resolvedIds: string[];
      let endpoints: EndpointStatusCountSummary[] | null = null;
      try {
        // Shares the single-flight GET /api/v1/endpoint/status/count request
        // with the Sidebar and bootstrap prefetch — no GET /endpoints -> POST
        // /status/count waterfall needed.
        endpoints = await fetchEndpointStatusCounts();
        resolvedIds = endpoints
          .map((e) => e.endpointId)
          .filter((id): id is string => Boolean(id));
      } catch {
        try {
          resolvedIds = requireList(
            await fetchJson<string[]>("/api/v1/endpoint/endpoints"),
          );
        } catch {
          // Unknown is not empty: without a catalog no saved filter can be
          // called stale, so leave the filter alone and offer a retry.
          if (!cancelled) {
            dispatch({ type: "loadFailed" });
          }
          return;
        }
      }

      if (cancelled) {
        return;
      }

      // Ignore ids the catalog does not know, otherwise a stale saved filter
      // requests ghost endpoints (and can hide every row). They stay saved: the
      // answer may be incomplete.
      const known = new Set(resolvedIds);
      const validChecked = persisted.filter((id) => known.has(id));

      endpoints ??= await readSelectedCounts(resolvedIds, validChecked);
      if (cancelled) {
        return;
      }

      dispatch({
        type: "initialLoaded",
        endpointIds: resolvedIds,
        checked: validChecked,
        endpoints,
      });
    }

    void loadInitial();

    return () => {
      cancelled = true;
    };
  }, [state.loadAttempt]);

  const handleCheck = useCallback(
    async (endpointId: string, newState: boolean) => {
      const current = stateRef.current;
      // Build the next checked set immutably — never mutate state in place.
      const nextChecked = newState
        ? current.checked.includes(endpointId)
          ? current.checked
          : [...current.checked, endpointId]
        : current.checked.filter((id) => id !== endpointId);

      // No ticked boxes means "show all"; otherwise show only the ticked ones.
      // Fetch only the statuses we don't already have cached — unchecking never
      // discards or refetches statuses that are still on screen.
      const visibleIds =
        nextChecked.length > 0 ? nextChecked : current.endpointIds;
      const missing = visibleIds.filter((id) => !(id in current.statusById));
      let fetched: EndpointStatusCountSummary[] = [];
      if (missing.length > 0) {
        fetched = await postStatusCounts(missing);
      }

      // Saved ids this page does not know are not the user's to untick here, so
      // they stay saved. Removing the last tick means "show all" and clears them too.
      const known = new Set(current.endpointIds);
      const unknown = readPersistedFilter().filter((id) => !known.has(id));
      persistFilter(nextChecked.length > 0 ? [...nextChecked, ...unknown] : []);
      dispatch({
        type: "checkedUpdated",
        checked: nextChecked,
        endpoints: fetched,
      });
    },
    [],
  );

  const stopLoading = useCallback((): void => {
    dispatch({ type: "setLoading", loading: false });
  }, []);

  const startLoading = useCallback((): void => {
    dispatch({ type: "setLoading", loading: true });
  }, []);

  const refreshEndpoint = useCallback(async (endpointId: string) => {
    const endpoint = await fetchJson<EndpointStatusCountSummary>(
      `/api/v1/endpoint/${encodeURIComponent(endpointId)}/status/count`,
    );
    updateCachedEndpointStatusCount(endpoint);
    dispatch({ type: "endpointRefreshed", endpoint });
  }, []);

  const tableData = useMemo<ITableRow[]>(() => {
    // Derive the visible rows from the status cache: the checked endpoints, or
    // the whole list when nothing is checked. Rows are re-sorted by the table.
    const visibleIds =
      state.checked.length > 0 ? state.checked : state.endpointIds;
    const firing = new Set(state.firing);
    return visibleIds
      .map((id) => state.statusById[id])
      .filter(
        (status): status is EndpointStatusCountSummary => status !== undefined,
      )
      .map((endpointStatus) => {
        const endpointId = endpointStatus.endpointId || "";
        const failedEventsCount = endpointStatus.failedCount || 0;
        const deferredEventsCount = endpointStatus.deferredCount || 0;
        const pendingEventsCount = endpointStatus.pendingCount || 0;
        const lastUpdated = formatRelativeTime(endpointStatus.eventTime);
        const endpointStatusValue = getEndpointStatus(endpointStatus);

        return {
          id: endpointStatus.endpointId ?? "",
          route: `/Endpoints/Details/${endpointStatus.endpointId}`,
          data: new Map([
            [
              ITableData.name,
              {
                value: (
                  <span className="inline-flex items-center gap-2">
                    <span className="text-delegate-blue-600 dark:text-delegate-blue-400 font-bold hover:underline">
                      {endpointId}
                    </span>
                    {firing.has(endpointId) && (
                      <Tooltip content="An alert rule is firing" position="top">
                        <Badge variant="error" size="sm">
                          Firing
                        </Badge>
                      </Tooltip>
                    )}
                  </span>
                ),
                searchValue: endpointId,
              },
            ],
            [
              ITableData.failed,
              {
                value: failedEventsCount,
                searchValue: failedEventsCount,
              },
            ],
            [
              ITableData.deferred,
              {
                value: deferredEventsCount,
                searchValue: deferredEventsCount,
              },
            ],
            [
              ITableData.pending,
              {
                value: pendingEventsCount,
                searchValue: pendingEventsCount,
              },
            ],
            [
              ITableData.lastUpdated,
              {
                value: lastUpdated,
                searchValue: lastUpdated,
              },
            ],
            [
              ITableData.status,
              {
                value: mapStatusToIcon(endpointStatusValue),
                searchValue: endpointStatusValue.toString(),
              },
            ],
            [
              ITableData.actions,
              {
                value: (
                  <EndpointRowActions
                    endpointId={endpointId}
                    subscriptionStatus={endpointStatus.subscriptionStatus ?? undefined}
                    failed={failedEventsCount}
                    deferred={deferredEventsCount}
                    pending={pendingEventsCount}
                    storageAvailable={
                      endpointStatus.storageStatus !== "unavailable"
                    }
                    refreshEndpoint={refreshEndpoint}
                    startLoading={startLoading}
                    stopLoading={stopLoading}
                  />
                ),
                searchValue: "Actions",
              },
            ],
          ]),
        };
      });
  }, [
    state.checked,
    state.endpointIds,
    state.firing,
    state.statusById,
    refreshEndpoint,
    startLoading,
    stopLoading,
  ]);

  if (state.loadFailed) {
    return (
      <Page title="Endpoints">
        <div role="alert" className="w-full">
          <EmptyState
            icon="!"
            tone="danger"
            title="Endpoints could not be loaded"
            description="The server did not return them. Your saved filter is not changed."
            action={
              <Button onClick={() => dispatch({ type: "retryLoad" })}>
                Try again
              </Button>
            }
          />
        </div>
      </Page>
    );
  }

  return (
    <Page title="Endpoints">
      <LightDataTable
        headCells={HEAD_CELLS}
        rows={tableData}
        noDataMessage="No endpoints available"
        isLoading={state.loading}
        orderBy={ITableData.name}
        styles={{ marginLeft: "-1rem", marginRight: "-1rem" }}
        dataRowsPerPage={20}
        count={tableData.length}
        endpointIds={state.endpointIds}
        checkedEndpointIds={state.checked}
        checked={handleCheck}
      />
    </Page>
  );
}
