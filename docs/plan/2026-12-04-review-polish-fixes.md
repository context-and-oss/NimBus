# NimBus Review Polish Fixes

Date: 2026-12-04. Branch: `fix/review-polish`.

## Scope

Four targeted correctness, performance, and safety fixes identified during review:

1. **Deferred drain check (`StrictMessageHandler.ContinueWithAnyDeferredMessages`)**: switch from `GetDeferredCount() > 0` to `HasUnreplayedDeferredMessages()` and align `DeferredCount` when all parked messages finish replaying.
2. **SignalR connection gating (`EndpointUpdateBroadcaster` + `GridEventsHub`)**: skip cross-partition `DownloadEndpointStateCount` scans when zero SignalR operators are connected.
3. **Session-block ordering (`StrictMessageHandler.HandleEventRequest` + `ParkPendingHandoff`)**: call `BlockSession` before sending `ErrorResponse` or `PendingHandoffResponse`, while preserving lock-loss and redelivery invariants.
4. **Session-key validation and `Guid.Empty` guards (`Event`, `PlatformValidation`, `PublisherClient`)**: catch missing or broken `[SessionKey]` declarations on produced events at catalog validation time, and reject `Guid.Empty` / blank session IDs at runtime.

## Design & Invariants

### 1. `ContinueWithAnyDeferredMessages` & `DeferredCount` alignment

- `StrictMessageHandler.ContinueWithAnyDeferredMessages` currently reads `GetDeferredCount() > 0`. Because `DeferredCount` is incremented on park and never cleared when replays arrive, any session that ever deferred emits a spurious `ProcessDeferredRequest` on every subsequent unblock/resubmit forever.
- Switch `ContinueWithAnyDeferredMessages` to `await messageContext.HasUnreplayedDeferredMessages(SettlementToken)`, matching `ResumeDrainIfSessionUnblocked`.
- Keep `SessionState.IsEmpty()` unchanged (`NextDeferralSequence == 0 && ReplayedThroughSequence == null && ...`) so deferral sequence numbers are never reset while replays may still be in flight.
- Align `SessionState.MarkReplayed(int deferralSequence)` (and `InMemoryMessageContext.MarkDeferredMessageReplayed`) so that when `deferralSequence < NextDeferralSequence` advances `ReplayedThroughSequence` and `!HasUnreplayedMessages()` becomes true, `DeferredCount` is zeroed idempotently. Update `MessageContext.MarkDeferredMessageReplayed` to persist when either `ReplayedThroughSequence` or `DeferredCount` changes. This keeps `SessionStateService.Classify` accurate (fully replayed sessions classify as `Idle`) and keeps rolling-deploy workers consistent without counter drift on redeliveries.

### 2. Gate `EndpointUpdateBroadcaster` on connected `GridEventsHub` clients

- Introduce `IGridEventsHubConnectionTracker` and `GridEventsHubConnectionTracker` (in `NimBus.WebApp.Hubs`), tracking active SignalR connection IDs in a `ConcurrentDictionary<string, byte>` for lock-free reads and idempotent add/remove.
- Inject optional `IGridEventsHubConnectionTracker? connectionTracker = null` into `GridEventsHub` (so minimal test hosts without DI registration keep working) and record connections in `OnConnectedAsync` / `OnDisconnectedAsync`.
- Register `IGridEventsHubConnectionTracker` as a singleton in `Startup.Security.cs` alongside `IEndpointUpdateBroadcaster`.
- Inject optional `IGridEventsHubConnectionTracker? connectionTracker = null` into `EndpointUpdateBroadcaster` (preserving the 5-argument public constructor). When `connectionTracker` reports `HasConnectedClients == false`, short-circuit `RequestAsync`, `OnTimer`, `BroadcastAsync`, and trailing re-scheduling without calling `_messageStore.DownloadEndpointStateCount`. Do not evict `EndpointStateCountCache` on skip so polling consumers (such as the Monitor wall) retain their 5 s TTL.

