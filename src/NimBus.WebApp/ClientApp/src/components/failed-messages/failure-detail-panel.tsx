import ResubmitEditor from "components/event-details/resubmit-editor";
import { getResubmitPayload } from "functions/resubmit.functions";
import * as React from "react";
import * as api from "api-client";
import { Link } from "react-router-dom";
import moment from "moment";
import { formatMoment } from "functions/endpoint.functions";
import IntelligenceCard from "components/event-details/intelligence-card";
import { Badge } from "components/ui/badge";
import { Button } from "components/ui/button";
import { Textarea } from "components/ui/textarea";
import { TimingBar } from "components/ui/timing-bar";
import FlowGantt from "components/failed-messages/flow-gantt";
import type { FailureAction } from "components/failed-messages/failed-item-list";
import {
  STATUS_COLORS,
  errorTextOf,
  formatAge,
} from "functions/failed-messages.functions";
import {
  buildFlowRows,
  formatSpan,
  type FlowRow,
} from "functions/flow-gantt.functions";
import { notifyError, notifySuccess } from "functions/notifications.functions";
import { reportedCellState } from "functions/reported.functions";
import { useEndpointTicketLinkTemplate } from "hooks/app-status";
import { copyToClipboard } from "lib/clipboard";

// Blocked siblings shown in the panel; Event Details pages through the rest.
const BLOCKED_PREVIEW = 5;

export interface FailureDetailPanelProps {
  endpointId: string;
  eventId: string;
  /** Whether the current user has Contributor access on this endpoint. */
  canAct?: boolean;
  /** Disables action triggers while a batch command is in flight on the parent page. */
  busy?: boolean;
  /** True when receive is paused on this endpoint. */
  isEndpointPaused?: boolean;
  /** 1-based place of this failure in the loaded list, when it is in it. */
  position?: { index: number; total: number; more: boolean };
  onPrevious?: () => void;
  onNext?: () => void;
  onClose: () => void;
  onAct: (action: FailureAction, event: api.Event) => void;
  /** Opens the ticket-report modal for this failure. */
  onReport?: (event: api.Event) => void;
  /** Notifies the parent list after an in-panel mutation (e.g. Resubmit with changes). */
  onChanged?: () => void;
  /** Shows this failure's endpoint in the Group by error view. */
  onShowSimilar: (event: api.Event) => void;
}

interface PanelData {
  event: api.Event;
  history: api.Message[];
  audits: api.MessageAudit[];
  blocked?: api.BlockedEventsPage;
}

const stamp = (m: moment.Moment | undefined, withMs = false) =>
  m ? formatMoment(m, !withMs) : "—";

const prettyJson = (raw: string | undefined) => {
  if (!raw) return undefined;
  try {
    return JSON.stringify(JSON.parse(raw), null, 2);
  } catch {
    return raw;
  }
};

const isFailure = (status: string | undefined) =>
  ["failed", "deadlettered", "unsupported"].includes(
    (status ?? "").toLowerCase(),
  );

/** The entry the panel opens on: the latest error, else the latest entry. */
export function defaultFlowRow(rows: FlowRow[]): FlowRow | undefined {
  return [...rows].reverse().find((r) => r.kind === "error") ?? rows.at(-1);
}

/**
 * One failure in place, after Application Insights' end-to-end transaction details: its
 * message flow on a time axis, the selected entry's exception, failure intelligence,
 * properties, blocked siblings, comment box and payload, with Resubmit, Skip and Report.
 */
