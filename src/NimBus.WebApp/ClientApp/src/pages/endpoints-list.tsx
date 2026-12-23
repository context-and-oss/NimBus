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

type Status = EndpointStatusCountSummary & {
  // The page could not get an answer for this endpoint. Not set when the server
  // itself answered that the counts are unavailable.
  unanswered?: boolean;
};

type State = {
  endpointIds: string[];
  // Endpoint statuses keyed by endpoint id. A shown endpoint without one is loading.
  // Hidden endpoints keep theirs, but it is dropped when they are shown again.
  statusById: Record<string, Status>;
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
      endpoints: Status[];
    }
  | { type: "loadFailed" }
  | { type: "retryLoad" }
  // `asked` are the endpoints whose counts are being read again.
  | { type: "checkedUpdated"; checked: string[]; asked: string[] }
  | { type: "countsRead"; endpoints: Status[] }
  | { type: "readFailed"; endpointId: string }
  | { type: "firingLoaded"; firing: string[] }
  | { type: "setLoading"; loading: boolean };

// Immutably merge freshly fetched statuses into an existing id->status map.
function mergeStatuses(
  existing: Record<string, Status>,
  endpoints: Status[],
): Record<string, Status> {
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
    case "checkedUpdated": {
      const statusById = { ...state.statusById };
      for (const id of action.asked) {
        delete statusById[id];
      }
      return { ...state, checked: action.checked, statusById };
    }
    case "countsRead":
      return {
        ...state,
        statusById: mergeStatuses(state.statusById, action.endpoints),
      };
    case "readFailed":
      // Counts already on screen stay; a loading endpoint must not load forever.
      return action.endpointId in state.statusById
        ? state
        : {
            ...state,
            statusById: mergeStatuses(state.statusById, [
              unavailableStatus(action.endpointId),
            ]),
          };
    case "firingLoaded":
      return { ...state, firing: action.firing, firingLoaded: true };
    case "setLoading":
      return { ...state, loading: action.loading };
  }
}

// No ticked boxes means "show all"; otherwise only the ticked ones are shown.
function shownIds(checked: string[], endpointIds: string[]): string[] {
  return checked.length > 0 ? checked : endpointIds;
}

