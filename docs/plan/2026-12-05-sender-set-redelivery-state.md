# Redelivery state a publisher can set: retry count and replay marks

Date: 2026-12-05. Branch: `fix/core-sender-set-redelivery-state`. Source: finding 6 of the
2026-12-05 security review.

## Problem

A forwarder rule copies a publisher's message into the consumer's topic. Its action re-stamps
`From`, `To` and `EventId`; every other application property arrives as the publisher wrote it.
The consumer's pipeline treats three of those as its own bookkeeping:

- **`RetryCount`.** `StrictMessageHandler.CheckForRetry` retries while
  `retryCount < policy.MaxRetries`, and `ResponseService` sends the retry with `RetryCount + 1`.
  A publisher that sends `RetryCount = -2147483648` with a payload the handler rejects gets two
  billion retries. `RetryPolicy.GetDelay` gives a negative attempt no delay (exponential:
  `base * 2^n`) or a negative delay (linear: `base * (n + 1)`), so they run back to back, each
  one calling the handler and writing to the Resolver, until an operator skips the event.
  A value outside the `int` range made `MessageContext.RetryCount` throw `OverflowException`,
  which its callers do not expect.
- **`DeferralSequence`.** `HandleEventRequest` takes it as the mark of a replayed parked message
  and advances the session's replay position to it (`RecordReplay`) before any other check. A
  publisher that sets it on an ordinary event moves the position past messages still parked for
  that session, so later events overtake them and the drain that would replay them is not started.
- **`InboxMessageId`.** Also a replay mark: the message passes the replay guard, and with the
  inbox enabled it is recorded under that id instead of its own.

A legitimate replay or retry is sent by the consumer itself to its own topic. Nothing on a
forwarded copy should carry these marks.

## Change

1. **Forward rule action** (`TopologyDescriptor.ForwardAction`): adds
   `REMOVE user.DeferralSequence; REMOVE user.InboxMessageId;`. Both forwarder kinds use it (the
   compiled producer/consumer rules and the dynamic forwards). On Azure Service Bus a `REMOVE` of
   a user property that is absent does not fail the action, and the action stays far below the
   1,024-character and 32-statement limits. Existing namespaces pick the action up on
   `nb topology apply`, which updates a rule whose action differs in place.
2. **Consumer side**, effective without a topology change:
   - `MessageContext.RetryCount` parses with `TryParse` (no exception for an out-of-range value)
     and never returns a negative number. `MessageContext.DeferralSequence` parses the same way
     and returns null for a negative value.
   - `StrictMessageHandler.CheckForRetry` and `ResponseService` (the `RetryCount` of the retry it
     sends) treat a negative count as zero, for transports other than Service Bus.
   - `RetryPolicy.GetDelay` treats a negative attempt as the first.
3. **Emulator** (`SqlRuleEngine`): supports `REMOVE user.<name>`, so the in-repo emulator accepts
   the new action.
4. **Docs**: the rule tables in `docs/message-flows.md` and `docs/asyncapi-mapping.md`.

`RetryCount` is not removed by the rule: a published event carries `RetryCount = 0`, the stored
Pending row records it, and with the clamp a publisher can only shorten its own event's retries.

## Upgrade

Run `nb topology apply` once. Until then the consumer-side changes hold (retry count), and the
replay marks on forwarded copies are still honored.

## Not in this change

- A consumer cannot tell a replay its own deferred processor sent from a message with the same
  marks put on its topic by another holder of Send on that topic. Send on an endpoint's topic is
  full authority over that endpoint already.
- Other publisher-set properties pass through unchanged (`OriginatingMessageId`,
  `ParentMessageId`, `OriginatingFrom`, `RoutingKey`, dead-letter and hand-off fields). None of
  them steers the consumer's pipeline; the Resolver stores them on the Pending row.

## Tests

- `RetryPolicyTests`: a negative attempt gets the first attempt's delay, per strategy.
- `StrictMessageHandlerTests`, `ResponseServiceTests`: a negative count is retried once as
  attempt 1, with the first delay.
- `MessageContextTests`: negative, out-of-range and malformed `RetryCount` and `DeferralSequence`.
- `ServiceBusTopologyProvisionerTests`: the exact action, its length for 260-character topic
  names, and an in-place update of a rule that has the old action. `AsyncApiExporterTests`: the
  documented action.
- `SqlRuleEngineTests`, `BrokerNamespaceTests`: `REMOVE`, and a copy forwarded through the real
  filter and action arrives without the marks.

## Verification

`dotnet build src/NimBus.slnx -c Release`, `dotnet test src/NimBus.slnx -c Release --no-build`.
Not run against an Azure Service Bus namespace.