export default function FailureDetailPanel({
  endpointId,
  eventId,
  canAct: hasWriteAccess = true,
  busy = false,
  isEndpointPaused = false,
  position,
  onPrevious,
  onNext,
  onClose,
  onAct,
  onReport,
  onChanged,
  onShowSimilar,
}: FailureDetailPanelProps) {
  const routeGeneration = React.useRef(0);
  const [editorOpen, setEditorOpen] = React.useState(false);
  const [eventTypes, setEventTypes] = React.useState<api.EventType[]>([]);
  const [acceptedFor, setAcceptedFor] = React.useState<string>();
  const [data, setData] = React.useState<PanelData>();
  const [loadError, setLoadError] = React.useState<string>();
  const [selectedKey, setSelectedKey] = React.useState<string>();
  const ticketLinkTemplate = useEndpointTicketLinkTemplate(endpointId);

  React.useEffect(() => {
    let cancelled = false;
    const generation = ++routeGeneration.current;
    setData(undefined);
    setEditorOpen(false);
    setEventTypes([]);
    setAcceptedFor(undefined);
    setLoadError(undefined);
    setSelectedKey(undefined);
    const client = new api.Client(api.CookieAuth());
    (async () => {
      try {
        const [event, history, audits] = await Promise.all([
          client.getEventId(eventId, endpointId),
          client.getEventDetailsHistoryId(eventId, endpointId).catch(() => []),
          client.getMessageAuditsEventId(eventId).catch(() => []),
        ]);
        const blocked =
          isFailure(event.resolutionStatus) && event.sessionId
            ? await client
                .getEventBlockedId(
                  event.endpointId ?? endpointId,
                  event.sessionId,
                  0,
                  BLOCKED_PREVIEW,
                )
                .catch(() => undefined)
            : undefined;
        if (!cancelled) setData({ event, history, audits, blocked });
      } catch (e) {
        if (!cancelled)
          setLoadError(
            e instanceof Error ? e.message : "The failure could not be loaded.",
          );
      }
    })();
    return () => {
      cancelled = true;
      routeGeneration.current = generation + 1;
    };
  }, [endpointId, eventId]);

  React.useEffect(() => {
    if (!editorOpen) return;
    let active = true;
    new api.Client(api.CookieAuth())
      .getEventTypes()
      .then((types) => {
        if (active) setEventTypes(types);
      })
      .catch(() => {});
    return () => {
      active = false;
    };
  }, [editorOpen]);

  const flow = React.useMemo(
    () => buildFlowRows(data?.history ?? [], data?.audits ?? []),
    [data],
  );
  const selected =
    flow.rows.find((r) => r.key === selectedKey) ?? defaultFlowRow(flow.rows);

  const event = data?.event;
  const status = event?.resolutionStatus ?? "";
  const fullPage = `/Message/Index/${endpointId}/${eventId}/0?from=failed`;
  const blockedTotal = data?.blocked?.total ?? 0;
  const rawPayload =
    getResubmitPayload(data?.history) ??
    event?.messageContent?.eventContent?.eventJson;
  const payload = prettyJson(rawPayload);
  const canAct =
    hasWriteAccess &&
    !busy &&
    !!event?.lastMessageId &&
    isFailure(status) &&
    acceptedFor !== event.lastMessageId;
  const actionDisabledHint = !hasWriteAccess
    ? `Requires Contributor access on ${endpointId}`
    : busy
      ? "Another action is in progress"
      : undefined;
  const age = formatAge(event?.enqueuedTimeUtc);

  const resubmitWithChanges = async (body: api.ResubmitWithChanges) => {
    if (!event?.lastMessageId) return;
    const generation = routeGeneration.current;
    await new api.Client(api.CookieAuth()).postResubmitWithChangesEventIds(
      eventId,
      event.lastMessageId,
      body,
    );
    if (generation !== routeGeneration.current) return;
    setAcceptedFor(event.lastMessageId);
    setEditorOpen(false);
    onChanged?.();
  };

  const reloadAudits = React.useCallback(async () => {
    const generation = routeGeneration.current;
    try {
      const audits = await new api.Client(
        api.CookieAuth(),
      ).getMessageAuditsEventId(eventId);
      if (generation !== routeGeneration.current) return;
      setData((prev) => (prev ? { ...prev, audits } : prev));
    } catch {
      // keep existing audits on transient failure
    }
  }, [eventId]);

  const navButton =
    "inline-flex h-8 w-8 items-center justify-center rounded-nb-sm border border-border-strong text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-40";

  return (
    <>
      <header className="flex items-start justify-between gap-4 border-b border-border px-6 pb-3.5 pt-4">
        <div className="flex min-w-0 flex-col gap-1">
          <div className="font-mono text-[11px] text-muted-foreground">
            Failed / Transaction details
          </div>
          <h2 className="m-0 flex items-center gap-2.5 text-[21px] font-extrabold">
            <span
              aria-hidden="true"
              className="inline-block h-2.5 w-2.5 shrink-0 rounded-full"
              style={{
                background: STATUS_COLORS[status] ?? STATUS_COLORS.Failed,
              }}
            />
            <span className="truncate">
              {event?.eventTypeId ??
                (loadError ? "Unable to load failure" : "Loading…")}
              {status && ` — ${status.toUpperCase()}`}
            </span>
          </h2>
          <div className="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-[13px] text-muted-foreground">
            <span>
              Event{" "}
              <span className="font-mono text-foreground">{eventId}</span> on{" "}
              <b className="text-foreground">{endpointId}</b>
            </span>
            {age && (
              <>
                <span aria-hidden="true">·</span>
                <span
                  title={
                    event?.enqueuedTimeUtc
                      ? `First enqueued ${formatMoment(event.enqueuedTimeUtc)}`
                      : undefined
                  }
                >
                  Stuck <b className="text-foreground">{age}</b>
                </span>
              </>
            )}
          </div>
        </div>
        <div className="flex shrink-0 items-center gap-1.5">
          <button
            type="button"
            aria-label="Previous failure"
            disabled={!onPrevious}
            onClick={onPrevious}
            className={navButton}
          >
            <svg
              width="14"
              height="14"
              viewBox="0 0 24 24"
              fill="none"
              stroke="currentColor"
              strokeWidth="2.2"
              strokeLinecap="round"
              strokeLinejoin="round"
              aria-hidden="true"
            >
              <path d="M18 15l-6-6-6 6" />
            </svg>
          </button>
          <button
            type="button"
            aria-label="Next failure"
            disabled={!onNext}
            onClick={onNext}
            className={navButton}
          >
            <svg
              width="14"
              height="14"
              viewBox="0 0 24 24"
              fill="none"
              stroke="currentColor"
              strokeWidth="2.2"
              strokeLinecap="round"
              strokeLinejoin="round"
              aria-hidden="true"
            >
              <path d="M6 9l6 6 6-6" />
            </svg>
          </button>
          {position && (
            <span className="px-1 font-mono text-[12px] text-muted-foreground">
              {position.index} of {position.total}
              {position.more ? "+" : ""}
            </span>
          )}
          <Link
            to={fullPage}
            className="px-2 text-[13px] font-semibold text-primary-700 hover:underline"
          >
            Open full page
          </Link>
          <button
            type="button"
            aria-label="Close transaction details"
            onClick={onClose}
            className="inline-flex h-8 w-8 items-center justify-center rounded-nb-sm text-foreground hover:bg-muted"
          >
            <svg
              width="16"
              height="16"
              viewBox="0 0 24 24"
              fill="none"
              stroke="currentColor"
              strokeWidth="2.2"
              strokeLinecap="round"
              aria-hidden="true"
            >
              <path d="M6 6l12 12M18 6L6 18" />
            </svg>
          </button>
        </div>
      </header>

      <div className="flex flex-wrap items-center gap-2 border-b border-border bg-background px-6 py-3">
        <Button
          size="sm"
          colorScheme="primary"
          disabled={!canAct}
          title={actionDisabledHint}
          onClick={() => event && onAct("Resubmit", event)}
        >
          Resubmit
        </Button>
        <Button
          size="sm"
          variant="outline"
          colorScheme="gray"
          disabled={!canAct}
          title={actionDisabledHint}
          onClick={() => setEditorOpen(true)}
        >
          Resubmit with changes…
        </Button>
        <Button
          size="sm"
          variant="outline"
          colorScheme="gray"
          disabled={!canAct}
          title={actionDisabledHint}
          onClick={() => event && onAct("Skip", event)}
        >
          Skip
        </Button>
        {onReport && (
          <Button
            size="sm"
            variant="outline"
            colorScheme="gray"
            disabled={!event || !hasWriteAccess || busy}
            title={
              actionDisabledHint ??
              (event?.isReported
                ? "Edit or clear reported ticket"
                : "Mark this failure as reported")
            }
            onClick={() => event && onReport(event)}
          >
            {event?.isReported ? "Reported…" : "Report"}
          </Button>
        )}
        <span className="flex-1" />
        {isEndpointPaused && (
          <Badge
            variant="warning"
            size="md"
            withDot={false}
            title="Receive is paused on this endpoint"
          >
            Endpoint paused
          </Badge>
        )}
        {blockedTotal > 0 && (
          <Badge variant="warning" size="md" withDot={false}>
            {blockedTotal} blocked in session
          </Badge>
        )}
        {(event?.resubmitCount ?? 0) > 0 && (
          <Badge variant="info" size="md" withDot={false}>
            resubmitted {event?.resubmitCount}×
          </Badge>
        )}
        {event?.retryLimit !== undefined && event.retryLimit > 0 && (
          <Badge variant="default" size="md" withDot={false}>
            retries {event.retryCount ?? 0} / {event.retryLimit}
          </Badge>
        )}
      </div>

      {!hasWriteAccess && (
        <p
          role="status"
          className="m-0 border-b border-border bg-muted/50 px-6 py-2 text-xs text-muted-foreground"
        >
          Read-only view — Contributor access on <b>{endpointId}</b> is required
          to resubmit, skip, report or comment.
        </p>
      )}

      {editorOpen && (
        <ResubmitEditor
          payload={rawPayload}
          eventTypeId={event?.eventTypeId}
          eventTypes={eventTypes}
          onClose={() => setEditorOpen(false)}
          onSubmit={resubmitWithChanges}
        />
      )}
      {acceptedFor && (
        <p role="status" className="px-6 py-3 text-sm">
          Resubmission accepted. Processing continues in the background.
          {!onChanged && " Refresh the list to see the latest attempt."}
        </p>
      )}
      <div className="flex flex-1 flex-col gap-4 overflow-y-auto px-6 pb-6 pt-4">
        {loadError ? (
          <div role="alert" className="rounded-nb-md border border-border p-5">
            <p className="m-0 font-semibold">The failure could not be loaded</p>
            <p className="m-0 mt-1 text-sm text-muted-foreground">
              {loadError}
            </p>
          </div>
        ) : !data ? (
          <div aria-label="Loading failure" className="flex flex-col gap-3">
            <div className="h-48 animate-pulse rounded-nb-md bg-muted" />
            <div className="h-40 animate-pulse rounded-nb-md bg-muted" />
          </div>
        ) : (
          <>
            <FlowGantt
              rows={flow.rows}
              spanMs={flow.spanMs}
              hidden={flow.hidden}
              selectedKey={selected?.key}
              onSelect={(row) => setSelectedKey(row.key)}
              fullHistoryHref={fullPage}
            />

            <div className="grid grid-cols-1 gap-4 lg:grid-cols-[minmax(0,1fr)_360px]">
              <SelectedEntry row={selected} event={data.event} />
              <Properties
                event={data.event}
                ticketLinkTemplate={ticketLinkTemplate}
              />
            </div>

            {data.event.lastMessageId && (
              <IntelligenceCard
                endpointId={data.event.endpointId ?? endpointId}
                eventId={eventId}
                messageId={data.event.lastMessageId}
                resolutionStatus={status}
              />
            )}

            <div className="grid grid-cols-1 gap-4 lg:grid-cols-[minmax(0,1fr)_360px]">
              <section
                aria-label="Similar failures"
                className="flex flex-col gap-2 rounded-nb-md border border-border bg-background p-3.5"
              >
                <h3 className="m-0 text-[14.5px] font-bold">
                  Similar failures
                </h3>
                <p className="m-0 text-[13px] text-muted-foreground">
                  Failures with the same error pattern are grouped together on
                  this page.
                </p>
                <button
                  type="button"
                  onClick={() => onShowSimilar(data.event)}
                  className="self-start text-[13px] font-semibold text-primary-700 hover:underline"
                >
                  Show {endpointId}&apos;s failures grouped by error →
                </button>
              </section>
              <BlockedInSession
                page={data.blocked}
                endpointId={data.event.endpointId ?? endpointId}
                sessionId={data.event.sessionId}
              />
            </div>

            <PanelCommentBox
              eventId={eventId}
              canComment={hasWriteAccess}
              endpointId={endpointId}
              onSaved={reloadAudits}
            />

            <section
              aria-label="Payload"
              className="rounded-nb-md border border-border bg-background"
            >
              <div className="flex items-center gap-2.5 border-b border-border px-3.5 py-2.5">
                <h3 className="m-0 flex-1 text-[14.5px] font-bold">Payload</h3>
                {payload && (
                  <Button
                    size="xs"
                    variant="outline"
                    colorScheme="gray"
                    onClick={() =>
                      copyToClipboard(payload).then(
                        () => notifySuccess("Payload copied."),
                        () => notifyError("Clipboard access is not available."),
                      )
                    }
                  >
                    Copy
                  </Button>
                )}
              </div>
              {payload ? (
                <pre className="m-0 max-h-[320px] overflow-auto px-3.5 py-3 font-mono text-[12px] leading-relaxed text-foreground">
                  {payload}
                </pre>
              ) : (
                <p className="m-0 px-3.5 py-4 text-sm text-muted-foreground">
                  No payload stored for this event.
                </p>
              )}
            </section>
          </>
        )}
      </div>
    </>
  );
}

