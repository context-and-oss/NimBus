import * as React from "react";
import * as api from "api-client";
import { Link } from "react-router-dom";
import { Badge } from "components/ui/badge";
import { EmptyState } from "components/ui/empty-state";
import TruncatedGuid from "components/common/truncated-guid";
import { formatMoment } from "functions/endpoint.functions";
import { CoverageBar } from "components/insights/coverage-bar";
import {
  causeLabel,
  enrichmentMessage,
  guidanceLabel,
} from "components/insights/insights-labels";
import { FailedActionConfirmModal } from "components/failed-messages/failed-action-modals";
import { failureRouteOf } from "components/failed-messages/failed-item-list";
import { isEndpointPaused } from "functions/failed-messages.functions";
import { reportedCellState } from "functions/reported.functions";
import { cn } from "lib/utils";

/** What the top level of the grouping is. */
export type FailedGrouping = "error" | "cause" | "guidance" | "origin";

export const GROUPING_PERSPECTIVE: Record<
  FailedGrouping,
  api.InsightsPerspective
> = {
  error: api.InsightsPerspective.ErrorPattern,
  cause: api.InsightsPerspective.Cause,
  guidance: api.InsightsPerspective.Guidance,
  origin: api.InsightsPerspective.FaultOrigin,
};

const GROUPING_HEADER: Record<FailedGrouping, string> = {
  error: "Error",
  cause: "Likely cause",
  guidance: "Recovery guidance",
  origin: "Fault origin",
};

// Saved guidance is a record of the analysis, not a current instruction.
export const SAVED_RESULT_NOTE =
  "Saved results describe each failure when it was analyzed.";

export interface FailedErrorGroupsProps {
  groups: api.FailedErrorGroups | undefined;
  isLoading: boolean;
  /** Identifies the search and time window of the groups; a change drops a pending confirmation. */
  resultsKey?: string;
  /** The grouping asked for; without saved classifications the groups are error groups. */
  grouping?: FailedGrouping;
  /** Resubmits or skips the given failures; resolves once the requests were sent. */
  onAct: (action: "Resubmit" | "Skip", events: api.FailedEventRef[]) => void;
  /** Marks the given failures as reported. */
  onReport?: (events: api.FailedEventRef[]) => void;
  /** Opens a failure in the side panel on plain click. */
  onOpen?: (ev: api.FailedEventRef) => void;
  /** Currently open failure (`${endpointId}/${eventId}`), highlighted in expanded rows. */
  openId?: string;
  /** Event id to auto-expand on load (e.g. from "Show similar" in the detail panel). */
  expandEventId?: string;
  /** Lower-cased endpoint IDs whose receive subscription is disabled. */
  pausedEndpoints?: ReadonlySet<string>;
  /** Site-level ticket deep-link template (optional). */
  ticketLinkTemplate?: string;
  /** Whether the current user can run mutating actions on an endpoint. */
  canAct?: (endpointId: string | undefined) => boolean;
  /** Disables action triggers while a batch command is in flight. */
  busy?: boolean;
}

const statusVariant = (status: string | undefined) =>
  status === "DeadLettered"
    ? "deadlettered"
    : status === "Unsupported"
      ? "unsupported"
      : "failed";

const chevron = (open: boolean) => (
  <span
    aria-hidden
    className="inline-block w-3 text-[10px] text-muted-foreground"
  >
    {open ? "▼" : "▶"}
  </span>
);

