import * as React from "react";
import * as api from "api-client";
import { problemOf } from "api-client/problem";
import { Link, useSearchParams } from "react-router-dom";
import Page from "components/page";
import DataTable, {
  ITableBodyAction,
  ITableHeadAction,
  ITableHeadCell,
  ITableRow,
} from "components/data-table";
import ColumnChooser from "components/data-table/column-chooser";
import TruncatedGuid from "components/common/truncated-guid";
import { Badge } from "components/ui/badge";
import { Button } from "components/ui/button";
import { Checkbox } from "components/ui/checkbox";
import { EmptyState } from "components/ui/empty-state";
import { Select } from "components/ui/select";
import FailedHistogram from "components/failed-messages/failed-histogram";
import FailedFilterPills, {
  FailedSearchBox,
} from "components/failed-messages/failed-filter-pills";
import FailedLegend from "components/failed-messages/failed-legend";
import FailedItemList, {
  failureIdOf,
  failureRouteOf,
  type FailureAction,
} from "components/failed-messages/failed-item-list";
import FailureDetailPanel from "components/failed-messages/failure-detail-panel";
import {
  FailedActionConfirmModal,
  ReportFailuresModal,
} from "components/failed-messages/failed-action-modals";
import { SidePanel } from "components/ui/side-panel";
import FailedErrorGroupsView, {
  GROUPING_PERSPECTIVE,
  SAVED_RESULT_NOTE,
  type FailedGrouping,
} from "components/failed-messages/failed-error-groups";
import { useAccess } from "hooks/use-access";
import { useTicketLinkTemplate } from "hooks/app-status";
import { useUrlFilters } from "hooks/use-url-filters";
import { formatMoment } from "functions/endpoint.functions";
import {
  notifyError,
  notifyInfo,
  notifySuccess,
} from "functions/notifications.functions";
import { reportedCellState } from "functions/reported.functions";
import moment from "moment";
import {
  BATCH_ACTION_CONCURRENCY,
  EMPTY_FAILED_FILTER,
  SEARCH_FIELDS,
  barEnd,
  browserTimeZone,
  canContributeEndpoint,
  customRange,
  deferredCountsBySession,
  distinctErrorTypeOf,
  errorTextOf,
  failureBacklog,
  formatBucket,
  isEndpointPaused,
  pausedEndpointSet,
  periodOption,
  rangeParams,
  rangeWindow,
  runWithConcurrency,
  selectedWindow,
  summarizeCommandErrors,
  toFailedSearchFilter,
  toggleStatus,
  windowParams,
  windowTotalsOf,
  type FailedFilterValues,
  type WindowTotals,
} from "functions/failed-messages.functions";
import { cn } from "lib/utils";

const PAGE_SIZE = 100;
const MAX_HIDE_REPORTED_REFILL_PAGES = 3;

// DataTable applies numeric widths only (a width of exactly 150 means "unset"). Every column
// but "Event type / last error" is sized, so the error gets the remaining width.
const COLUMNS: (ITableHeadCell & { locked?: boolean })[] = [
  {
    id: "eventId",
    label: "Event Id",
    numeric: false,
    width: 104,
    locked: true,
  },
  { id: "status", label: "Status", numeric: false, width: 170 },
  { id: "endpoint", label: "Endpoint", numeric: false, width: 170 },
  { id: "sessionId", label: "Session Id", numeric: false, width: 104 },
  { id: "error", label: "Event type / last error", numeric: false },
  { id: "resubmitCount", label: "Resubmits", numeric: true, width: 96 },
  { id: "reported", label: "Reported", numeric: false, width: 112 },
  { id: "updated", label: "Updated", numeric: false, width: 140 },
  { id: "added", label: "Added", numeric: false, width: 140 },
];

// Column choices are a personal display preference, persisted like the endpoint page's.
const HIDDEN_COLUMNS_KEY = "failed-messages:hidden-columns";
const DEFAULT_HIDDEN = ["added"];

function loadHiddenColumns(): Set<string> {
  try {
    const raw = window.localStorage?.getItem(HIDDEN_COLUMNS_KEY);
    const parsed = raw ? (JSON.parse(raw) as unknown) : DEFAULT_HIDDEN;
    return new Set(
      Array.isArray(parsed)
        ? parsed.filter((x): x is string => typeof x === "string")
        : DEFAULT_HIDDEN,
    );
  } catch {
    return new Set(DEFAULT_HIDDEN);
  }
}

function saveHiddenColumns(hidden: Set<string>): void {
  try {
    window.localStorage?.setItem(
      HIDDEN_COLUMNS_KEY,
      JSON.stringify([...hidden]),
    );
  } catch {
    // Storage can be unavailable in hardened browsers or test runners.
  }
}

const statusVariant = (status: string | undefined) =>
  status === api.ResolutionStatus.DeadLettered
    ? "deadlettered"
    : status === api.ResolutionStatus.Unsupported
      ? "unsupported"
      : "failed";

type View = "list" | "endpoint" | FailedGrouping;

const VIEWS: readonly View[] = [
  "list",
  "endpoint",
  "error",
  "cause",
  "guidance",
  "origin",
];
const isGrouping = (view: View): view is FailedGrouping =>
  view !== "list" && view !== "endpoint";

// The classification views exist only while failure intelligence is on.
const CLASSIFICATION_TABS = [
  ["cause", "Group by cause"],
  ["guidance", "Group by guidance"],
  ["origin", "Group by origin"],
] as const;

// Only the search fields and the range drive data; view, split and the selected bar are
// presentation (the selected bar narrows the list, but never the chart).
const searchKey = (v: FailedFilterValues) =>
  JSON.stringify([
    v.period,
    v.rangeStart,
    v.rangeEnd,
    ...SEARCH_FIELDS.map((f) => v[f]),
  ]);

interface ActionTarget {
  eventId?: string;
  endpointId?: string;
  lastMessageId?: string;
}

interface ReportTarget {
  eventId?: string;
  endpointId?: string;
  isReported?: boolean;
  ticketId?: string;
}

interface PendingConfirmState {
  action: FailureAction;
  targets: ActionTarget[];
  note?: string;
  advancePanelTo?: string | null;
}

interface ReportModalState {
  targets: ReportTarget[];
  initialTicketId?: string;
  canClear?: boolean;
  /**
   * Mark only failures that aren't reported yet (the server leaves a recorded ticket as it is).
   * Off only when editing the ticket of one failure the operator can see is reported.
   */
  onlyIfUnmarked: boolean;
}

interface ActionProgress {
  label: string;
  completed: number;
  total: number;
}

interface LoadError {
  message: string;
  /** The caller may not search by error text: every load with this filter is refused alike. */
  errorTextRefused: boolean;
}

// Only the recognized refusal's detail is shown: any other response may carry server or proxy text.
const loadErrorOf = (error: unknown, fallback: string): LoadError => {
  const message = error instanceof Error ? error.message : fallback;
  const problem = problemOf(error);
  return problem?.code === "ErrorTextSearchRequiresPiiReader"
    ? { message: problem.detail || message, errorTextRefused: true }
    : { message, errorTextRefused: false };
};