/** A toast-ready explanation of why saving a comment failed. */
function describeCommentError(caught: unknown): string {
  switch ((caught as { status?: number } | null)?.status) {
    case 403:
      return "You do not have permission to comment on this message.";
    case 404:
      return "The message was not found. Refresh and try again.";
    default:
      return "The comment could not be saved.";
  }
}

function PanelCommentBox({
  eventId,
  endpointId,
  canComment,
  onSaved,
}: {
  eventId: string;
  endpointId: string;
  canComment: boolean;
  onSaved: () => Promise<void>;
}) {
  const [comment, setComment] = React.useState("");
  const [saving, setSaving] = React.useState(false);

  const submit = async () => {
    const trimmed = comment.trim();
    if (!trimmed || !canComment) return;
    setSaving(true);
    try {
      const audit = new api.MessageAudit();
      audit.comment = trimmed;
      await new api.Client(api.CookieAuth()).postMessageAudit(eventId, audit);
      setComment("");
      notifySuccess("Comment added to the audit trail.");
      await onSaved();
    } catch (caught) {
      notifyError(describeCommentError(caught));
    } finally {
      setSaving(false);
    }
  };

  return (
    <section
      aria-label="Add comment"
      className="flex flex-col gap-2 rounded-nb-md border border-border bg-background p-3.5"
    >
      <div className="flex items-baseline justify-between gap-2">
        <label
          htmlFor="panel-triage-comment"
          className="text-[14.5px] font-bold text-foreground"
        >
          Comment
        </label>
        <span className="text-xs text-muted-foreground">
          Saved to the audit trail
        </span>
      </div>
      <Textarea
        id="panel-triage-comment"
        value={comment}
        disabled={!canComment || saving}
        onChange={(e) => setComment(e.target.value)}
        placeholder={
          canComment
            ? "Add a triage note or handoff comment…"
            : `Requires Contributor access on ${endpointId}`
        }
        rows={2}
      />
      <div className="flex justify-end">
        <Button
          size="xs"
          variant="outline"
          colorScheme="gray"
          disabled={!canComment || saving || !comment.trim()}
          onClick={() => void submit()}
        >
          {saving ? "Saving…" : "Add comment"}
        </Button>
      </div>
    </section>
  );
}