function Chips({
  values,
  variant,
  pausedEndpoints,
}: {
  values: string[] | undefined;
  variant: "default" | "info";
  pausedEndpoints?: ReadonlySet<string>;
}) {
  const list = values ?? [];
  const shown = list.slice(0, 2);
  return (
    <div className="flex flex-wrap gap-1">
      {shown.map((v) => {
        const paused =
          pausedEndpoints && isEndpointPaused(pausedEndpoints, v);
        return (
          <Badge
            key={v}
            variant={paused ? "warning" : variant}
            size="sm"
            withDot={variant === "info" && !paused}
            title={paused ? `${v} (receive paused)` : undefined}
          >
            {v}
            {paused ? " · paused" : ""}
          </Badge>
        );
      })}
      {list.length > shown.length && (
        <span
          className="text-[11px] text-muted-foreground"
          title={list.slice(2).join(", ")}
        >
          +{list.length - shown.length}
        </span>
      )}
    </div>
  );
}

interface PendingConfirm {
  action: "Resubmit" | "Skip";
  events: api.FailedEventRef[];
  note?: string;
}

function GroupActions({
  events,
  canAct,
  busy,
  onTrigger,
  onReport,
}: {
  events: api.FailedEventRef[];
  canAct: (endpointId: string | undefined) => boolean;
  busy: boolean;
  onTrigger: (action: "Resubmit" | "Skip", writable: api.FailedEventRef[], skippedCount: number) => void;
  onReport?: (writable: api.FailedEventRef[]) => void;
}) {
  const writable = events.filter((ev) => canAct(ev.endpointId));
  const skippedCount = events.length - writable.length;
  const disabled = busy || writable.length === 0;
  const disabledTitle =
    writable.length === 0
      ? "Requires Contributor access on these endpoints"
      : undefined;

  const act = (action: "Resubmit" | "Skip") => (e: React.MouseEvent) => {
    e.stopPropagation();
    if (disabled) return;
    onTrigger(action, writable, skippedCount);
  };

  return (
    <div className="flex justify-end gap-1.5 whitespace-nowrap">
      <button
        type="button"
        disabled={disabled}
        title={disabledTitle}
        onClick={act("Resubmit")}
        className="rounded-md border border-primary-100 bg-primary-50 px-2 py-1 text-[12px] font-semibold text-primary-700 hover:bg-primary-100 disabled:cursor-not-allowed disabled:opacity-45"
      >
        Resubmit{writable.length > 1 ? ` ${writable.length}` : ""}
      </button>
      <button
        type="button"
        disabled={disabled}
        title={disabledTitle}
        onClick={act("Skip")}
        className="rounded-md border border-border px-2 py-1 text-[12px] font-semibold text-muted-foreground hover:text-foreground disabled:cursor-not-allowed disabled:opacity-45"
      >
        Skip
      </button>
      {onReport && (
        <button
          type="button"
          disabled={disabled}
          title={
            disabledTitle ??
            (events.length === 1 && events[0].isReported
              ? "Edit or clear reported ticket"
              : "Mark as reported")
          }
          onClick={(e) => {
            e.stopPropagation();
            if (!disabled) onReport(writable);
          }}
          className="rounded-md border border-border px-2 py-1 text-[12px] font-semibold text-muted-foreground hover:text-foreground disabled:cursor-not-allowed disabled:opacity-45"
        >
          {events.length === 1 && events[0].isReported ? "Reported…" : "Report"}
        </button>
      )}
    </div>
  );
}

function EnrichmentBanner({ text }: { text: string }) {
  return (
    <p
      role="status"
      className="mb-2 rounded-md border border-status-warning/40 bg-status-warning/10 px-4 py-3 text-sm"
    >
      {text}
    </p>
  );
}

// Failures listed per expanded pattern before "Show more".
const FAILURES_PER_PAGE = 20;

const allEvents = (group: api.FailedErrorGroup): api.FailedEventRef[] =>
  (group.subGroups ?? []).flatMap((s) => s.events ?? []);

const isInteractive = (target: EventTarget | null) =>
  target instanceof HTMLElement &&
  !!target.closest('a, button, input, [role="button"]');

/**
 * Failures grouped by error category or by their saved classification (likely cause, recovery
 * guidance, fault origin), then by normalized pattern, then the individual failures. Every
 * level can be expanded and resubmitted, skipped, or reported as a whole.
 */
