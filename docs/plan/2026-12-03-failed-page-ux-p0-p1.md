# Failed Page UX, Information & Feature Improvements (P0 + P1)

## Goal

Deliver the P0 reliability/safety fixes and P1 triage workflow upgrades for the WebApp's Failed page (`/Failed`) in one cohesive, well-tested PR without changing backend API contracts.

## Scope

### P0 — Correctness, Safety & RBAC
1. **Surface API failures on histogram and error groups**
   - Track `histogramError` and `groupsError` in `pages/failed-messages.tsx` instead of swallowing rejections to `console.error`.
   - Render `role="alert"` banners with a **Retry** button so outages never masquerade as `0 unresolved failures` or `No failures to group`.
2. **Confirmation modal + throttled execution with progress for Skip & bulk actions**
   - Add a reusable `FailedActionConfirmModal` (using the WebApp's `Modal`) for:
     - Any **Skip** action (single or bulk), since skipping drops the message and unblocks the session.
     - Any **bulk Resubmit** (`targets.length > 1`).
     - Include the saved-result disclaimer when acting on classification-grouped views (`cause`, `guidance`, `origin`).
   - Replace native `window.confirm` in `FailedErrorGroupsView`.
   - Execute multi-target actions via a concurrency-limited runner (`runWithConcurrency`, limit 6) with live progress banner (`Resubmitting 12 of 48…`), in-flight button disabling, rollback of failed optimistic removals, and categorized error messages via `describeCommandError` (403/409/503).
3. **RBAC gating with `useAccess()` / `canContributeTo()`**
   - Fail-soft while access info is loading (`access === null` keeps server enforcement); once resolved, gate Resubmit, Skip, Resubmit with changes, Report, and Add comment per endpoint with clear tooltips (`Requires Contributor access on <endpoint>`).
4. **Data & UI bug fixes**
   - **Table date sorting:** Pass numeric timestamps (`valueOf()`) as `searchValue` for `updated` and `added` columns and clarify table sort hint.
   - **Blocked-in-session counts:** Query deferred counts in `loadBlocked` for `Failed`, `DeadLettered`, and `Unsupported` (matching `FailureDetailPanel` and `EventDetails`).
   - **Brushed histogram window sync:** Compute in-window totals (`failed`, `deadLettered`, `unsupported`, and per-endpoint counts) from `histogram.buckets` when a list window is active; reflect them in the hero summary and `Group by endpoint` (`EndpointSummary`).
   - **`Hide reported` pagination:** Add bounded auto-refill (up to 3 pages) and keep **Load more** / **Show reported** accessible when all loaded rows are hidden.
   - **Preserve view preference on Reset & hide inert `View as`:** Reset only search/range/window filters (keeping `view`, `split`, `display`), and only render `View as` on the `Failures` tab.

### P1 — Unified Triage UX, Reporting, Comments & Operational Signals
1. **Unified SidePanel opening across all views**
   - Extend `ITableRow` (`components/data-table/types.ts` + `data-table-new.tsx`) with optional `onClick` so plain row clicks in Table mode open `FailureDetailPanel` while Ctrl/Cmd/middle clicks open full Event Details in a new tab.
   - Make `FailedItemList` item bodies clickable to open the panel and add `group` class to `<li>` so `TruncatedGuid` copy buttons appear on hover.
   - Make expanded failure rows in `FailedErrorGroupsView` open `FailureDetailPanel` on plain click and carry `?from=failed` on links.
   - Enhance `Show similar` from `FailureDetailPanel` to auto-expand the matching error group.
2. **Refresh affordance, Search submit & consistent tabs**
   - Add `Refresh` button and `Updated HH:mm:ss` timestamp in `<Page actions={...}>`.
   - Add an explicit **Search** button and unapplied-draft highlight to `FailedSearchBox`.
   - Align view tabs to a consistent line-tab presentation.
3. **Report / Ticket linking & SidePanel Comments**
   - Add `ReportFailuresModal` supporting optional ticket ID (`normalizeTicketId`), single/bulk/group mark-reported, and unreport for single already-reported items, calling `postReportEvent` with concurrency throttling.
   - Render clickable ticket links using `useTicketLinkTemplate` (and `useEndpointTicketLinkTemplate` in `FailureDetailPanel`).
   - Add an inline **Add comment** form (`postMessageAudit`) in `FailureDetailPanel` that refreshes `audits` in the flow Gantt.
   - Sync `Resubmit with changes…` in `FailureDetailPanel` with the parent list via `onChanged`.
4. **Operational context & visual hierarchy**
   - Promote `IntelligenceCard` out of `Similar failures` into its own top-level section in `FailureDetailPanel`.
   - Show `errorType` prefix (when not already in `errorText`), failure age (`enqueuedTimeUtc` / stuck duration), and **Paused** endpoint badges (from already-fetched `getEndpointStatusCountAll()`).
   - Add `deadLetterReason`, `deadLetterErrorDescription`, `reason`, and ID copy buttons to `FailureDetailPanel` Properties.

## Files Planned

- `src/NimBus.WebApp/ClientApp/src/components/data-table/types.ts`
- `src/NimBus.WebApp/ClientApp/src/components/data-table/data-table-new.tsx`
- `src/NimBus.WebApp/ClientApp/src/functions/failed-messages.functions.ts`
- `src/NimBus.WebApp/ClientApp/src/components/failed-messages/failed-action-modals.tsx` (new: confirm action modal + report ticket modal)
- `src/NimBus.WebApp/ClientApp/src/components/failed-messages/failed-filter-pills.tsx`
- `src/NimBus.WebApp/ClientApp/src/components/failed-messages/failed-item-list.tsx`
- `src/NimBus.WebApp/ClientApp/src/components/failed-messages/failed-error-groups.tsx`
- `src/NimBus.WebApp/ClientApp/src/components/failed-messages/failure-detail-panel.tsx`
- `src/NimBus.WebApp/ClientApp/src/pages/failed-messages.tsx`
- Regression tests across `*.test.ts(x)` for all modified/added components and functions.

## Verification

- `npm --prefix src/NimBus.WebApp/ClientApp run test:ci`
- `npm --prefix src/NimBus.WebApp/ClientApp run build`
- `dotnet build src/NimBus.slnx -c Release`
- `dotnet test src/NimBus.slnx -c Release --no-build`
- Capture a screenshot of the finished `/Failed` page UI for the PR description.
