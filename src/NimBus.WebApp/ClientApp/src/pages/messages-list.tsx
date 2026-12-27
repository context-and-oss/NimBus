import { useState, useCallback, useMemo } from "react";
import * as api from "api-client";
import { formatMoment } from "functions/endpoint.functions";
import { formatMessageType } from "functions/message-type.functions";
import DataTable, { ITableRow, ITableHeadCell } from "components/data-table";
import Page from "components/page";
import TruncatedGuid from "components/common/truncated-guid";
import MessageFilterPills, {
  EMPTY_MESSAGE_FILTER,
  MessageSearchBox,
  type MessageFilterValues,
  toMessageSearchFilter,
} from "components/messages/message-filter-pills";
import { useUrlFilters } from "hooks/use-url-filters";
import { useServerPagedList } from "hooks/use-server-paged-list";

enum Column {
  eventId = "eventId",
  messageId = "messageId",
  sessionId = "sessionId",
  eventType = "eventType",
  messageType = "messageType",
  timestamp = "timestamp",
  to = "to",
  from = "from",
}

const headCells: ITableHeadCell[] = [
  { id: Column.eventId, label: "Event ID", numeric: false },
  { id: Column.messageId, label: "Message ID", numeric: false },
  { id: Column.sessionId, label: "Session ID", numeric: false },
  { id: Column.eventType, label: "Event Type", numeric: false },
  { id: Column.messageType, label: "Type", numeric: false },
  { id: Column.timestamp, label: "Enqueued", numeric: false },
  { id: Column.from, label: "From", numeric: false },
  { id: Column.to, label: "To", numeric: false },
];

type IdFilterField = "eventId" | "messageId" | "sessionId";

function mapMessageToRow(
  msg: api.Message,
  onFilterById: (field: IdFilterField, value: string) => void,
): ITableRow {
  const enqueuedSortValue = msg.enqueuedTimeUtc?.valueOf() ?? 0;

  return {
    id: msg.messageId ?? msg.eventId ?? "",
    route: `/Message/Index/${msg.endpointId ?? msg.to}/${msg.eventId}/0`,
    data: new Map([
      [
        Column.eventId,
        {
          value: (
            <span className="inline-flex items-center gap-2">
              <TruncatedGuid
                guid={msg.eventId}
                linkTo={`/Message/Index/${msg.endpointId ?? msg.to}/${msg.eventId}/0`}
              />
              {msg.eventId && (
                <button
                  type="button"
                  aria-label={`Filter by event ${msg.eventId}`}
                  className="text-xs text-muted-foreground hover:text-primary"
                  onClick={(e) => {
                    e.stopPropagation();
                    onFilterById("eventId", msg.eventId!);
                  }}
                >
                  Filter
                </button>
              )}
            </span>
          ),
          searchValue: msg.eventId ?? "",
        },
      ],
      [
        Column.messageId,
        {
          value: (
            <TruncatedGuid
              guid={msg.messageId}
              onClick={(g) => onFilterById("messageId", g)}
            />
          ),
          searchValue: msg.messageId ?? "",
        },
      ],
      [
        Column.sessionId,
        {
          value: (
            <TruncatedGuid
              guid={msg.sessionId}
              onClick={(g) => onFilterById("sessionId", g)}
            />
          ),
          searchValue: msg.sessionId ?? "",
        },
      ],
      [
        Column.eventType,
        {
          value: msg.eventTypeId ?? "-",
          searchValue: msg.eventTypeId ?? "",
        },
      ],
      [
        Column.messageType,
        {
          // Operator-facing label; search still matches the raw contract value
          // so an existing `resolutionResponse` query keeps working.
          value: formatMessageType(msg.messageType) || "-",
          searchValue:
            `${formatMessageType(msg.messageType)} ${msg.messageType ?? ""}`.trim(),
        },
      ],
      [
        Column.timestamp,
        {
          value: formatMoment(msg.enqueuedTimeUtc, true),
          searchValue: enqueuedSortValue,
        },
      ],
      [
        Column.to,
        {
          value: msg.to ?? "-",
          searchValue: msg.to ?? "",
        },
      ],
      [
        Column.from,
        {
          // Prefer the immediate sender of *this* message. For an EventRequest
          // that's the publishing endpoint; for a ResolutionResponse it's the
          // subscriber that handled the request (e.g. CrmEndpoint, not the
          // original ErpEndpoint that published the event). Fall back to
          // originatingFrom only when the immediate sender isn't stamped —
          // some response paths that bypass the Resolver forwarding rule.
          value: msg.from || msg.originatingFrom || "-",
          searchValue: msg.from || msg.originatingFrom || "",
        },
      ],
    ]),
  };
}

