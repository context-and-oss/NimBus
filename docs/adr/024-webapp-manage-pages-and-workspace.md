# ADR-024: Manage Pages Split by Job, in a Workspace with an Inspector Drawer

## Status
Accepted (2026-10, layout revised 2026-11)

## Context

The WebApp's Admin page had grown to eight tabs (nine on Cosmos DB) that mixed three unrelated
jobs: acting on messages, inspecting the Service Bus namespace, and switching optional features
on and off. Tabs were selected by index, so none could be linked or bookmarked; an operator who
opened Admin during an incident landed on a catalog export; the endpoint kill switch sat below
eight bulk-operation forms; and you could not tell whether MCP access, Failure intelligence or
Simulation was on without opening each tab.

## Decision

**One page per job.** The Admin page is gone (`/Admin` redirects to `/Operations`). The sidebar's
Manage group has three site-Owner pages instead:

- **Operations** (`/Operations/:operation?endpoint=`): the endpoint kill switch and every bulk
  message operation.
- **Topology** (`/Topology/:view?topic=`): Service Bus subscriptions, catalog drift, AsyncAPI
  export and Cosmos DB containers.
- **Settings** (`/Settings/:feature?tab=`): one row per optional feature with its live state;
  each feature is configured in its own panel (`components/settings/feature-status.ts`,
  `panel-frame.tsx`).

**The quick-action rule.** A Settings row acts inline only when the action narrows access and
applies at once with no consent, key or restart: MCP **Turn off now**, Heartbeat **Send now**,
**Open Simulate**. Anything that widens access, needs a key or consent, or needs a restart is a
link that opens the feature's panel, where its own review and confirmation run. Plain on/off
toggles on the rows were tried in the first mockup and dropped, because they would bypass MCP's
widening confirmation and Failure intelligence's key and consent checks.

**Unsaved changes.** The Settings frame guards a page unload (`beforeunload`), but not the
browser Back button. Intercepting Back needs React Router's `useBlocker`, which works only under
a data router, and the app uses a classic `BrowserRouter`. Back closes the panel and drops the
edits. Moving to a data router is a separate decision.

**Workspace layout.** Operations, Topology, Settings and Access Control share one layout
(`components/workspace/workspace.tsx`, `selectable-row.tsx`): a chip bar, a header with figures
and tabs, a table that takes the full width, a ⋯ menu of actions on each row, and an inspector
for the selected row that opens as a drawer over the table's right side. The drawer steps to the
previous or next visible row through the DOM (`data-row-select`), so each page keeps owning its
selection.

## Alternatives considered

1. **Keep Admin with a grouped sub-navigation** (Operate / Topology / Features, an Overview
   landing page, a URL per section). Cheaper and left the sidebar alone. Rejected: it keeps three
   jobs behind one navigation entry and adds a second level of navigation.
2. **Keep the tabs and add an overflow menu.** Rejected: it hides tabs instead of organising them
   and fixes neither the missing URLs nor the invisible feature state.
3. **One Settings page that also absorbs Operations and Topology.** Rejected: "Settings" is the
   wrong mental model for deleting dead letters.
4. **A 17rem list on the left with the chosen item on the right** (the first layout of Settings,
   Access Control and Topology). Rejected for the workspace: on Topology the list took width from
   a subscriptions table that already has eight columns and up to seven actions per row.
5. **A permanent inspector column.** Replaced by the drawer: the column took a quarter of the
   width whether or not a row was selected, and an empty "Select a row" column was the most common
   state of every Manage page.

## Consequences

- Every Manage view has a URL that can be linked from runbooks and the command palette.
- Adding an optional feature means adding a Settings row (status, summary, call to action,
  optional quick action) and its panel; the quick-action rule decides whether the row may act.
- A drawer form (Add grant, Issue key) loses unsaved input when it is closed. The `beforeunload`
  guard still covers leaving the page.
- The Failed and Messages pages are Observe pages with their own layout and are not workspaces.
