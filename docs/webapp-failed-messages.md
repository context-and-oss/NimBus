# Failed messages page (WebApp)

The **Failed** page (`/Failed`, under OBSERVE in the sidebar) is one place to find and act on
every unresolved failure — events currently `Failed`, `DeadLettered` or `Unsupported` — across
all the endpoints you can read. The sidebar badge shows the size of that backlog.

## What the page shows

- **Refresh & freshness** — the page header shows when data was last loaded and a **Refresh**
  button to reload the histogram, list, and endpoint status counts on demand.
- **Range** — `1h`, `12h`, `1d` (default), `3d`, `7d`, `30d`, or a custom local range. When
  failures older than the range exist, the page says how many and offers to widen it.
- **Summary tiles** — totals per status in the range, the number of endpoints affected and
  the busiest bucket.
- **Failures over time** — a stacked bar chart of failures per bucket (5 minutes for `1h` up
  to a day for `30d`), split by status or by endpoint. A failure counts in the bucket of the
  time it **last** entered its status (`UpdatedAt`), so the chart and the list always describe
  the same events. Drag the brush handles or click a bar to narrow the list, hero total, and
  **Group by endpoint** summary to that window; click the bar again, or the chip, to clear it.
  The Metrics page's failure series is message *history* instead, and includes failures that
  were since resolved.