function SelectedEntry({
  row,
  event,
}: {
  row: FlowRow | undefined;
  event: api.Event;
}) {
  // Without history, show the error the event row carries.
  const errorText = row ? row.errorText : errorTextOf(event);
  const stackTrace = row
    ? row.stackTrace
    : event.messageContent?.errorContent?.exceptionStackTrace;
  const errorType = row
    ? row.message?.errorContent?.errorType
    : event.messageContent?.errorContent?.errorType;
  const hasTiming =
    event.queueTimeMs !== undefined || event.processingTimeMs !== undefined;

  return (
    <section
      aria-label="Selected entry"
      className="flex min-w-0 flex-col rounded-nb-md border border-border bg-background"
    >
      <div className="flex items-center justify-between gap-2 border-b border-border px-3.5 py-2.5">
        <h3 className="m-0 truncate text-[14.5px] font-bold">
          {row
            ? `${row.label} · ${moment(row.at).format("HH:mm:ss.SSS")}`
            : "Last error"}
        </h3>
        {row && (
          <span className="shrink-0 text-[11.5px] text-muted-foreground">
            selected in flow
          </span>
        )}
      </div>
      <div className="flex flex-col gap-3 px-3.5 py-3">
        {errorText ? (
          <div className="flex gap-2.5 rounded-nb-sm bg-status-danger-50 px-3 py-2.5 text-[13px] leading-snug text-status-danger-ink dark:bg-red-950/40 dark:text-red-200">
            <svg
              width="18"
              height="18"
              viewBox="0 0 24 24"
              fill="none"
              stroke="currentColor"
              strokeWidth="2"
              strokeLinecap="round"
              strokeLinejoin="round"
              aria-hidden="true"
              className="mt-px shrink-0"
            >
              <path d="M12 3l10 18H2z" />
              <path d="M12 10v5M12 18v.5" />
            </svg>
            <div className="min-w-0 wrap-break-word">
              {errorType && <b className="block">{errorType}</b>}
              {errorText}
            </div>
          </div>
        ) : row?.audit ? (
          <p className="m-0 text-[13px] text-foreground">
            {row.audit.comment || `${row.label} ${row.route}`}
          </p>
        ) : (
          <p className="m-0 text-[13px] text-muted-foreground">
            No error on this entry.
          </p>
        )}
        {stackTrace && (
          <div className="flex flex-col gap-1.5">
            <div className="text-[12px] font-bold text-muted-foreground">
              Call stack
            </div>
            <pre className="m-0 max-h-[260px] overflow-auto whitespace-pre-wrap wrap-break-word rounded-nb-sm bg-ink px-3 py-2.5 font-mono text-[11.5px] leading-relaxed text-[#EDE8DC]">
              {stackTrace}
            </pre>
          </div>
        )}
        {hasTiming && (
          <TimingBar
            segments={[
              {
                label: "Queue",
                display: formatSpan(event.queueTimeMs ?? 0),
                weight: event.queueTimeMs ?? 0,
                colorClass: "bg-ink-3",
              },
              {
                label: "Processing",
                display: formatSpan(event.processingTimeMs ?? 0),
                weight: event.processingTimeMs ?? 0,
                colorClass: "bg-status-info",
              },
            ]}
            trailing="last attempt"
          />
        )}
      </div>
    </section>
  );
}

