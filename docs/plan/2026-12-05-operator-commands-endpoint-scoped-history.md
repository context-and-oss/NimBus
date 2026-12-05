# Operator commands: read an event's history for the target endpoint only

Date: 2026-12-05. Branch: `fix/resubmit-payload-endpoint-scope`. Source: finding 5 of the
2026-12-05 security review.

## Problem

The message store keeps one history per event id (`GetEventHistory(eventId)`,
`GetLatestEventRequestMessage(eventId)`, `GetMessage(eventId, messageId)`). An endpoint chooses the
event id of a message it sends to its own topic. Since the source-stamping change the Resolver
checks that such a message claims the endpoint whose topic it arrived on, but it does not check
the event id, so an application that can send to endpoint X's topic can add rows to the history of
an event that belongs to endpoint B: it sends `To=X, MessageType=ResubmissionRequest` with B's
event id and a payload of its own. The Resolver stores the row with `EndpointId = X`.

The WebApp then read that history without regard to `EndpointId`:

- Plain **Resubmit** replays the newest request payload in the history
  (`OperatorCommandCoordinator.LatestRequestMessageWithPayload`). B's operator, resubmitting B's
  failed event, sent B the payload X planted. The same lookup feeds resubmit-with-changes (the
  original its audit entry compares the edit against), approval requests and the MCP resubmit
  tools, and supplies the event type when the failed message names none.
- The event **detail page** shows the newest request payload for the event id
  (`GetLatestEventRequestPayload`). B's operator saw X's payload; and a Reader on X, whose planted
  row makes the event id exist under X, was shown B's newer payload.
- With Cosmos DB a stored message is upserted by (event id, message id), so a planted message
  that reuses a message id replaces B's stored message. `FindByMessageAsync` and `FindCurrentAsync`
  then built the command target from it, trusting its `From`.

## Change

`MessageEntity.EndpointId` is what the Resolver recorded the message under: the stamp of the topic
it arrived on, which the sender cannot set. The WebApp treats a message as part of endpoint E's
event only when it was recorded under E (`OperatorCommandCoordinator.IsRecordedUnder`, compared
case-insensitively; rows with no endpoint id predate the field and are kept).

1. `LatestRequestMessageWithPayload(history, endpointId)` takes the endpoint and skips other
   endpoints' rows. Callers: `ResubmitAsync` (payload, parked hand-off payload, event type),
   `ResolveEventTypeIdAsync`, `StoredPayloadAsync` (approvals, MCP, resubmit-with-changes).
2. `FindByMessageAsync` answers NotFound for a stored message that was recorded under an endpoint
   other than the one its `From`/`To` name.
3. `FindCurrentAsync` ignores a stored message recorded under another endpoint and builds the
   target from the endpoint's own row, as it already does when the message has expired.
4. Where the event type came from "the originating message, or any endpoint's row for the event
   id", it now comes from the originating message recorded under the target endpoint, or the
   target's own row.
5. `GetLatestEventRequestPayload(eventId, endpointId)` keeps the single `TOP 1` read, and only
   when the newest request belongs to another endpoint reads the history for this endpoint's own.

No storage contract, Resolver or wire change. The history listing
(`GetEventDetailsHistoryIdAsync`) already filtered by endpoint.

## Not in this change

These need a storage or Resolver design decision and are left open:

- The Resolver still stores a message whose event id is already in use by another endpoint, and
  Cosmos DB still replaces a stored message on a message-id collision. After this change the
  replaced message is ignored, and the by-message lookup for that event answers NotFound until the
  row moves on; the by-endpoint lookup (MCP, approvals) keeps working from the row.
- The operator comment endpoint (`PostMessageAuditAsync`) is addressed by event id alone and
  authorizes against the endpoint of the newest request for that id, which can be a planted one.
- Other readers of the unscoped history: the operation journal's outcome detection, deferred
  tracking recovery, the admin reconcile job, the failure-evidence builder of the integration
  intelligence extension, and `nb`.

## Tests

`EventImplementationPlainResubmitTests` (payload, parked payload and event type from another
endpoint are ignored; a stored message recorded under another endpoint is refused),
`EventImplementationMissingEventTests` (detail payload per endpoint),
`OperatorCommandCoordinatorTests` (target from the row; stored payload and event type per
endpoint), `EventImplementationResubmitPayloadTests` (the selection helper).