- **Filters & search** — endpoint, event type, status toggles, publisher (`From`), subscriber
  (`To`), and a search box supporting error-text substrings plus `event:`, `message:`, and
  `session:` prefixes (or a bare GUID for an event ID) with an explicit **Search** button.
  Searching by error text requires **PII Reader** (see [Access](#access)).
  Clicking **Reset** clears search and time filters while keeping your active tab and
  Individual items / Table preference.
- **Paused-endpoint warnings** — endpoints whose Service Bus receive subscription is disabled
  carry a **Paused** badge across views, and filtering to a paused endpoint shows a warning
  banner linking to **Operations**.
- **Views**
  - **Failures** — switch between **Individual items** (showing exception type, error text,
    stuck age, blocked-in-session count across `Failed`/`DeadLettered`/`Unsupported`, ticket
    badges, and inline actions) and **Table** (sortable loaded rows with column chooser).
    **Hide reported** filters out reported failures with bounded auto-refill and keeps
    **Load more** / **Show reported** available when every loaded row is reported.
  - **Group by endpoint** — counts per endpoint (for the full range or the brushed histogram
    window) with paused-endpoint indicators; **Show failures** narrows the list.
  - **Group by error** — error category, then normalized pattern, over every matching failure.
    Expand a category into its patterns and a pattern into its failures; Resubmit, Skip, or
    Report a whole category, a pattern, or one failure. Up to 5,000 failures are grouped; the
    view says so when a filter matches more.
  - **Group by cause**, **Group by guidance** and **Group by origin** — the same failures
    grouped by their saved classification; see
    [Grouping by saved classification](#grouping-by-saved-classification). These three views
    appear only while [failure intelligence](integration-intelligence.md) is on.

Clicking any failure in Individual items, Table, or expanded error/classification groups opens
the **Transaction details** side panel in place (Ctrl/Cmd-click or middle-click opens the full
Event Details page in a new tab). The endpoint page's **Failed** tile opens this page filtered
to that endpoint. Filters live in the URL, so a view can be shared or bookmarked.

## Acting on failures & Transaction details panel

- **Resubmit, Resubmit with changes, and Skip**
  - Single **Resubmit** runs immediately; **Skip** (single or bulk) and bulk **Resubmit**
    (`>1` failure) require confirmation in a modal dialog. On classification views, the dialog
    reminds operators that saved classifications describe each failure when it was analyzed.
  - Multi-target actions execute with bounded concurrency (6 in flight at a time), display a
    live progress bar, block overlapping batches across all views, restore any failed rows on
    error, and report HTTP 403/409/503 reasons in toasts.
  - Plain **Resubmit** refuses with HTTP 409 (and sends nothing) when the failed response's
    parent request is missing from history and its payload differs from what would be replayed:
    *"The history of this event is not complete yet: the message that failed is not the one that
    would be sent again. Try again in a moment, or use Resubmit with changes and compare the
    content with the failed message under Flow first."*
- **Reporting & ticket links**
  - Operators with Contributor access can mark a single failure, a selection, or an entire
    error/classification group as **Reported** with an optional ticket ID, or update/clear
    the marker on an already-reported failure.
  - Reporting a selection or a group never overwrites an existing ticket: failures that are
    already reported keep their ticket, and a toast says how many were kept. Edit or clear a
    ticket from a single reported failure instead.
  - When a site or endpoint ticket link template is configured, ticket badges render as
    clickable deep-links in the list, table, grouped rows, and side panel.
- **Transaction details side panel**
  - Shows the end-to-end message flow Gantt, selected attempt's exception and call stack,
    copyable IDs and dead-letter metadata in **Properties**, the advisory **Assessment**
    card from failure intelligence (when a classification exists), **Similar failures**
    (jumping to **Group by error** with the matching group expanded), **Blocked in session**
    siblings, an inline **Comment** box that writes to the audit trail and refreshes the flow,
    and the event **Payload**.
  - **Resubmit with changes…** edits and resubmits the payload in place and refreshes the
    backing list.

## Grouping by saved classification

When [failure intelligence](integration-intelligence.md) is on, agents record a classification
for a failed attempt: a likely cause, recovery guidance and a fault origin. The Failed page
groups unresolved failures by each of them:

- **By cause** — the saved category, such as *Transient dependency* or *Missing reference
  data*.
- **By guidance** — the guidance saved with the result, such as *Retry may help* or *Change
  likely required*. Guidance describes the failure when it was analyzed. It is not a current
  retry instruction and is never recomputed with today's thresholds; the confirmation for
  resubmitting or skipping from these views (including from the side panel) says so.
- **By origin** — where the fault lies, such as *Source data* or *Target system*. A result
  recorded before fault origins existed groups under *Origin not assessed*.

Each group expands to its error patterns and then to its failures, and every level can be
resubmitted, skipped, or reported as a whole, as in **Group by error**. A failure row shows
its saved cause, guidance, and reported ticket, and opening it shows the **Assessment** card
with the agent's reasoning.

A failure is matched to the classification of its **latest** failed attempt. An event that was
resubmitted and failed again is *Not analyzed* until the new attempt is classified.

**Coverage** is shown above the groups and on each group and pattern, also in **Group by error**:

| State | Meaning |
|---|---|
| Classified | A known cause and confident guidance. |
| Uncertain | The result is inconclusive or unrecognized, or was saved for another event. |
| Not analyzed | No saved result for the latest failed attempt. |
| Not eligible | The endpoint is outside the analysis allow-list, or the event is `Unsupported` (no handler ran, so there is no failure to analyze). |

When saved classifications can't be read, the three views show error groups and say why: the
classification storage can't be read, or the filter matches more failures than the enrichment
limit. When classifications can't be recorded by agents (read-only mode), the view says so,
and *Not analyzed* failures stay that way until an Owner fixes the settings.

The views show unresolved failures only. Failed attempts of events that have since completed
or been skipped are not listed; the Metrics page charts those. The former **Insights** page
(`/Insights`), which counted every failed attempt, was folded into these views, and its links
redirect here.

## Access

The page covers the endpoints you hold **Reader** on. Saved classifications are read only for
failures on those endpoints. Naming an endpoint you cannot read in the filter is refused
(403) and audited. A search or an error grouping that is answered writes a `SearchEvents` audit
row, unless a site Owner has switched that type off in **Settings → Audit logging**; the chart
writes none. A refused request always writes one, for the chart too. The row holds a hash of the
error text searched for instead of the text.

Searching by **error text** requires **PII Reader**, for every role and every endpoint. Without it
the page shows one notice in place of the chart and the list, with a **Clear error text** button
that keeps the other filters. A link or bookmark with an error text, such as the link in an
[alert notification](notifications.md) whose rule filters on error text, opens the page with that
notice. A site Owner grants PII Reader on the **Access Control** page.

Mutating actions (**Resubmit**, **Resubmit with changes**, **Skip**, **Report**, and
**Comment**) require **Contributor** access on the target endpoint: controls for read-only
endpoints are disabled in the UI (including bulk actions when a selection has no writable
endpoints) and enforced by the server.

## API

`POST /api/v1/failed/search`, `POST /api/v1/failed/histogram` and `POST /api/v1/failed/error-groups` —
see [WebApp REST API](webapp-rest-api.md#failed). They are backed by
`IMessageTrackingStore.GetFailedEventsAcrossEndpoints` and `GetFailedEventHistogram`, which
every storage provider implements (see [Storage providers](storage-providers.md)).