function unavailableStatus(endpointId: string): Status {
  return { endpointId, storageStatus: "unavailable", unanswered: true };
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

// One status per id, in the same order, and never a rejection: an endpoint without
// an answer is unavailable. An omission can be temporary.
async function readCounts(endpointIds: string[]): Promise<Status[]> {
  let answer: EndpointStatusCountSummary[];
  try {
    answer = await postStatusCounts(endpointIds);
  } catch {
    answer = [];
  }
  const byId = new Map(answer.map((e) => [e.endpointId, e]));
  return endpointIds.map((id) => byId.get(id) ?? unavailableStatus(id));
}

function mapStatusToIcon(status: EndpointStatus): React.JSX.Element {
  return (
    <Tooltip content={status} position="top">
      <EndpointStatusIcon status={status} />
    </Tooltip>
  );
}

type Cell = { value: React.ReactNode; searchValue: string | number };

const EMPTY_CELL: Cell = { value: "", searchValue: "" };

const LOADING_CELL: Cell = {
  value: (
    <span className="text-muted-foreground">
      <span aria-hidden="true">…</span>
      <span className="sr-only">Loading</span>
    </span>
  ),
  searchValue: "",
};

// Never a zero for counts nobody has read.
function countCell(status: Status | undefined, count: number): Cell {
  if (!status) {
    return LOADING_CELL;
  }
  return status.storageStatus === "unavailable"
    ? { value: "—", searchValue: "" }
    : { value: count, searchValue: count };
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
  const newestReadRef = useRef(new Map<string, symbol>());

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
      let endpoints: Status[] | null = null;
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
          if (!resolvedIds.every((id) => typeof id === "string" && id !== "")) {
            throw new TypeError("The list has an invalid endpoint id");
          }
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

      // The all-endpoints request fails as a whole when one endpoint's counts
      // cannot be read, so ask for the selected endpoints on their own before
      // calling them unavailable.
      endpoints ??=
        validChecked.length > 0
          ? await readCounts(validChecked)
          : resolvedIds.map(unavailableStatus);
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

  // Registers a request for these endpoints as the newest one. The returned check
  // tells whether it still is: only the newest answer for an endpoint counts.
  const startRead = useCallback((endpointIds: string[]) => {
    const read = Symbol("read");
    for (const id of endpointIds) {
      newestReadRef.current.set(id, read);
    }
    return (id: string): boolean => newestReadRef.current.get(id) === read;
  }, []);

  const readAgain = useCallback(
    async (endpointIds: string[]): Promise<void> => {
      if (endpointIds.length === 0) {
        return;
      }
      const isNewest = startRead(endpointIds);
      const statuses = await readCounts(endpointIds);
      dispatch({
        type: "countsRead",
        endpoints: statuses.filter((_, i) => isNewest(endpointIds[i])),
      });
    },
    [startRead],
  );

  const handleCheck = useCallback(
    (endpointId: string, newState: boolean): void => {
      const { checked, endpointIds, statusById } = stateRef.current;
      // Build the next checked set immutably — never mutate state in place.
      const others = checked.filter((id) => id !== endpointId);
      const nextChecked = newState ? [...others, endpointId] : others;

      // Saved ids this page does not know are not the user's to untick here, so
      // they stay saved. Removing the last tick means "show all" and clears them too.
      const known = new Set(endpointIds);
      const unknown = readPersistedFilter().filter((id) => !known.has(id));
      persistFilter(nextChecked.length > 0 ? [...nextChecked, ...unknown] : []);

      // The counts held for a hidden endpoint are as old as the page, and nothing
      // on screen says so: read them again when it is shown. A click also retries
      // the endpoints on screen that got no answer, in a request of their own,
      // because one endpoint that cannot be read fails the whole request.
      const before = new Set(shownIds(checked, endpointIds));
      const shown = shownIds(nextChecked, endpointIds);
      const revealed = shown.filter((id) => !before.has(id));
      const unanswered = shown.filter(
        (id) => before.has(id) && statusById[id]?.unanswered,
      );

      const action: Action = {
        type: "checkedUpdated",
        checked: nextChecked,
        asked: [...revealed, ...unanswered],
      };
      // A second click may come before React renders this one.
      stateRef.current = reducer(stateRef.current, action);
      dispatch(action);
      void readAgain(revealed);
      void readAgain(unanswered);
    },
    [readAgain],
  );

  const stopLoading = useCallback((): void => {
    dispatch({ type: "setLoading", loading: false });
  }, []);

  const startLoading = useCallback((): void => {
    dispatch({ type: "setLoading", loading: true });
  }, []);

  const refreshEndpoint = useCallback(
    async (endpointId: string) => {
      const isNewest = startRead([endpointId]);
      try {
        const answer = await fetchJson<EndpointStatusCountSummary | null>(
          `/api/v1/endpoint/${encodeURIComponent(endpointId)}/status/count`,
        );
        if (answer?.endpointId !== endpointId) {
          throw new TypeError("The answer is not about this endpoint");
        }
        if (isNewest(endpointId)) {
          updateCachedEndpointStatusCount(answer);
          dispatch({ type: "countsRead", endpoints: [answer] });
        }
      } catch (error) {
        // A newer request reports on this endpoint itself.
        if (isNewest(endpointId)) {
          dispatch({ type: "readFailed", endpointId });
          throw error;
        }
      } finally {
        stopLoading();
      }
    },
    [startRead, stopLoading],
  );

  const tableData = useMemo<ITableRow[]>(() => {
    // Derive the visible rows from the statuses: the checked endpoints, or the
    // whole list when nothing is checked. Rows are re-sorted by the table.
    const shown = new Set(shownIds(state.checked, state.endpointIds));
    const firing = new Set(state.firing);
    return state.endpointIds
      .filter((id) => shown.has(id))
      .map((endpointId) => {
        // Undefined while the counts are loading.
        const status = state.statusById[endpointId] as Status | undefined;
        const failedEventsCount = status?.failedCount || 0;
        const deferredEventsCount = status?.deferredCount || 0;
        const pendingEventsCount = status?.pendingCount || 0;
        const lastUpdated = formatRelativeTime(status?.eventTime);
        const endpointStatusValue = status && getEndpointStatus(status);

        return {
          id: endpointId,
          route: `/Endpoints/Details/${endpointId}`,
          data: new Map<string, Cell>([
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
            [ITableData.failed, countCell(status, failedEventsCount)],
            [ITableData.deferred, countCell(status, deferredEventsCount)],
            [ITableData.pending, countCell(status, pendingEventsCount)],
            [
              ITableData.lastUpdated,
              {
                value: lastUpdated,
                searchValue: lastUpdated,
              },
            ],
            [
              ITableData.status,
              endpointStatusValue
                ? {
                    value: mapStatusToIcon(endpointStatusValue),
                    searchValue: endpointStatusValue.toString(),
                  }
                : EMPTY_CELL,
            ],
            [
              ITableData.actions,
              status
                ? {
                    value: (
                      <EndpointRowActions
                        endpointId={endpointId}
                        subscriptionStatus={
                          status.subscriptionStatus ?? undefined
                        }
                        failed={failedEventsCount}
                        deferred={deferredEventsCount}
                        pending={pendingEventsCount}
                        storageAvailable={
                          status.storageStatus !== "unavailable"
                        }
                        refreshEndpoint={refreshEndpoint}
                        startLoading={startLoading}
                        stopLoading={stopLoading}
                      />
                    ),
                    searchValue: "Actions",
                  }
                : EMPTY_CELL,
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
