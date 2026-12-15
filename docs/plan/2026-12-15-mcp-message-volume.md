# Plan — Spec 051 §15: message volume per endpoint

## Context

An operations agent that watches for a flow that has stopped compares recent traffic at an endpoint
with what it has learned to expect. Over MCP today it can get counts only from `nimbus_get_metrics`
and a newest message only from `nimbus_search_messages`. Both need a site-wide Reader role, neither
returns hourly buckets, and neither counts the requests that reach an endpoint: "published" is
grouped by sender, "handled" is successes.

The store already has the read this needs. `IAlertSignalStore.CountMessagesPerMinute` counts one
endpoint's stored messages of one type per minute, exactly matched on the endpoint, on every
provider, behind the conformance suite. On SQL Server it is covered by
`IX_Messages_EndpointId_MessageType_EnqueuedTimeUtc` (migration `0030`). The alert rule preview is
its only caller.

Spec 051 gains §15 as revision 12 in the same change, as the earlier parts did.

## Approach

### 1. `OperatorMessageVolume` (`src/NimBus.WebApp/Mcp/Operations/`)

A scoped service over the optional `IAlertSignalStore`, the catalog (`IPlatform`) and `TimeProvider`.

- `IsAvailable`: whether the store is registered.
- `ReadAsync`: validates the window, reads one series per message type and folds minutes into hours.
  - Window: `from` and `to` required, whole UTC hours, `to` after `from`, at most 48 hours, `to` no
    later than the end of the hour in progress. A time with an offset is converted; one without is
    read as UTC. Anything else is `[InvalidArgument]`. Nothing is rounded.
  - Reads, in order: `EventRequest` (arrivals), `ResolutionResponse` (handled), then `ErrorResponse`
    (failed) and `DeferralResponse` (deferred) only when `include` names them. `errorTextContains`
    is always null, so no read parses message JSON.
  - Hours: sparse, oldest first; an hour appears when a returned series is non-zero. Stores return
    minutes with an unspecified kind (SQL Server), so each is marked UTC before it is floored.
  - Newest arrival: the newest non-empty arrival minute. When there is none and `lookBackDays` is
    set (0–30), one read per day before `from`, newest first, until a day has an arrival.
  - `eventTypeKnown`: whether the catalog declares that the endpoint consumes the event type.

### 2. The tool (`OperatorInsightTools`)

`nimbus_get_message_volume(endpointId, from, to, eventTypeId?, include?, lookBackDays?)`.

- `[FeatureUnavailable]` first when the store is missing, as the other optional features do; then
  `_catalog.RequireReadableAsync(endpointId)` (endpoint Reader, `[EndpointNotFound]` otherwise);
  then the read.
- `from` and `to` are nullable in the signature so that a missing one is `[InvalidArgument]` with a
  sentence, not a binding error.
- A read tool: `ReadOnly`, not in `McpToolAccess.ChangeTools`, never hidden by the access policy.
- The description says that arrivals include replays.

### 3. Capabilities (`OperatorDiscoveryTools`)

`FeatureInfo` gains `MessageVolume`, a trailing parameter with a default of false, as
`OperationJournal` was added.

### 4. Docs

- `docs/mcp-server.md`: the tool's row and a **Message volume** section.
- `docs/spec/051-operations-agent-support/spec.md`: revision 12, §15.

## Not in this change

- No store member, index, schema script, `api-spec.yaml` change or UI.
- Arrivals without replays. A replayed deferred message is stored as another `EventRequest` with a
  new message id, and the Resolver does not store `DeferralSequence`, so stored rows can't tell.
- Messages an endpoint published, a split by event type in one call, several endpoints in one call.

## Work order (RED → GREEN)

1. Branch `feat/mcp-message-volume` from `origin/master`.
2. `tests/NimBus.WebApp.Tests/Mcp/MessageVolumeToolsTests.cs`, over the real MCP pipeline with the
   in-memory store behind a wrapper that records each read and a fixed clock:
   - counts per hour for an endpoint Reader with no site role, empty hours left out, another
     endpoint's and out-of-window messages not counted, two store reads;
   - `include` adds `failed` and `deferred`, one read each;
   - an event type filters every series; `eventTypeKnown` true and false;
   - the look-back runs only when asked, stops at the first day with an arrival, reports how far it
     searched, and is skipped when the window has an arrival;
   - the hour in progress sets `incompleteFromUtc`;
   - offsets are converted, 48 hours is accepted;
   - every limit is `[InvalidArgument]` and reads nothing;
   - an unreadable endpoint is `[EndpointNotFound]`;
   - without the store: `[FeatureUnavailable]` and `features.messageVolume` false; with it, true;
   - minutes of unspecified kind are read as UTC;
   - the description mentions replays.
   `McpOperatorEndpointTests`: the tool is listed and read-only.
3. See them fail, then implement 1–3.
4. Docs and spec.
5. Verify: the WebApp tests, a Release build of the solution (what CI runs), the docs portal build.