export default function FailedMessages() {
  const { applied, applyFilters } = useUrlFilters<FailedFilterValues>(
    EMPTY_FAILED_FILTER,
    {
      persistKey: "nimbus.failed.filters",
    },
  );
  const { access } = useAccess();
  const ticketLinkTemplate = useTicketLinkTemplate();
  const canAct = React.useCallback(
    (endpointId: string | undefined) =>
      canContributeEndpoint(access, endpointId),
    [access],
  );

  const view: View = VIEWS.includes(applied.view as View)
    ? (applied.view as View)
    : "list";
  const grouped = isGrouping(view);
  const split = applied.split === "endpoint" ? "endpoint" : "status";
  const client = React.useMemo(() => new api.Client(api.CookieAuth()), []);

  const [histogram, setHistogram] = React.useState<api.FailedHistogram>();
  const [histogramLoading, setHistogramLoading] = React.useState(true);
  const [histogramError, setHistogramError] = React.useState<LoadError>();
  const [events, setEvents] = React.useState<api.Event[]>([]);
  const [continuationToken, setContinuationToken] = React.useState<string>();
  const [listLoading, setListLoading] = React.useState(false);
  // Kept with the grouping, filter and window they were loaded for: other groups never show
  // while this tab's own load, and a reload of the same window keeps the rows in place.
  const [errorGroups, setErrorGroups] = React.useState<{
    groupsKey: string;
    groups: api.FailedErrorGroups;
  }>();
  const [groupsLoading, setGroupsLoading] = React.useState(false);
  const [groupsError, setGroupsError] = React.useState<LoadError>();
  const [blocked, setBlocked] = React.useState<Record<string, number>>({});
  const [backlog, setBacklog] = React.useState<number>();
  const [pausedEndpoints, setPausedEndpoints] = React.useState<Set<string>>(
    () => new Set(),
  );
  const [hideReported, setHideReported] = React.useState(false);
  const [lastUpdated, setLastUpdated] = React.useState<Date>();
  const [expandErrorEventId, setExpandErrorEventId] = React.useState<string>();
  const [pendingConfirm, setPendingConfirm] =
    React.useState<PendingConfirmState>();
  const [reportModal, setReportModal] = React.useState<ReportModalState>();
  const [actionProgress, setActionProgress] = React.useState<ActionProgress>();
  const [panelRefresh, setPanelRefresh] = React.useState(0);

  // Checked items in the item view (the table keeps its own selection).
  const [selected, setSelected] = React.useState<Set<string>>(() => new Set());
  const [hiddenColumns, setHiddenColumns] =
    React.useState<Set<string>>(loadHiddenColumns);
  const headCells = React.useMemo(
    () => COLUMNS.filter((c) => c.locked || !hiddenColumns.has(c.id)),
    [hiddenColumns],
  );
  const toggleColumn = (id: string) =>
    setHiddenColumns((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      saveHiddenColumns(next);
      return next;
    });
  const resetColumns = () => {
    const defaults = new Set(DEFAULT_HIDDEN);
    saveHiddenColumns(defaults);
    setHiddenColumns(defaults);
  };
  const [searchError, setSearchError] = React.useState<LoadError>();
  // Bumped by Search, Refresh and actions so data reloads even when the filter is unchanged.
  const [refresh, setRefresh] = React.useState(0);
  const ticket = React.useRef(0);
  // True from the start of a fresh (non-append) list load until it settles, so the Hide
  // reported refill never appends with the previous query's continuation token.
  const freshLoadPending = React.useRef(false);
  // Deduplicates concurrent append fetches (auto-refill, Load more, SidePanel Next) per token.
  const inFlightAppendTokenRef = React.useRef<string | undefined>(undefined);
  // Shared in-flight lock so Table, Item list, Error groups, and SidePanel never overlap batches.
  const batchInFlightRef = React.useRef(false);
  const [actionBusy, setActionBusy] = React.useState(false);

  const key = searchKey(applied);
  // Changes to the brushed window (or a legacy bar link) reload the list, not the chart.
  const windowKey = `${applied.bucket}|${applied.windowStart}|${applied.windowEnd}`;
  const windowFor = React.useCallback(
    (values: FailedFilterValues) =>
      selectedWindow(values) ?? rangeWindow(values, new Date()),
    [],
  );
  // What the operator asked to see grouped. The groups are loaded for this and for fixed
  // bounds: a relative period moves with the clock, so each load takes new ones.
  const groupingKey = `${view}|${key}|${windowKey}`;
  const groupsWindow = React.useMemo(
    () => windowFor(applied),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [groupingKey, refresh, windowFor],
  );
  const groupsKey = `${groupingKey}|${groupsWindow.from.getTime()}|${groupsWindow.to.getTime()}`;
  const currentGroups =
    errorGroups?.groupsKey === groupsKey ? errorGroups.groups : undefined;

  // A report waiting for its confirmation belongs to the results it was started from.
  const reportKey = grouped ? groupsKey : groupingKey;
  React.useEffect(() => setReportModal(undefined), [reportKey]);

  // Counts the searches, so an action that fails later puts its rows back only into the list
  // they came from.
  const searchGeneration = React.useRef(0);
  React.useEffect(() => {
    searchGeneration.current += 1;
  }, [key, windowKey]);

  // The chart and the view are refused separately, and clearing the error text can overtake the
  // second refusal: the first one already drops what an earlier search loaded.
  const dropResultsIfRefused = React.useCallback((error: LoadError) => {
    if (!error.errorTextRefused) return;
    searchGeneration.current += 1;
    setEvents([]);
    setContinuationToken(undefined);
    setSelected(new Set());
    setErrorGroups(undefined);
  }, []);

  // Chart: the whole range, without the selected bar.
  React.useEffect(() => {
    let cancelled = false;
    setHistogramLoading(true);
    setHistogramError(undefined);
    const body = new api.FailedHistogramRequest();
    body.filter = toFailedSearchFilter(applied);
    body.period = periodOption(applied.period).value;
    body.timeZone = browserTimeZone();
    const custom = customRange(applied);
    if (custom) {
      body.from = moment(custom.from);
      body.to = moment(custom.to);
    }
    client
      .postFailedHistogram(body)
      .then((h) => {
        if (cancelled) return;
        setHistogram(h);
        setLastUpdated(new Date());
      })
      .catch((e) => {
        if (cancelled) return;
        console.error("Failed to load failure histogram", e);
        const error = loadErrorOf(e, "Could not load the failure histogram.");
        setHistogramError(error);
        dropResultsIfRefused(error);
      })
      .finally(() => !cancelled && setHistogramLoading(false));
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, refresh, client, dropResultsIfRefused]);

  // All-time backlog and paused-endpoint flags across endpoints.
  React.useEffect(() => {
    let cancelled = false;
    client
      .getEndpointStatusCountAll()
      .then((counts) => {
        if (cancelled) return;
        setBacklog(failureBacklog(counts));
        setPausedEndpoints(pausedEndpointSet(counts));
      })
      .catch(() => {
        if (cancelled) return;
        setBacklog(undefined);
        setPausedEndpoints(new Set());
      });
    return () => {
      cancelled = true;
    };
  }, [client, refresh]);

  const loadBlocked = React.useCallback(
    async (rows: api.Event[], forTicket: number) => {
      const byEndpoint = new Map<string, Set<string>>();
      for (const e of rows) {
        if (!e.endpointId || !e.sessionId) continue;
        if (!byEndpoint.has(e.endpointId))
          byEndpoint.set(e.endpointId, new Set());
        byEndpoint.get(e.endpointId)!.add(e.sessionId);
      }
      const results = await Promise.all(
        [...byEndpoint].map(async ([endpointId, sessions]) => {
          try {
            const statuses = await client.postEndpointSessionsBatch(
              endpointId,
              [...sessions],
            );
            const counts = deferredCountsBySession(
              statuses.flatMap((s) => s.deferredEvents ?? []),
            );
            return Object.entries(counts).map(
              ([session, n]) => [`${endpointId}/${session}`, n] as const,
            );
          } catch {
            return [];
          }
        }),
      );
      if (forTicket === ticket.current) {
        setBlocked((prev) => ({
          ...prev,
          ...Object.fromEntries(results.flat()),
        }));
      }
    },
    [client],
  );

  const fetchPage = React.useCallback(
    async (token: string | undefined, append: boolean) => {
      if (append) {
        if (!token || inFlightAppendTokenRef.current === token) return;
        inFlightAppendTokenRef.current = token;
      } else {
        inFlightAppendTokenRef.current = undefined;
      }
      const current = append ? ticket.current : ++ticket.current;
      if (!append) freshLoadPending.current = true;
      setListLoading(true);
      setSearchError(undefined);
      try {
        const body = new api.FailedSearchRequest();
        body.filter = toFailedSearchFilter(applied, windowFor(applied));
        body.maxSearchItemsCount = PAGE_SIZE;
        body.continuationToken = token;
        const response = await client.postFailedSearch(body);
        if (current !== ticket.current) return;
        const rows = response.events ?? [];
        setEvents((prev) => (append ? [...prev, ...rows] : rows));
        if (!append) {
          setBlocked({});
          setSelected(new Set());
        }
        setContinuationToken(response.continuationToken ?? undefined);
        setLastUpdated(new Date());
        void loadBlocked(rows, current);
      } catch (e) {
        if (current === ticket.current) {
          const error = loadErrorOf(e, "The search failed.");
          setSearchError(error);
          dropResultsIfRefused(error);
          if (!append) setEvents([]);
        }
      } finally {
        if (append && inFlightAppendTokenRef.current === token) {
          inFlightAppendTokenRef.current = undefined;
        }
        if (current === ticket.current) {
          setListLoading(false);
          if (!append) freshLoadPending.current = false;
        }
      }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [key, windowKey, client, loadBlocked, windowFor, dropResultsIfRefused],
  );

  // List: the range (or the selected bar).
  React.useEffect(() => {
    if (view !== "list") return;
    setContinuationToken(undefined);
    void fetchPage(undefined, false);
  }, [view, fetchPage, refresh]);

  // Groups: every matching failure in the range (or the selected bar), by error or by its
  // saved classification.
  React.useEffect(() => {
    if (!isGrouping(view)) return;
    let cancelled = false;
    setGroupsLoading(true);
    setGroupsError(undefined);
    const body = new api.FailedErrorGroupsRequest();
    body.filter = toFailedSearchFilter(applied, groupsWindow);
    body.groupBy = GROUPING_PERSPECTIVE[view];
    client
      .postFailedErrorGroups(body)
      .then((g) => {
        if (cancelled) return;
        setErrorGroups({ groupsKey, groups: g });
        setLastUpdated(new Date());
      })
      .catch((e) => {
        if (cancelled) return;
        console.error("Failed to group failures", e);
        const error = loadErrorOf(e, "Could not group failures.");
        setGroupsError(error);
        dropResultsIfRefused(error);
      })
      .finally(() => !cancelled && setGroupsLoading(false));
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [groupsKey, refresh, client, dropResultsIfRefused]);

  // The details panel is `?open=<endpointId>/<eventId>`, outside the filter values so the
  // sessionStorage mirror never reopens it. Opening adds a history entry, so Back closes it.
  const [searchParams, setSearchParams] = useSearchParams();
  const openId = searchParams.get("open") ?? undefined;
  const openTarget = React.useMemo(() => {
    const slash = openId?.indexOf("/") ?? -1;
    return openId && slash > 0
      ? { endpointId: openId.slice(0, slash), eventId: openId.slice(slash + 1) }
      : undefined;
  }, [openId]);
  const setOpen = React.useCallback(
    (id: string | undefined, replace = false) =>
      setSearchParams(
        (prev) => {
          const next = new URLSearchParams(prev);
          if (id) next.set("open", id);
          else next.delete("open");
          return next;
        },
        { replace },
      ),
    [setSearchParams],
  );

  const executeAct = React.useCallback(
    (
      action: FailureAction,
      targets: ActionTarget[],
      advancePanelTo?: string | null,
    ) => {
      if (batchInFlightRef.current) return;
      const valid = targets.filter((t) => t.eventId && t.lastMessageId);
      if (valid.length === 0) return;

      batchInFlightRef.current = true;
      setActionBusy(true);

      const targetKey = (t: Pick<ActionTarget, "endpointId" | "eventId">) =>
        `${t.endpointId ?? ""}/${t.eventId ?? ""}`;
      const keys = new Set(valid.map(targetKey));
      const removedByKey = new Map<string, api.Event>();
      const generation = searchGeneration.current;
      setEvents((prev) => {
        for (const e of prev) {
          const k = failureIdOf(e);
          if (keys.has(k)) removedByKey.set(k, e);
        }
        return prev.filter((e) => !keys.has(failureIdOf(e)));
      });
      setSelected(new Set());
      if (advancePanelTo !== undefined) {
        setOpen(advancePanelTo ?? undefined, true);
      }

      const verb = action === "Resubmit" ? "Resubmitting" : "Skipping";
      if (valid.length > 1) {
        setActionProgress({ label: verb, completed: 0, total: valid.length });
      }

      void runWithConcurrency(
        valid,
        BATCH_ACTION_CONCURRENCY,
        (t) =>
          action === "Resubmit"
            ? client.postResubmitEventIds(t.eventId!, t.lastMessageId!)
            : client.postSkipEventIds(t.eventId!, t.lastMessageId!),
        (completed, total) => {
          if (total > 1) setActionProgress({ label: verb, completed, total });
        },
      ).then((results) => {
        batchInFlightRef.current = false;
        setActionBusy(false);
        setActionProgress(undefined);
        const rejected: PromiseRejectedResult[] = [];
        const failedKeys = new Set<string>();
        results.forEach((r, idx) => {
          if (r.status === "rejected") {
            rejected.push(r);
            failedKeys.add(targetKey(valid[idx]));
          }
        });
        // Restore any rows whose request failed (e.g. 403/503) keyed by endpoint+event so
        // multi-endpoint failures of the same eventId never collide.
        if (
          failedKeys.size > 0 &&
          removedByKey.size > 0 &&
          generation === searchGeneration.current
        ) {
          setEvents((prev) => {
            const existing = new Set(prev.map(failureIdOf));
            const restored = [...failedKeys]
              .map((k) => removedByKey.get(k))
              .filter(
                (e): e is api.Event => !!e && !existing.has(failureIdOf(e)),
              );
            return restored.length > 0 ? [...restored, ...prev] : prev;
          });
        }

        const { stale, conflicts, forbidden, auditUnavailable, other } =
          summarizeCommandErrors(rejected);
        const done = results.length - rejected.length;
        const past = action === "Resubmit" ? "resubmitted" : "skipped";
        if (done > 0)
          notifySuccess(
            `${action === "Resubmit" ? "Resubmitted" : "Skipped"} ${done} failure${done === 1 ? "" : "s"}.`,
          );
        if (stale > 0)
          notifyError(
            `${stale} message${stale === 1 ? " had" : "s had"} changed since the list loaded and ${stale === 1 ? "was" : "were"} not ${past}.`,
          );
        for (const { detail, count } of conflicts)
          notifyError(
            results.length === 1 && count === 1
              ? detail
              : `${count} message${count === 1 ? " was" : "s were"} not ${past}: ${detail}`,
          );
        if (forbidden > 0)
          notifyError(
            `You do not have permission to ${action.toLowerCase()} ${forbidden === 1 ? "this message" : `${forbidden} messages`}.`,
          );
        if (auditUnavailable > 0)
          notifyError(
            `The audit log is unavailable, so ${auditUnavailable === 1 ? "the action was" : `${auditUnavailable} actions were`} not run. Try again later.`,
          );
        if (other > 0)
          notifyError(
            `${other} ${action.toLowerCase()} request${other === 1 ? "" : "s"} failed.`,
          );
        setRefresh((n) => n + 1);
      });
    },
    [client, setOpen],
  );

  // Confirm any Skip (destructive) or bulk Resubmit (>1 failure); single Resubmit stays one-click.
  const requestAct = React.useCallback(
    (
      action: FailureAction,
      targets: ActionTarget[],
      advancePanelTo?: string | null,
      extraNote?: string,
    ) => {
      if (batchInFlightRef.current) return;
      const valid = targets.filter((t) => t.eventId && t.lastMessageId);
      if (valid.length === 0) return;
      const writable = valid.filter((t) => canAct(t.endpointId));
      if (writable.length === 0) {
        notifyError(
          `You do not have Contributor permission to ${action.toLowerCase()} these failures.`,
        );
        return;
      }
      const skipped = valid.length - writable.length;
      const notes: string[] = [];
      if (extraNote) notes.push(extraNote);
      if (skipped > 0) {
        notes.push(
          `${skipped} failure${skipped === 1 ? "" : "s"} on read-only endpoints will not be changed.`,
        );
      }
      const note = notes.length > 0 ? notes.join(" ") : undefined;

      if (action === "Skip" || writable.length > 1) {
        setPendingConfirm({
          action,
          targets: writable,
          note,
          advancePanelTo,
        });
        return;
      }
      executeAct(action, writable, advancePanelTo);
    },
    [canAct, executeAct],
  );

  const openReportModal = React.useCallback(
    (targets: ReportTarget[]) => {
      if (batchInFlightRef.current) return;
      const writable = targets.filter(
        (t) => t.eventId && t.endpointId && canAct(t.endpointId),
      );
      if (writable.length === 0) {
        notifyError(
          "You do not have Contributor permission to report these failures.",
        );
        return;
      }
      const single = writable.length === 1 ? writable[0] : undefined;
      setReportModal({
        targets: writable,
        initialTicketId: single?.ticketId,
        canClear: Boolean(single?.isReported),
        onlyIfUnmarked: !single?.isReported,
      });
    },
    [canAct],
  );

  const executeReport = React.useCallback(
    (
      targets: ReportTarget[],
      reported: boolean,
      ticketId: string | null,
      onlyIfUnmarked = false,
    ) => {
      const conditional = reported && onlyIfUnmarked;
      if (batchInFlightRef.current) return;
      const valid = targets.filter((t) => t.eventId && t.endpointId);
      if (valid.length === 0) return;

      batchInFlightRef.current = true;
      setActionBusy(true);

      const label = reported ? "Reporting" : "Clearing report on";
      if (valid.length > 1) {
        setActionProgress({ label, completed: 0, total: valid.length });
      }

      const body = new api.ReportEventRequest();
      body.reported = reported;
      body.ticketId = reported ? (ticketId ?? undefined) : undefined;
      if (conditional) body.onlyIfUnmarked = true;

      void runWithConcurrency(
        valid,
        BATCH_ACTION_CONCURRENCY,
        (t) => client.postReportEvent(t.endpointId!, t.eventId!, body),
        (completed, total) => {
          if (total > 1) setActionProgress({ label, completed, total });
        },
      ).then((results) => {
        batchInFlightRef.current = false;
        setActionBusy(false);
        setActionProgress(undefined);
        const succeededKeys = new Set<string>();
        const rejected: PromiseRejectedResult[] = [];
        // With onlyIfUnmarked, 409 means "already reported under another ticket": kept, not failed.
        let kept = 0;
        results.forEach((r, idx) => {
          if (r.status === "fulfilled") {
            succeededKeys.add(`${valid[idx].endpointId}/${valid[idx].eventId}`);
          } else if (
            conditional &&
            (r.reason as { status?: number } | null)?.status === 409
          ) {
            kept++;
          } else {
            rejected.push(r);
          }
        });

        if (kept > 0) {
          notifyInfo(
            `${kept} failure${kept === 1 ? " was" : "s were"} already reported and kept ${kept === 1 ? "its" : "their"} ticket.`,
          );
        }

        if (succeededKeys.size > 0) {
          const nowMoment = moment();
          setEvents((prev) =>
            prev.map((e) => {
              if (!succeededKeys.has(failureIdOf(e))) return e;
              return new api.Event({
                ...e,
                isReported: reported,
                ticketId: reported ? (ticketId ?? undefined) : undefined,
                reportedAtUtc: reported ? nowMoment : undefined,
              });
            }),
          );
          setErrorGroups((prev) => {
            if (!prev?.groups?.groups) return prev;
            return {
              ...prev,
              groups: new api.FailedErrorGroups({
                ...prev.groups,
                groups: prev.groups.groups.map(
                  (g) =>
                    new api.FailedErrorGroup({
                      ...g,
                      subGroups: (g.subGroups ?? []).map(
                        (sub) =>
                          new api.FailedErrorSubGroup({
                            ...sub,
                            events: (sub.events ?? []).map((ev) => {
                              if (
                                !succeededKeys.has(
                                  `${ev.endpointId}/${ev.eventId}`,
                                )
                              )
                                return ev;
                              return new api.FailedEventRef({
                                ...ev,
                                isReported: reported,
                                ticketId: reported
                                  ? (ticketId ?? undefined)
                                  : undefined,
                                reportedAtUtc: reported ? nowMoment : undefined,
                              });
                            }),
                          }),
                      ),
                    }),
                ),
              }),
            };
          });
          if (openId && succeededKeys.has(openId)) {
            setPanelRefresh((n) => n + 1);
          }
          if (reported) {
            notifySuccess(
              ticketId
                ? `Reported ${succeededKeys.size} failure${succeededKeys.size === 1 ? "" : "s"} under ${ticketId}.`
                : `Marked ${succeededKeys.size} failure${succeededKeys.size === 1 ? "" : "s"} as reported.`,
            );
          } else {
            notifySuccess("Cleared reported status.");
          }
        }

        if (rejected.length > 0) {
          const { forbidden, other } = summarizeCommandErrors(rejected);
          if (forbidden > 0) {
            notifyError(
              `You do not have permission to update reported status on ${forbidden === 1 ? "this endpoint" : `${forbidden} failures`}.`,
            );
          }
          if (other > 0 || rejected.length - forbidden > 0) {
            const count = rejected.length - forbidden;
            notifyError(
              `Could not update reported status for ${count} failure${count === 1 ? "" : "s"}.`,
            );
          }
        }
      });
    },
    [client, openId],
  );

  const narrow = (patch: Partial<FailedFilterValues>) =>
    applyFilters({ ...applied, ...patch });
  // Reset only search/time/window filters, preserving the operator's view, split and table mode.
  const resetSearchFilters = () =>
    applyFilters({
      ...EMPTY_FAILED_FILTER,
      view: applied.view,
      split: applied.split,
      display: applied.display,
    });
  // A search that changes nothing still reloads, so an operator can re-run it to see new
  // failures; a changed filter reloads through the URL on its own.
  const search = (patch: Partial<FailedFilterValues>) => {
    if (JSON.stringify({ ...applied, ...patch }) === JSON.stringify(applied))
      setRefresh((n) => n + 1);
    else narrow(patch);
  };

  const visible = hideReported ? events.filter((e) => !e.isReported) : events;

  // Bounded refill when Hide reported thins the loaded batch below a screenful while more pages exist.
  const refillBudget = React.useRef(0);
  React.useEffect(() => {
    refillBudget.current = hideReported ? MAX_HIDE_REPORTED_REFILL_PAGES : 0;
  }, [hideReported, key, windowKey, refresh]);
  React.useEffect(() => {
    if (view !== "list" || !hideReported || listLoading) return;
    // A fresh load started in this commit: the token and rows still belong to the old query.
    if (freshLoadPending.current) return;
    if (refillBudget.current <= 0) return;
    if (!continuationToken) return;
    if (visible.length >= 20) return;
    refillBudget.current -= 1;
    void fetchPage(continuationToken, true);
  }, [
    view,
    hideReported,
    listLoading,
    continuationToken,
    visible.length,
    fetchPage,
  ]);

  const busy = actionBusy || Boolean(actionProgress);

  const bodyActions = (e: api.Event): ITableBodyAction[] => {
    const writable = canAct(e.endpointId);
    const readOnlyHint = `Requires Contributor access on ${e.endpointId}`;
    return [
      {
        name: "Resubmit",
        description: writable
          ? "Send the message to the endpoint again"
          : readOnlyHint,
        disabled: busy || !writable,
        onClick: () => {
          requestAct("Resubmit", [e]);
          return false;
        },
      },
      {
        name: "Skip",
        description: writable
          ? "Mark the message as skipped and unblock its session"
          : readOnlyHint,
        disabled: busy || !writable,
        onClick: () => {
          requestAct("Skip", [e]);
          return false;
        },
      },
      {
        name: e.isReported ? "Edit report…" : "Report…",
        description: writable
          ? e.isReported
            ? "Update or clear the reported ticket"
            : "Mark this failure as reported"
          : readOnlyHint,
        disabled: busy || !writable,
        onClick: () => {
          openReportModal([e]);
          return false;
        },
      },
    ];
  };

  const tableHeadDisabledReason = (selectedRows: ITableRow[]) => {
    if (busy) return "Another action is in progress";
    if (selectedRows.length === 0) return undefined;
    const ids = new Set(selectedRows.map((r) => r.id));
    const hasWritable = events.some(
      (e) => ids.has(failureIdOf(e)) && canAct(e.endpointId),
    );
    return hasWritable
      ? undefined
      : "Requires Contributor access on the selected endpoints";
  };

  const headActions: ITableHeadAction[] = [
    ...(["Resubmit", "Skip"] as const).map((name) => ({
      name,
      disabledReason: tableHeadDisabledReason,
      onClick: (selectedRows: ITableRow[]) => {
        const ids = new Set(selectedRows.map((r) => r.id));
        requestAct(
          name,
          events.filter((e) => ids.has(failureIdOf(e))),
        );
        return false;
      },
    })),
    {
      name: "Report",
      disabledReason: tableHeadDisabledReason,
      onClick: (selectedRows: ITableRow[]) => {
        const ids = new Set(selectedRows.map((r) => r.id));
        openReportModal(events.filter((e) => ids.has(failureIdOf(e))));
        return false;
      },
    },
  ];

  const openIndex = openId
    ? visible.findIndex((e) => failureIdOf(e) === openId)
    : -1;
  // "Next" on the last loaded failure loads the next page first, then moves on. The request is
  // state, not a ref: it is set in the same render as listLoading, so an effect still pending
  // from an earlier commit cannot see it with that commit's stale list and drop it.
  const [pendingNext, setPendingNext] = React.useState<string>();
  React.useEffect(() => {
    if (!pendingNext) return;
    if (pendingNext !== openId) {
      setPendingNext(undefined);
      return;
    }
    if (listLoading) return;
    setPendingNext(undefined);
    const i = visible.findIndex((e) => failureIdOf(e) === pendingNext);
    if (i >= 0 && i + 1 < visible.length)
      setOpen(failureIdOf(visible[i + 1]), true);
  }, [pendingNext, visible, listLoading, openId, setOpen]);
  const onNextFailure =
    openIndex < 0
      ? undefined
      : openIndex + 1 < visible.length
        ? () => setOpen(failureIdOf(visible[openIndex + 1]), true)
        : continuationToken
          ? () => {
              setPendingNext(openId);
              void fetchPage(continuationToken, true);
            }
          : undefined;
  const onPreviousFailure =
    openIndex > 0
      ? () => setOpen(failureIdOf(visible[openIndex - 1]), true)
      : undefined;
  const isClassificationView =
    view === "cause" || view === "guidance" || view === "origin";
  const actFromPanel = (action: FailureAction, e: api.Event) => {
    // Move on to the neighbour once the action is confirmed/executed. A failure opened from
    // outside the loaded list (a grouped view, a deep link) has no neighbour: close the panel.
    const neighbour =
      openIndex >= 0
        ? (visible[openIndex + 1] ?? visible[openIndex - 1])
        : undefined;
    const nextId =
      neighbour && failureIdOf(neighbour) !== failureIdOf(e)
        ? failureIdOf(neighbour)
        : null;
    requestAct(
      action,
      [e],
      nextId,
      isClassificationView ? SAVED_RESULT_NOTE : undefined,
    );
  };
  const showSimilar = (e: api.Event) => {
    setExpandErrorEventId(e.eventId);
    setSearchParams((prev) => {
      const next = new URLSearchParams(prev);
      next.delete("open");
      next.set("view", "error");
      next.delete("endpointId");
      if (e.endpointId) next.append("endpointId", e.endpointId);
      return next;
    });
  };

  const rows: ITableRow[] = visible.map((e) => {
    const blockedCount = blocked[`${e.endpointId}/${e.sessionId}`] ?? 0;
    const error = errorTextOf(e);
    const errorType = distinctErrorTypeOf(e, error);
    const paused = isEndpointPaused(pausedEndpoints, e.endpointId);
    const reportState = reportedCellState({
      isReported: e.isReported,
      ticketId: e.ticketId,
      reportedBy: e.reportedBy,
      reportedAtFormatted: e.reportedAtUtc
        ? formatMoment(e.reportedAtUtc)
        : undefined,
      ticketLinkTemplate,
    });
    return {
      id: failureIdOf(e),
      route: failureRouteOf(e),
      onClick: () => setOpen(failureIdOf(e)),
      bodyActions: bodyActions(e),
      tone: e.isReported ? "reported" : undefined,
      data: new Map([
        [
          "eventId",
          {
            value: (
              <TruncatedGuid
                guid={e.eventId}
                linkTo={failureRouteOf(e)}
                onClick={() => setOpen(failureIdOf(e))}
              />
            ),
            searchValue: e.eventId ?? "",
          },
        ],
        [
          "status",
          {
            value: (
              <span className="inline-flex items-center gap-2">
                <Badge variant={statusVariant(e.resolutionStatus)} size="sm">
                  {e.resolutionStatus}
                </Badge>
                {blockedCount > 0 && (
                  <Badge
                    variant="warning"
                    size="sm"
                    withDot={false}
                    title={`${blockedCount} deferred message${blockedCount === 1 ? "" : "s"} waiting on this failed message in session ${e.sessionId}`}
                  >
                    ⏸ {blockedCount} blocked
                  </Badge>
                )}
              </span>
            ),
            searchValue: e.resolutionStatus ?? "",
          },
        ],
        [
          "endpoint",
          {
            value: (
              <span className="inline-flex items-center gap-1.5">
                <Link
                  to={`/Endpoints/Details/${e.endpointId}`}
                  onClick={(ev) => ev.stopPropagation()}
                  className="font-semibold hover:underline"
                >
                  {e.endpointId}
                </Link>
                {paused && (
                  <Badge
                    variant="warning"
                    size="sm"
                    withDot={false}
                    title="Receive is paused on this endpoint"
                  >
                    Paused
                  </Badge>
                )}
              </span>
            ),
            searchValue: e.endpointId ?? "",
          },
        ],
        [
          "sessionId",
          {
            value: (
              <TruncatedGuid
                guid={e.sessionId}
                onClick={(g) => narrow({ sessionId: g })}
              />
            ),
            searchValue: e.sessionId ?? "",
          },
        ],
        [
          "error",
          {
            value: (
              <span
                className="block min-w-0"
                title={errorType ? `${errorType}: ${error ?? ""}` : error}
              >
                <span className="block truncate">{e.eventTypeId}</span>
                <span className="block truncate font-mono text-[11.5px] text-status-danger-ink">
                  {errorType && (
                    <span className="mr-1 font-semibold">{errorType}:</span>
                  )}
                  {error ?? "—"}
                </span>
              </span>
            ),
            searchValue: `${e.eventTypeId ?? ""} ${errorType ?? ""} ${error ?? ""}`,
          },
        ],
        [
          "resubmitCount",
          {
            value:
              (e.resubmitCount ?? 0) > 0 ? (
                <Badge variant="info" size="sm">
                  {e.resubmitCount}
                </Badge>
              ) : null,
            searchValue: e.resubmitCount ?? 0,
          },
        ],
        [
          "reported",
          {
            value:
              reportState.kind === "ticket" ? (
                reportState.href ? (
                  <a
                    href={reportState.href}
                    target="_blank"
                    rel="noopener noreferrer"
                    title={`${reportState.tooltip} — open ${reportState.ticketId}`}
                    onClick={(ev) => ev.stopPropagation()}
                  >
                    <Badge
                      variant="info"
                      size="sm"
                      withDot={false}
                      className="font-mono hover:underline"
                    >
                      {reportState.ticketId}
                    </Badge>
                  </a>
                ) : (
                  <Badge
                    variant="info"
                    size="sm"
                    withDot={false}
                    title={reportState.tooltip}
                  >
                    {reportState.ticketId}
                  </Badge>
                )
              ) : reportState.kind === "done" ? (
                <Badge
                  variant="info"
                  size="sm"
                  withDot={false}
                  title={reportState.tooltip}
                >
                  Reported
                </Badge>
              ) : null,
            searchValue: e.isReported ? (e.ticketId ?? "reported") : "",
          },
        ],
        [
          "updated",
          {
            value: formatMoment(e.updatedAt, true),
            searchValue: e.updatedAt?.valueOf() ?? 0,
          },
        ],
        [
          "added",
          {
            value: formatMoment(e.enqueuedTimeUtc, true),
            searchValue: e.enqueuedTimeUtc?.valueOf() ?? 0,
          },
        ],
      ]),
    };
  });

  const totals = histogram?.totals;
  const inRange =
    (totals?.failed ?? 0) +
    (totals?.deadLettered ?? 0) +
    (totals?.unsupported ?? 0);
  const option = periodOption(applied.period);
  const custom = customRange(applied);
  const listWindow = selectedWindow(applied);
  const winTotals = React.useMemo(
    () => windowTotalsOf(histogram, listWindow),
    [histogram, listWindow],
  );
  const peak = (histogram?.buckets ?? []).reduce<
    api.FailedHistogramBucket | undefined
  >((best, b) => {
    const total =
      (b.failed ?? 0) + (b.deadLettered ?? 0) + (b.unsupported ?? 0);
    const bestTotal = best
      ? (best.failed ?? 0) + (best.deadLettered ?? 0) + (best.unsupported ?? 0)
      : 0;
    return total > bestTotal ? b : best;
  }, undefined);
  const peakEnd = peak
    ? barEnd(histogram, histogram?.buckets?.indexOf(peak) ?? -1)
    : undefined;
  // The backlog counts every failure on every endpoint, so the hint is only honest unfiltered.
  const unfiltered = SEARCH_FIELDS.every((f) =>
    Array.isArray(applied[f]) ? applied[f].length === 0 : !applied[f],
  );
  const outsideRange =
    backlog !== undefined && unfiltered ? Math.max(0, backlog - inRange) : 0;
  const pausedSelected = applied.endpointId.filter((id) =>
    isEndpointPaused(pausedEndpoints, id),
  );
  const stamp = (m: moment.Moment | Date | undefined) =>
    m ? moment(m).format("DD/MM/YYYY, HH:mm") : "…";
  const refreshing =
    histogramLoading ||
    (view === "list" && listLoading) ||
    (grouped && groupsLoading);
  // One explanation in place of the chart and the view, which are refused separately.
  const errorTextRefusal = applied.errorText
    ? [
        histogramError,
        view === "list" ? searchError : undefined,
        grouped ? groupsError : undefined,
      ].find((e) => e?.errorTextRefused)
    : undefined;

  const tabClass = (active: boolean) =>
    cn(
      "h-9 border-b-2 px-3 text-[14px] font-semibold transition-colors",
      active
        ? "border-primary text-foreground"
        : "border-transparent text-muted-foreground hover:border-border-strong hover:text-foreground",
    );

  return (
    <Page
      title="Failed messages"
      subtitle="Unresolved failures across every endpoint you can read"
      actions={
        <div className="flex items-center gap-3">
          {lastUpdated && (
            <span className="font-mono text-xs text-muted-foreground">
              Updated {moment(lastUpdated).format("HH:mm:ss")}
            </span>
          )}
          <Button
            size="sm"
            variant="outline"
            colorScheme="gray"
            onClick={() => setRefresh((n) => n + 1)}
            aria-label="Refresh failures"
          >
            {refreshing ? "Refreshing…" : "Refresh"}
          </Button>
        </div>
      }
    >
      <div className="flex w-full flex-col gap-4">
        <FailedFilterPills
          value={applied}
          showViewAs={view === "list"}
          statusCounts={
            totals && !errorTextRefusal
              ? {
                  Failed: totals.failed,
                  DeadLettered: totals.deadLettered,
                  Unsupported: totals.unsupported,
                }
              : undefined
          }
          onApply={search}
          onReset={resetSearchFilters}
        />
        <FailedSearchBox value={applied} onApply={search} />

        {pausedSelected.length > 0 && (
          <div
            role="status"
            className="flex flex-wrap items-center justify-between gap-2 rounded-nb-md border border-status-warning/40 bg-status-warning/10 px-4 py-2.5 text-sm text-foreground"
          >
            <span>
              Receive is paused on <b>{pausedSelected.join(", ")}</b> —
              resubmitted messages will wait until receive is resumed.
            </span>
            <Link
              to="/Operations"
              className="font-semibold text-primary-700 hover:underline"
            >
              Manage in Operations →
            </Link>
          </div>
        )}

        {!errorTextRefusal && (
          <section
            aria-label="Failures over time"
            className="flex flex-col gap-2.5 rounded-lg border border-border bg-card px-5 pb-4 pt-4"
          >
            {histogramError ? (
              <div
                role="alert"
                className="flex flex-wrap items-center justify-between gap-3 rounded-nb-md border border-status-danger/30 bg-status-danger-50 px-4 py-3 text-sm text-status-danger-ink dark:bg-red-950/30 dark:text-red-200"
              >
                <div>
                  <p className="m-0 font-semibold">
                    Could not load failures over time
                  </p>
                  <p className="m-0 mt-0.5 text-xs opacity-90">
                    {histogramError.message}
                  </p>
                </div>
                <Button
                  size="xs"
                  variant="outline"
                  colorScheme="gray"
                  onClick={() => setRefresh((n) => n + 1)}
                >
                  Retry
                </Button>
              </div>
            ) : (
              <>
                <div className="flex flex-wrap items-end justify-between gap-3 border-b border-border pb-2.5">
                  <div className="flex flex-wrap items-baseline gap-2">
                    <span className="text-[38px] font-medium leading-none tracking-tight">
                      {histogramLoading && !histogram
                        ? "—"
                        : (winTotals
                            ? winTotals.total
                            : inRange
                          ).toLocaleString()}
                    </span>
                    {winTotals ? (
                      <span className="text-sm text-muted-foreground">
                        unresolved failure{winTotals.total === 1 ? "" : "s"} in
                        selected window (of{" "}
                        <b className="text-foreground">
                          {inRange.toLocaleString()}
                        </b>{" "}
                        between{" "}
                        <b className="text-foreground">
                          {stamp(histogram?.from)}
                        </b>{" "}
                        and{" "}
                        <b className="text-foreground">
                          {stamp(histogram?.to)}
                        </b>
                        )
                      </span>
                    ) : (
                      <span className="text-sm text-muted-foreground">
                        unresolved failure{inRange === 1 ? "" : "s"} between{" "}
                        <b className="text-foreground">
                          {stamp(histogram?.from)}
                        </b>{" "}
                        and{" "}
                        <b className="text-foreground">
                          {stamp(histogram?.to)}
                        </b>
                      </span>
                    )}
                  </div>
                  <label className="flex items-center gap-2 text-[13.5px]">
                    Group by:
                    <Select
                      aria-label="Group chart by"
                      value={split}
                      onChange={(e) => narrow({ split: e.target.value })}
                      options={[
                        { value: "status", label: "Status" },
                        { value: "endpoint", label: "Endpoint" },
                      ]}
                      className="h-8 w-[150px] py-0"
                    />
                  </label>
                </div>
                {outsideRange > 0 && (
                  <span className="text-[13px] text-muted-foreground">
                    {outsideRange.toLocaleString()}
                    {custom ? "" : " older"} unresolved failure
                    {outsideRange === 1 ? "" : "s"} outside this range
                    {(custom || option.value !== api.Period._30d) && (
                      <>
                        {" — "}
                        <button
                          type="button"
                          className="font-semibold text-primary-700 hover:underline"
                          onClick={() =>
                            narrow({
                              period: api.Period._30d,
                              ...rangeParams(undefined),
                              ...windowParams(undefined),
                            })
                          }
                        >
                          show 30d
                        </button>
                      </>
                    )}
                  </span>
                )}
                <FailedHistogram
                  histogram={histogram}
                  split={split}
                  window={listWindow}
                  onWindowChange={(w) => narrow(windowParams(w))}
                  isLoading={histogramLoading}
                />
                <div className="flex flex-wrap items-center justify-between gap-2 text-[12.5px] text-muted-foreground">
                  <span>
                    Drag the handles, or click a bar, to narrow the list to a
                    window.
                  </span>
                  {listWindow && (
                    <span className="inline-flex items-center gap-1 rounded-full bg-primary-50 px-3 py-1 font-semibold text-primary-700">
                      List window{" "}
                      {moment(listWindow.from).format("DD/MM HH:mm")}–
                      {moment(listWindow.to).format("DD/MM HH:mm")}
                      <button
                        type="button"
                        aria-label="Clear time window"
                        className="px-1 text-[15px]"
                        onClick={() => narrow(windowParams(undefined))}
                      >
                        ×
                      </button>
                    </span>
                  )}
                </div>
                {histogram?.truncated && (
                  <p className="m-0 text-[12.5px] text-status-warning-ink">
                    The chart stopped counting at the store&apos;s cap; counts
                    are a lower bound.
                  </p>
                )}
                <FailedLegend
                  totals={totals}
                  status={applied.status}
                  onToggleStatus={(s) => {
                    narrow({ status: toggleStatus(applied.status, s) });
                  }}
                  endpointsHint={
                    peak
                      ? `peak ${formatBucket(peak.start, histogram?.bucketMinutes ?? 60, peakEnd)}`
                      : "no failures"
                  }
                  isLoading={histogramLoading}
                />
              </>
            )}
          </section>
        )}

        {actionProgress && (
          <div
            role="status"
            aria-live="polite"
            className="flex flex-col gap-1.5 rounded-nb-md border border-primary/30 bg-primary-50/70 px-4 py-2.5 text-sm dark:bg-primary-900/20"
          >
            <div className="flex items-center justify-between gap-2">
              <span className="font-semibold text-foreground">
                {actionProgress.label}{" "}
                {actionProgress.completed.toLocaleString()} of{" "}
                {actionProgress.total.toLocaleString()}…
              </span>
              <span className="font-mono text-xs text-muted-foreground">
                {Math.round(
                  (actionProgress.completed /
                    Math.max(actionProgress.total, 1)) *
                    100,
                )}
                %
              </span>
            </div>
            <div className="h-1.5 w-full overflow-hidden rounded-full bg-border">
              <div
                className="h-full rounded-full bg-primary transition-[width] duration-150"
                style={{
                  width: `${Math.round(
                    (actionProgress.completed /
                      Math.max(actionProgress.total, 1)) *
                      100,
                  )}%`,
                }}
              />
            </div>
          </div>
        )}

        <div className="mt-1 flex flex-wrap items-end justify-between gap-3 border-b border-border">
          <div
            role="tablist"
            aria-label="View"
            className="-mb-px flex flex-wrap items-end gap-1"
          >
            {[
              ["list", "Failures"] as const,
              ["endpoint", "Group by endpoint"] as const,
              ["error", "Group by error"] as const,
              ...(histogram?.classificationsAvailable
                ? CLASSIFICATION_TABS
                : []),
            ].map(([tabKey, label]) => (
              <button
                key={tabKey}
                type="button"
                role="tab"
                aria-selected={view === tabKey}
                className={tabClass(view === tabKey)}
                onClick={() => narrow({ view: tabKey })}
              >
                {label}
              </button>
            ))}
          </div>
          {view === "list" && (
            <div className="flex flex-wrap items-center gap-4 pb-2 text-[13.5px]">
              <label className="inline-flex cursor-pointer select-none items-center gap-2 text-muted-foreground">
                <Checkbox
                  checked={hideReported}
                  onChange={(e) => setHideReported(e.target.checked)}
                  aria-label="Hide reported failures"
                />
                Hide reported
              </label>
              {applied.display === "table" && (
                <ColumnChooser
                  columns={COLUMNS}
                  hidden={hiddenColumns}
                  onToggle={toggleColumn}
                  onReset={resetColumns}
                />
              )}
              <span className="text-muted-foreground">
                {applied.display === "table" ? (
                  <>
                    <b className="text-foreground">Default:</b> newest first
                    (click headers to sort loaded rows)
                  </>
                ) : (
                  <>
                    <b className="text-foreground">Sort:</b> newest first (by
                    last failure)
                  </>
                )}
              </span>
            </div>
          )}
        </div>

        {errorTextRefusal ? (
          <div
            role="alert"
            className="flex flex-wrap items-center justify-between gap-3 rounded-nb-md border border-border bg-card p-6"
          >
            <div>
              <p className="m-0 font-semibold">
                You can&apos;t search by error text
              </p>
              <p className="m-0 mt-1 text-sm text-muted-foreground">
                {errorTextRefusal.message}
              </p>
            </div>
            <Button
              size="sm"
              variant="outline"
              colorScheme="primary"
              onClick={() => narrow({ errorText: "" })}
            >
              Clear error text
            </Button>
          </div>
        ) : view === "list" && searchError ? (
          <div
            role="alert"
            className="flex flex-wrap items-center justify-between gap-3 rounded-nb-md border border-border bg-card p-6"
          >
            <div>
              <p className="m-0 font-semibold">Search failed</p>
              <p className="m-0 mt-1 text-sm text-muted-foreground">
                {searchError.message}
              </p>
            </div>
            <Button
              size="sm"
              variant="outline"
              colorScheme="gray"
              onClick={() => setRefresh((n) => n + 1)}
            >
              Retry
            </Button>
          </div>
        ) : grouped && groupsError ? (
          <div
            role="alert"
            className="flex flex-wrap items-center justify-between gap-3 rounded-nb-md border border-border bg-card p-6"
          >
            <div>
              <p className="m-0 font-semibold">Could not group failures</p>
              <p className="m-0 mt-1 text-sm text-muted-foreground">
                {groupsError.message}
              </p>
            </div>
            <Button
              size="sm"
              variant="outline"
              colorScheme="gray"
              onClick={() => setRefresh((n) => n + 1)}
            >
              Retry
            </Button>
          </div>
        ) : grouped ? (
          <FailedErrorGroupsView
            key={groupingKey}
            resultsKey={groupsKey}
            groups={currentGroups}
            isLoading={groupsLoading || !currentGroups}
            grouping={view}
            onAct={(action, evs) => executeAct(action, evs)}
            onReport={(evs) => openReportModal(evs)}
            onOpen={(ev) => setOpen(`${ev.endpointId}/${ev.eventId}`)}
            openId={openId}
            expandEventId={expandErrorEventId}
            pausedEndpoints={pausedEndpoints}
            ticketLinkTemplate={ticketLinkTemplate}
            canAct={canAct}
            busy={busy}
          />
        ) : view === "endpoint" ? (
          <EndpointSummary
            totals={totals?.byEndpoint ?? []}
            windowTotals={winTotals}
            pausedEndpoints={pausedEndpoints}
            onShow={(endpointId) =>
              narrow({ endpointId: [endpointId], view: "list" })
            }
          />
        ) : !listLoading &&
          rows.length === 0 &&
          hideReported &&
          events.length > 0 ? (
          <EmptyState
            icon="◌"
            title={`All ${events.length.toLocaleString()} loaded failures are reported`}
            description={
              continuationToken
                ? "Unreported failures may exist on later pages, or you can show reported failures."
                : "Every matching failure in this window is marked as reported."
            }
            action={
              <div className="flex flex-wrap items-center justify-center gap-2">
                {continuationToken && (
                  <Button
                    size="sm"
                    variant="outline"
                    colorScheme="gray"
                    onClick={() => void fetchPage(continuationToken, true)}
                  >
                    Load more
                  </Button>
                )}
                <Button
                  size="sm"
                  variant="outline"
                  colorScheme="primary"
                  onClick={() => setHideReported(false)}
                >
                  Show reported
                </Button>
              </div>
            }
          />
        ) : !listLoading && rows.length === 0 ? (
          <EmptyState
            icon="◌"
            title="No failures match"
            description="No unresolved failures match these filters in this window. Try a wider range or fewer filters."
          />
        ) : applied.display !== "table" ? (
          <FailedItemList
            events={visible}
            blocked={blocked}
            pausedEndpoints={pausedEndpoints}
            ticketLinkTemplate={ticketLinkTemplate}
            canAct={canAct}
            busy={busy}
            selected={selected}
            onSelectedChange={setSelected}
            onAct={(action, targets) => requestAct(action, targets)}
            onReport={openReportModal}
            onOpen={(e) => setOpen(failureIdOf(e))}
            openId={openId}
            onNarrow={(field, value) => narrow({ [field]: value })}
            hasMore={!!continuationToken}
            isLoading={listLoading}
            onLoadMore={() => {
              if (continuationToken && !listLoading)
                void fetchPage(continuationToken, true);
            }}
          />
        ) : (
          <DataTable
            headCells={headCells}
            headActions={headActions}
            rows={rows}
            withCheckboxes={true}
            rowActions="menu"
            noDataMessage="No failures"
            isLoading={listLoading}
            count={rows.length}
            hideDense={true}
            dataRowsPerPage={20}
            onPageChange={() => {
              if (continuationToken && !listLoading)
                void fetchPage(continuationToken, true);
            }}
            hasMoreRows={!!continuationToken}
            fixedWidth={"-webkit-fill-available"}
          />
        )}
      </div>

      <SidePanel
        isOpen={!!openTarget}
        onClose={() => setOpen(undefined)}
        label="Transaction details"
      >
        {openTarget && (
          <FailureDetailPanel
            key={`${openId}:${panelRefresh}`}
            endpointId={openTarget.endpointId}
            eventId={openTarget.eventId}
            canAct={canAct(openTarget.endpointId)}
            busy={busy}
            isEndpointPaused={isEndpointPaused(
              pausedEndpoints,
              openTarget.endpointId,
            )}
            position={
              openIndex >= 0
                ? {
                    index: openIndex + 1,
                    total: visible.length,
                    more: !!continuationToken,
                  }
                : undefined
            }
            onPrevious={onPreviousFailure}
            onNext={onNextFailure}
            onClose={() => setOpen(undefined)}
            onAct={actFromPanel}
            onReport={(e) => openReportModal([e])}
            onChanged={() => setRefresh((n) => n + 1)}
            onShowSimilar={showSimilar}
          />
        )}
      </SidePanel>

      <FailedActionConfirmModal
        isOpen={!!pendingConfirm}
        action={pendingConfirm?.action ?? "Resubmit"}
        count={pendingConfirm?.targets.length ?? 0}
        note={pendingConfirm?.note}
        onClose={() => setPendingConfirm(undefined)}
        onConfirm={() => {
          if (!pendingConfirm) return;
          const { action, targets, advancePanelTo } = pendingConfirm;
          setPendingConfirm(undefined);
          executeAct(action, targets, advancePanelTo);
        }}
      />

      <ReportFailuresModal
        isOpen={!!reportModal}
        count={reportModal?.targets.length ?? 0}
        initialTicketId={reportModal?.initialTicketId}
        canClear={reportModal?.canClear}
        keepsExistingTickets={reportModal?.onlyIfUnmarked}
        onClose={() => setReportModal(undefined)}
        onSubmit={(reported, ticketId) => {
          if (!reportModal) return;
          const { targets, onlyIfUnmarked } = reportModal;
          setReportModal(undefined);
          executeReport(targets, reported, ticketId, onlyIfUnmarked);
        }}
      />
    </Page>
  );
}

function EndpointSummary({
  totals,
  windowTotals,
  pausedEndpoints,
  onShow,
}: {
  totals: api.FailedEndpointTotals[];
  windowTotals?: WindowTotals;
  pausedEndpoints: ReadonlySet<string>;
  onShow: (endpointId: string) => void;
}) {
  const cell = "px-3 py-2.5";

  if (windowTotals) {
    const items = windowTotals.byEndpoint;
    if (items.length === 0) {
      return (
        <EmptyState
          icon="◌"
          title="No failures in this window"
          description="No endpoint has unresolved failures in the selected histogram window."
        />
      );
    }
    return (
      <div className="flex flex-col gap-2">
        <p className="m-0 text-xs text-muted-foreground">
          Showing endpoint totals for the selected histogram window (clear the
          list window for full-range status breakdown).
        </p>
        <table className="w-full border-collapse text-sm">
          <thead>
            <tr className="border-b border-border bg-muted text-left font-mono text-[11px] uppercase tracking-wide text-muted-foreground">
              <th className={cn(cell, "font-medium")}>Endpoint</th>
              <th className={cn(cell, "font-medium text-right")}>
                In selected window
              </th>
              <th className={cell} />
            </tr>
          </thead>
          <tbody>
            {items.map((t) => {
              const paused = isEndpointPaused(pausedEndpoints, t.endpointId);
              return (
                <tr key={t.endpointId} className="border-b border-border">
                  <td className={cell}>
                    <span className="inline-flex items-center gap-2">
                      <Link
                        to={`/Endpoints/Details/${t.endpointId}?status=Failed&status=DeadLettered&status=Unsupported`}
                        className="font-semibold hover:underline"
                      >
                        {t.endpointId}
                      </Link>
                      {paused && (
                        <Badge
                          variant="warning"
                          size="sm"
                          withDot={false}
                          title="Receive is paused on this endpoint"
                        >
                          Paused
                        </Badge>
                      )}
                    </span>
                  </td>
                  <td
                    className={cn(cell, "text-right font-mono font-semibold")}
                  >
                    {t.total.toLocaleString()}
                  </td>
                  <td className={cn(cell, "text-right")}>
                    <button
                      type="button"
                      onClick={() => onShow(t.endpointId)}
                      className="rounded-md border border-border-strong px-3 py-1 text-[12px] font-semibold hover:bg-accent"
                    >
                      Show failures
                    </button>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    );
  }

  if (totals.length === 0) {
    return (
      <EmptyState
        icon="◌"
        title="No failures in this window"
        description="No endpoint has unresolved failures matching these filters."
      />
    );
  }

  return (
    <table className="w-full border-collapse text-sm">
      <thead>
        <tr className="border-b border-border bg-muted text-left font-mono text-[11px] uppercase tracking-wide text-muted-foreground">
          <th className={cn(cell, "font-medium")}>Endpoint</th>
          <th className={cn(cell, "font-medium text-right")}>Failed</th>
          <th className={cn(cell, "font-medium text-right")}>DeadLettered</th>
          <th className={cn(cell, "font-medium text-right")}>Unsupported</th>
          <th className={cn(cell, "font-medium text-right")}>Total</th>
          <th className={cell} />
        </tr>
      </thead>
      <tbody>
        {totals.map((t) => {
          const paused = isEndpointPaused(pausedEndpoints, t.endpointId);
          return (
            <tr key={t.endpointId} className="border-b border-border">
              <td className={cell}>
                <span className="inline-flex items-center gap-2">
                  <Link
                    to={`/Endpoints/Details/${t.endpointId}?status=Failed&status=DeadLettered&status=Unsupported`}
                    className="font-semibold hover:underline"
                  >
                    {t.endpointId}
                  </Link>
                  {paused && (
                    <Badge
                      variant="warning"
                      size="sm"
                      withDot={false}
                      title="Receive is paused on this endpoint"
                    >
                      Paused
                    </Badge>
                  )}
                </span>
              </td>
              <td className={cn(cell, "text-right font-mono")}>{t.failed}</td>
              <td className={cn(cell, "text-right font-mono")}>
                {t.deadLettered}
              </td>
              <td className={cn(cell, "text-right font-mono")}>
                {t.unsupported}
              </td>
              <td className={cn(cell, "text-right font-mono font-semibold")}>
                {(t.failed ?? 0) + (t.deadLettered ?? 0) + (t.unsupported ?? 0)}
              </td>
              <td className={cn(cell, "text-right")}>
                <button
                  type="button"
                  onClick={() => onShow(t.endpointId!)}
                  className="rounded-md border border-border-strong px-3 py-1 text-[12px] font-semibold hover:bg-accent"
                >
                  Show failures
                </button>
              </td>
            </tr>
          );
        })}
      </tbody>
    </table>
  );
}