// Page-size options for the Messages search. Server clamps to [1, 200].
const PAGE_SIZE_OPTIONS = [25, 50, 100, 200] as const;
const DEFAULT_PAGE_SIZE = 50;

export default function MessagesList() {
  // URL is the source of truth for the applied filter — useUrlFilters reads from
  // and writes to query params, so browser Back/forward restores the filter for free.
  const { applied, applyFilters, resetFilters } =
    useUrlFilters<MessageFilterValues>(EMPTY_MESSAGE_FILTER);

  const [pageSize, setPageSize] = useState<number>(DEFAULT_PAGE_SIZE);
  // Bumped on every explicit Search click so the fetch effect re-runs even when
  // the filter is unchanged (same URL → `applied`/`apiFilter` stay referentially
  // stable, so Search would otherwise be a no-op when nothing changed).
  const [searchNonce, setSearchNonce] = useState(0);

  const apiFilter = useMemo(() => toMessageSearchFilter(applied), [applied]);

  const fetchPage = useCallback(
    async (continuationToken: string | undefined, size: number) => {
      const client = new api.Client(api.CookieAuth());
      const request = new api.MessageSearchRequest();
      request.filter = apiFilter;
      request.continuationToken = continuationToken;
      request.maxItemCount = size;

      const response = await client.postMessagesSearch(request);
      return {
        items: response.messages ?? [],
        continuationToken: response.continuationToken ?? undefined,
      };
    },
    [apiFilter],
  );

  const {
    items: messages,
    loading,
    error,
    serverPaging,
  } = useServerPagedList({
    pageSize,
    fetchPage,
    refreshNonce: searchNonce,
    errorMessage: "Failed to load messages. Try again.",
  });

  // Clicking an ID cell narrows the current filter set by setting just that
  // field; other fields stay as the user left them (URL-driven merge behavior).
  const filterByField = useCallback(
    (field: IdFilterField, value: string) => {
      applyFilters({ ...applied, [field]: value });
    },
    [applied, applyFilters],
  );

  const rows = useMemo(
    () => messages.map((m) => mapMessageToRow(m, filterByField)),
    [messages, filterByField],
  );

  return (
    <Page
      title="Messages"
      subtitle="Every message on the bus, across the endpoints you can read"
    >
      <div className="flex flex-col w-full gap-3">
        <MessageFilterPills
          value={applied}
          onApply={(patch) => applyFilters({ ...applied, ...patch })}
          onReset={resetFilters}
        />
        <MessageSearchBox
          value={applied}
          onApply={(patch) => {
            // Enter with unchanged IDs refreshes; changed IDs refetch through the URL.
            const unchanged =
              patch.eventId === applied.eventId &&
              patch.messageId === applied.messageId &&
              patch.sessionId === applied.sessionId;
            if (unchanged) setSearchNonce((n) => n + 1);
            else applyFilters({ ...applied, ...patch });
          }}
        />
        <div className="flex justify-end items-center gap-2 px-2 py-1 text-sm text-muted-foreground">
          <label htmlFor="messages-page-size">Rows per page:</label>
          <select
            id="messages-page-size"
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
            className="bg-status-danger-50 border border-status-danger/30 dark:bg-red-950/30 dark:border-red-900/60 rounded-nb-md px-4 py-2.5 text-sm text-status-danger-ink dark:text-red-200"
          >
            {error}
          </div>
        )}
        <DataTable
          headCells={headCells}
          rows={rows}
          noDataMessage={error ? "Could not load messages." : "No messages found"}
          isLoading={loading}
          orderBy={Column.timestamp}
          order="desc"
          dataRowsPerPage={pageSize}
          count={rows.length}
          serverPaging={serverPaging}
        />
      </div>
    </Page>
  );
}