### 3. Reorder `BlockSession` before `SendErrorResponse` and `SendPendingHandoffResponse`

- **Error path (`HandleEventRequest` catch `EventContextHandlerException`)**:
  - Call `await BlockSession(messageContext)` before `await SendErrorResponse(messageContext, exception)`.
  - If the session lock was already lost before or during `BlockSession`, `BlockSession` throws `TransientException(SessionLockLost)` before `SendErrorResponse`, preventing a stale worker from emitting a phantom `ErrorResponse`.
  - If `SendErrorResponse` fails (transient or non-transient), best-effort roll back the newly written block via `TryUnblockSession(messageContext)` before rethrowing:
    - On transient send failure, the message is abandoned at the session head without leaving `BlockedByEventId` set (otherwise redelivery would hit `CompleteRedeliveryOfBlockingEvent` and silently complete with no `ErrorResponse` and no retry).
    - On non-transient send failure, the message dead-letters without leaving the session permanently blocked behind a dead-lettered event.
- **Pending handoff path (`ParkPendingHandoff`)**:
  - Call `await BlockSession(messageContext)` before `await _responseService.SendPendingHandoffResponse(...)`.
  - Eliminates the race where a fast external callback / Manager settlement arrives after `PendingHandoffResponse` before the session is blocked, and fences lock-lost workers before emitting `PendingHandoffResponse`.
  - Do **not** roll back `BlockSession` if `SendPendingHandoffResponse` fails: the external handoff job is already in flight (and on Retry/Resubmission the session was already blocked by this event), so keeping the block prevents sibling overtaking, prevents duplicate external execution on redelivery, and lets the external settlement unblock the session.

### 4. `PlatformValidation` rule for `[SessionKey]` and `Guid.Empty` guards

- Add `SessionKeys` helper in `NimBus.Core.Events` (`src/NimBus.Abstractions/Events/SessionKeys.cs`), mirroring `RoutingKeys`:
  - `GetAttribute(Type?)`, `IsProvidedBy(Type?)` (`[SessionKey]` or `override GetSessionId()`), `DescribePropertyProblem(Type, string, out PropertyInfo?)`, `ResolveProperty(Type)`, and `IsEmptyGuid(string?)`.
- `Event.GetSessionId()`:
  - Keep `null` property fallback to `Guid.NewGuid().ToString()` (backward compatible).
  - Throw `InvalidOperationException` if the `[SessionKey]` property is `Guid.Empty`, empty/whitespace string, or parses to `Guid.Empty`.
- `PlatformValidation`:
  - Add `ValidateSessionKeys(IPlatform platform)`:
    - Reject any event type in `platform.EventTypes` whose `[SessionKey]` references a missing, unreadable, or indexed property.
    - Reject any produced `Event`-derived type (excluding `Heartbeat` and CLR-less types) that neither carries `[SessionKey]` nor overrides `GetSessionId()`.
  - Include `ValidateSessionKeys(platform)` in `PlatformValidation.EnsureValid(platform)`.
- `PublisherClient`:
  - Route `Publish(IEvent @event)` through `GetMessage(@event)` so `@event.Validate()` runs before `@event.GetSessionId()`.
  - Guard `GetMessageStatic`: reject null/whitespace or `Guid.Empty` session IDs (`ArgumentException` when supplied explicitly; `InvalidOperationException` when returned by `@event.GetSessionId()`).
- Update test-only produced routing fixtures in `ServiceBusTopologyProvisionerTests` and `RoutingKeyForwardingTests` to carry `[SessionKey]`.

## Verification Plan

- Add unit and end-to-end regression tests for all 4 fixes.
- Run Release build and full test suite:
  `dotnet build src/NimBus.slnx -c Release && dotnet test src/NimBus.slnx -c Release --no-build`
- Report exact checks run and any skipped integration/credential-gated tests explicitly.