function CopyableId({
  label,
  value,
}: {
  label: string;
  value: string | undefined;
}) {
  if (!value) return <>—</>;
  return (
    <span className="inline-flex items-start gap-1.5">
      <span className="font-mono text-[11.5px] break-all">{value}</span>
      <button
        type="button"
        aria-label={`Copy ${label.toLowerCase()}`}
        title={`Copy ${label}`}
        onClick={() =>
          void copyToClipboard(value).then(
            () => notifySuccess(`${label} copied.`),
            () => notifyError("Clipboard access is not available."),
          )
        }
        className="mt-0.5 shrink-0 cursor-pointer rounded-xs border-0 bg-transparent p-0.5 text-muted-foreground hover:text-foreground"
      >
        <svg
          aria-hidden="true"
          width="11"
          height="11"
          viewBox="0 0 16 16"
          fill="none"
        >
          <rect
            x="5"
            y="5"
            width="9"
            height="9"
            rx="1.5"
            stroke="currentColor"
            strokeWidth="1.4"
          />
          <path
            d="M3 11V3.5C3 2.7 3.7 2 4.5 2H11"
            stroke="currentColor"
            strokeWidth="1.4"
            strokeLinecap="round"
          />
        </svg>
      </button>
    </span>
  );
}

function Properties({
  event,
  ticketLinkTemplate,
}: {
  event: api.Event;
  ticketLinkTemplate?: string;
}) {
  const reportState = reportedCellState({
    isReported: event.isReported,
    ticketId: event.ticketId,
    reportedBy: event.reportedBy,
    reportedAtFormatted: event.reportedAtUtc
      ? formatMoment(event.reportedAtUtc)
      : undefined,
    ticketLinkTemplate,
  });

  const reportedNode: React.ReactNode =
    reportState.kind === "ticket" ? (
      <span className="inline-flex flex-wrap items-center gap-1.5">
        {reportState.href ? (
          <a
            href={reportState.href}
            target="_blank"
            rel="noopener noreferrer"
            className="font-mono text-primary-700 hover:underline"
          >
            {reportState.ticketId}
          </a>
        ) : (
          <span className="font-mono">{reportState.ticketId}</span>
        )}
        {event.reportedBy && (
          <span className="font-normal text-muted-foreground">
            by {event.reportedBy}
          </span>
        )}
      </span>
    ) : reportState.kind === "done" ? (
      event.reportedBy ? (
        `Reported by ${event.reportedBy}`
      ) : (
        "Reported"
      )
    ) : (
      "Not reported"
    );

  const rows: [string, React.ReactNode][] = [
    ["Event ID", <CopyableId key="eid" label="Event ID" value={event.eventId} />],
    [
      "Last message ID",
      <CopyableId key="mid" label="Last message ID" value={event.lastMessageId} />,
    ],
    [
      "Session ID",
      <CopyableId key="sid" label="Session ID" value={event.sessionId} />,
    ],
    [
      "Correlation ID",
      <CopyableId key="cid" label="Correlation ID" value={event.correlationId} />,
    ],
    ["Event type", event.eventTypeId],
    ["From", event.from || event.originatingFrom],
    ["To", event.to],
    ["Endpoint role", event.endpointRole],
    ["Status", event.resolutionStatus],
    ...(event.deadLetterReason
      ? ([["Dead-letter reason", event.deadLetterReason]] as [
          string,
          React.ReactNode,
        ][])
      : []),
    ...(event.deadLetterErrorDescription
      ? ([["Dead-letter detail", event.deadLetterErrorDescription]] as [
          string,
          React.ReactNode,
        ][])
      : []),
    ...(event.reason
      ? ([["Reason", event.reason]] as [string, React.ReactNode][])
      : []),
    [
      "Retries",
      event.retryLimit
        ? `${event.retryCount ?? 0} of ${event.retryLimit} used`
        : String(event.retryCount ?? 0),
    ],
    ["Resubmits", String(event.resubmitCount ?? 0)],
    ["First enqueued", stamp(event.enqueuedTimeUtc)],
    ["Last updated", stamp(event.updatedAt)],
    ["Reported", reportedNode],
  ];
  return (
    <section
      aria-label="Properties"
      className="rounded-nb-md border border-border bg-background"
    >
      <h3 className="m-0 border-b border-border px-3.5 py-2.5 text-[14.5px] font-bold">
        Properties
      </h3>
      <dl className="m-0 px-3.5 py-1">
        {rows.map(([name, value]) => (
          <div
            key={name}
            className="flex gap-3 border-b border-border/60 py-1.5 text-[12.5px] last:border-b-0"
          >
            <dt className="w-[126px] shrink-0 text-muted-foreground">{name}</dt>
            <dd className="m-0 min-w-0 font-semibold text-foreground wrap-break-word">
              {value || "—"}
            </dd>
          </div>
        ))}
      </dl>
    </section>
  );
}