export default function FailedErrorGroupsView({
  groups,
  isLoading,
  resultsKey,
  grouping: requested = "error",
  onAct,
  onReport,
  onOpen,
  openId,
  expandEventId,
  pausedEndpoints,
  ticketLinkTemplate,
  canAct = () => true,
  busy = false,
}: FailedErrorGroupsProps) {
  const enriched =
    groups?.enrichment === api.InsightsEnrichmentStatus.Available;
  // Without saved classifications the server groups by error, whatever was asked for.
  const grouping: FailedGrouping = groups && !enriched ? "error" : requested;
  const note = grouping === "error" ? undefined : SAVED_RESULT_NOTE;
  // Off is a deployment choice and needs no explanation; the other states are worth one.
  const banner =
    groups &&
    !enriched &&
    groups.enrichment !== api.InsightsEnrichmentStatus.Disabled
      ? enrichmentMessage(groups.enrichment, groups.enrichmentLimit)
      : undefined;
  const [openGroups, setOpenGroups] = React.useState<Set<string>>(new Set());
  const [openPatterns, setOpenPatterns] = React.useState<Set<string>>(
    new Set(),
  );
  const [shownCounts, setShownCounts] = React.useState<Record<string, number>>(
    {},
  );
  const [pendingConfirm, setPendingConfirm] = React.useState<PendingConfirm>();
  React.useEffect(() => setPendingConfirm(undefined), [resultsKey]);

  // When navigated from "Show similar", automatically expand the group & pattern holding that
  // failure — once, so a later reload of the groups doesn't reopen what the operator collapsed.
  const expandedFor = React.useRef<string | undefined>(undefined);
  React.useEffect(() => {
    if (!expandEventId || !groups?.groups?.length) return;
    if (expandedFor.current === expandEventId) return;
    for (const g of groups.groups) {
      const gKey = g.groupKey ?? g.errorCategory ?? "";
      for (const sub of g.subGroups ?? []) {
        if ((sub.events ?? []).some((ev) => ev.eventId === expandEventId)) {
          expandedFor.current = expandEventId;
          setOpenGroups((prev) => new Set(prev).add(gKey));
          if ((g.subGroups?.length ?? 0) > 1) {
            const pKey = `${gKey}\u0000${sub.normalizedPattern}`;
            setOpenPatterns((prev) => new Set(prev).add(pKey));
          }
          return;
        }
      }
    }
  }, [expandEventId, groups]);

  const toggle = (
    setter: React.Dispatch<React.SetStateAction<Set<string>>>,
    key: string,
  ) =>
    setter((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });

  const handleTrigger = (
    action: "Resubmit" | "Skip",
    writable: api.FailedEventRef[],
    skippedCount: number,
  ) => {
    const notes: string[] = [];
    if (note) notes.push(note);
    if (skippedCount > 0) {
      notes.push(
        `${skippedCount} failure${skippedCount === 1 ? "" : "s"} on read-only endpoints will not be changed.`,
      );
    }
    const combinedNote = notes.length > 0 ? notes.join(" ") : undefined;
    // Always confirm Skip (destructive) or bulk Resubmit (>1); single Resubmit stays one-click.
    if (action === "Skip" || writable.length > 1) {
      setPendingConfirm({ action, events: writable, note: combinedNote });
      return;
    }
    onAct(action, writable);
  };

  if (isLoading && !groups) {
    return (
      <div
        className="h-40 animate-pulse rounded-md bg-muted"
        aria-label="Loading error groups"
      />
    );
  }

  const list = groups?.groups ?? [];
  if (list.length === 0) {
    return (
      <>
        {banner && <EnrichmentBanner text={banner} />}
        <EmptyState
          icon="◌"
          title="No failures to group"
          description="No unresolved failures match these filters in this window."
        />
      </>
    );
  }

  const cell = "px-3 py-2 align-top";
  const eventRow = (ev: api.FailedEventRef, indent: string) => {
    const rowId = `${ev.endpointId}/${ev.eventId}`;
    const route = failureRouteOf(ev);
    const isRowOpen = openId === rowId;
    const reportState = reportedCellState({
      isReported: ev.isReported,
      ticketId: ev.ticketId ?? undefined,
      reportedBy: ev.reportedBy ?? undefined,
      reportedAtFormatted: ev.reportedAtUtc
        ? formatMoment(ev.reportedAtUtc)
        : undefined,
      ticketLinkTemplate,
    });
    return (
      <tr
        key={rowId}
        onClick={(e) => {
          if (!onOpen || isInteractive(e.target)) return;
          if (window.getSelection()?.toString()) return;
          onOpen(ev);
        }}
        className={cn(
          "group border-b border-border bg-muted/30",
          onOpen && "cursor-pointer hover:bg-muted/60",
          isRowOpen &&
            "bg-primary-50 ring-2 ring-inset ring-primary dark:bg-primary-900/30",
        )}
      >
        {/* Cells line up with the group columns: failure | – | endpoint | event type | updated | error */}
        <td className={cn(cell, indent)}>
          <span className="flex min-w-0 flex-wrap items-center gap-2">
            <Link
              to={route}
              onClick={(e) => {
                if (
                  !onOpen ||
                  e.metaKey ||
                  e.ctrlKey ||
                  e.shiftKey ||
                  e.button !== 0
                )
                  return;
                e.preventDefault();
                onOpen(ev);
              }}
              className="font-mono text-[12px] text-primary-700 hover:underline"
            >
              {(ev.eventId ?? "").slice(0, 8)}…
            </Link>
            <Badge variant={statusVariant(ev.resolutionStatus)} size="sm">
              {ev.resolutionStatus}
            </Badge>
            {reportState.kind === "ticket" &&
              (reportState.href ? (
                <a
                  href={reportState.href}
                  target="_blank"
                  rel="noopener noreferrer"
                  title={`${reportState.tooltip} — open ${reportState.ticketId}`}
                  onClick={(e) => e.stopPropagation()}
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
              ))}
            {reportState.kind === "done" && (
              <Badge
                variant="info"
                size="sm"
                withDot={false}
                title={reportState.tooltip}
              >
                Reported
              </Badge>
            )}
          </span>
          {(ev.category || ev.guidance) && (
            <div className="mt-1 truncate text-[11.5px] text-muted-foreground">
              {[
                causeLabel(ev.category ?? undefined),
                guidanceLabel(ev.guidance ?? undefined),
              ]
                .filter(Boolean)
                .join(" · ")}
            </div>
          )}
        </td>
        <td className={cell} />
        <td className={cn(cell, "truncate")}>
          <Link
            to={`/Endpoints/Details/${ev.endpointId}`}
            className="text-[13px] font-semibold hover:underline"
          >
            {ev.endpointId}
          </Link>
        </td>
        <td className={cell}>
          <div className="truncate text-[12px]">{ev.eventTypeId}</div>
          <TruncatedGuid guid={ev.sessionId} />
        </td>
        <td className={cn(cell, "whitespace-nowrap font-mono text-[12px]")}>
          {formatMoment(ev.updatedAt, true)}
        </td>
        <td
          className={cn(
            cell,
            "truncate font-mono text-[12px] text-status-danger-ink",
          )}
          title={ev.errorText ?? ""}
        >
          {ev.errorText}
        </td>
        <td className={cell}>
          <GroupActions
            events={[ev]}
            canAct={canAct}
            busy={busy}
            onTrigger={handleTrigger}
            onReport={onReport}
          />
        </td>
      </tr>
    );
  };

  // A pattern can hold hundreds of failures; show a page at a time.
  const eventRows = (
    events: api.FailedEventRef[],
    indent: string,
    key: string,
  ) => {
    const limit = shownCounts[key] ?? FAILURES_PER_PAGE;
    const rest = events.length - limit;
    return [
      ...events.slice(0, limit).map((ev) => eventRow(ev, indent)),
      rest > 0 && (
        <tr key={`${key}/more`} className="border-b border-border bg-muted/30">
          <td colSpan={7} className={cn(cell, indent)}>
            <button
              type="button"
              className="text-[12.5px] font-semibold text-primary-700 hover:underline"
              onClick={() =>
                setShownCounts((prev) => ({
                  ...prev,
                  [key]: limit + FAILURES_PER_PAGE,
                }))
              }
            >
              Show {Math.min(rest, FAILURES_PER_PAGE)} more
              {rest > FAILURES_PER_PAGE && ` (${rest} remaining)`}
            </button>
          </td>
        </tr>
      ),
    ];
  };

  return (
    <div className="overflow-x-auto">
      {banner && <EnrichmentBanner text={banner} />}
      {groups?.truncated && (
        <p className="mb-2 text-[13px] text-status-warning-ink">
          Grouped the newest {groups.total?.toLocaleString()} failures only —
          narrow the filters to group the rest.
        </p>
      )}
      {groups?.coverage && (
        <div className="mb-2 flex flex-wrap items-center gap-x-4 gap-y-1 text-[13px] text-muted-foreground">
          <CoverageBar coverage={groups.coverage} />
          {groups.analysisAvailable === false && (
            <span>
              Agents can&apos;t record new classifications in this deployment;
              saved results are shown.
            </span>
          )}
        </div>
      )}
      <table className="w-full table-fixed border-collapse text-sm">
        <colgroup>
          <col className="w-[24%]" />
          <col className="w-[72px]" />
          <col className="w-[14%]" />
          <col className="w-[16%]" />
          <col className="w-[128px]" />
          <col />
          <col className="w-[220px]" />
        </colgroup>
        <thead>
          <tr className="border-b border-border bg-muted text-left font-mono text-[11px] uppercase tracking-wide text-muted-foreground">
            <th className="px-3 py-2 font-medium">
              {GROUPING_HEADER[grouping]}
            </th>
            <th className="px-3 py-2 font-medium">Count</th>
            <th className="px-3 py-2 font-medium">Endpoints</th>
            <th className="px-3 py-2 font-medium">Event types</th>
            <th className="px-3 py-2 font-medium">Latest</th>
            <th className="px-3 py-2 font-medium">Example error</th>
            <th className="px-3 py-2 font-medium" />
          </tr>
        </thead>
        <tbody>
          {list.map((group) => {
            const groupKey = group.groupKey ?? group.errorCategory ?? "";
            const groupTitle = group.label ?? group.errorCategory ?? "";
            const groupOpen = openGroups.has(groupKey);
            const subs = group.subGroups ?? [];
            // A category with one pattern expands straight to its failures.
            const single = subs.length === 1;
            return (
              <React.Fragment key={groupKey}>
                <tr
                  className="cursor-pointer border-b border-border hover:bg-accent"
                  onClick={() => toggle(setOpenGroups, groupKey)}
                  aria-expanded={groupOpen}
                >
                  <td className={cell}>
                    <span
                      className={cn(
                        "flex min-w-0 items-start gap-1",
                        grouping === "error"
                          ? "font-mono text-[12px]"
                          : "text-[13.5px] font-semibold",
                      )}
                    >
                      {chevron(groupOpen)}
                      <span className="truncate" title={groupTitle}>
                        {groupTitle}
                      </span>
                    </span>
                    {!single && (
                      <div className="ml-4 text-[11px] text-muted-foreground">
                        {subs.length} patterns
                      </div>
                    )}
                    {group.coverage && (
                      <div className="ml-4 mt-1">
                        <CoverageBar coverage={group.coverage} compact />
                      </div>
                    )}
                  </td>
                  <td className={cell}>
                    <Badge variant="failed" size="sm">
                      {group.count}
                    </Badge>
                  </td>
                  <td className={cell}>
                    <Chips
                      values={group.endpoints}
                      variant="default"
                      pausedEndpoints={pausedEndpoints}
                    />
                  </td>
                  <td className={cell}>
                    <Chips values={group.eventTypes} variant="info" />
                  </td>
                  <td
                    className={cn(
                      cell,
                      "whitespace-nowrap font-mono text-[12px]",
                    )}
                  >
                    {formatMoment(group.latestOccurrence, true)}
                  </td>
                  <td
                    className={cn(
                      cell,
                      "truncate text-[12px] text-muted-foreground",
                    )}
                    title={group.exampleErrorText}
                  >
                    {group.exampleErrorText}
                  </td>
                  <td className={cell}>
                    <GroupActions
                      events={allEvents(group)}
                      canAct={canAct}
                      busy={busy}
                      onTrigger={handleTrigger}
                      onReport={onReport}
                    />
                  </td>
                </tr>
                {groupOpen &&
                  single &&
                  eventRows(subs[0].events ?? [], "pl-8", groupKey)}
                {groupOpen &&
                  !single &&
                  subs.map((sub) => {
                    const patternKey = `${groupKey}\u0000${sub.normalizedPattern}`;
                    const patternOpen = openPatterns.has(patternKey);
                    return (
                      <React.Fragment key={patternKey}>
                        <tr
                          className="cursor-pointer border-b border-border bg-muted/50 hover:bg-accent"
                          onClick={() => toggle(setOpenPatterns, patternKey)}
                          aria-expanded={patternOpen}
                        >
                          <td className={cn(cell, "pl-8")}>
                            <span className="flex min-w-0 items-start gap-1 font-mono text-[12px] text-muted-foreground">
                              {chevron(patternOpen)}
                              <span
                                className="truncate"
                                title={sub.normalizedPattern}
                              >
                                {sub.normalizedPattern}
                              </span>
                            </span>
                          </td>
                          <td className={cell}>
                            <Badge variant="failed" size="sm">
                              {sub.count}
                            </Badge>
                          </td>
                          <td className={cell}>
                            <Chips
                              values={sub.endpoints}
                              variant="default"
                              pausedEndpoints={pausedEndpoints}
                            />
                          </td>
                          <td className={cell}>
                            <Chips values={sub.eventTypes} variant="info" />
                          </td>
                          <td
                            className={cn(
                              cell,
                              "whitespace-nowrap font-mono text-[12px]",
                            )}
                          >
                            {formatMoment(sub.latestOccurrence, true)}
                          </td>
                          <td
                            className={cn(
                              cell,
                              "truncate text-[12px] text-muted-foreground",
                            )}
                            title={sub.exampleErrorText}
                          >
                            {sub.exampleErrorText}
                          </td>
                          <td className={cell}>
                            <GroupActions
                              events={sub.events ?? []}
                              canAct={canAct}
                              busy={busy}
                              onTrigger={handleTrigger}
                              onReport={onReport}
                            />
                          </td>
                        </tr>
                        {patternOpen &&
                          eventRows(sub.events ?? [], "pl-14", patternKey)}
                      </React.Fragment>
                    );
                  })}
              </React.Fragment>
            );
          })}
        </tbody>
      </table>

      <FailedActionConfirmModal
        isOpen={!!pendingConfirm}
        action={pendingConfirm?.action ?? "Resubmit"}
        count={pendingConfirm?.events.length ?? 0}
        note={pendingConfirm?.note}
        onClose={() => setPendingConfirm(undefined)}
        onConfirm={() => {
          if (!pendingConfirm) return;
          const { action, events } = pendingConfirm;
          setPendingConfirm(undefined);
          onAct(action, events);
        }}
      />
    </div>
  );
}