function BlockedInSession({
  page,
  endpointId,
  sessionId,
}: {
  page: api.BlockedEventsPage | undefined;
  endpointId: string;
  sessionId: string | undefined;
}) {
  const items = page?.items ?? [];
  const total = page?.total ?? 0;
  return (
    <section
      aria-label="Blocked in session"
      className="rounded-nb-md border border-border bg-background"
    >
      <div className="flex items-center justify-between gap-2 border-b border-border px-3.5 py-2.5">
        <h3 className="m-0 shrink-0 text-[14.5px] font-bold">
          Blocked in session
        </h3>
        {sessionId && (
          <span className="truncate font-mono text-[11.5px] text-muted-foreground">
            {sessionId}
          </span>
        )}
      </div>
      {items.length === 0 ? (
        <p className="m-0 px-3.5 py-3 text-[13px] text-muted-foreground">
          Nothing is waiting on this failure.
        </p>
      ) : (
        <ul className="m-0 list-none px-3.5 py-1">
          {items.map((b) => (
            <li
              key={b.eventId}
              className="flex items-center gap-2.5 border-b border-border/60 py-1.5 text-[12.5px] last:border-b-0"
            >
              <span
                aria-hidden="true"
                className="inline-block h-2 w-2 rounded-full bg-nimbus-purple"
              />
              <Link
                to={`/Message/Index/${endpointId}/${b.eventId}/0`}
                className="font-mono text-[12px] text-primary-700 hover:underline"
              >
                {b.eventId?.slice(0, 8)}…
              </Link>
              <span className="flex-1 text-muted-foreground">{b.status}</span>
            </li>
          ))}
          <li className="py-1.5 text-[11.5px] text-muted-foreground">
            {total > items.length ? `${total - items.length} more. ` : ""}
            Deferred until this failure is resubmitted or skipped.
          </li>
        </ul>
      )}
    </section>
  );
}
