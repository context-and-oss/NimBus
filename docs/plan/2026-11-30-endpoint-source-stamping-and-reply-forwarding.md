# Plan: stamped message source and reply forwarding (security finding M1)

Task AF-243. Source: the 2026-11-30 security review, finding M1, verified on master at
`bf942922`.

## Problem in one paragraph

The Resolver attributes a message to an endpoint from `From` (responses) or `To` (requests),
and both are application properties the sender sets. The Resolver fan-out rule `to-{X}` has no
action, so an endpoint that can send only to its own topic can still send
`To=X, From=Billing, MessageType=ErrorResponse` and have the outcome recorded under Billing.
Heartbeats prefer the endpoint named in the body and take their start time from the
sender-supplied `ForwardSendTime`. Replies are sent straight to the requester's topic, so a
responder needs Send on that topic, and Send on a topic lets the holder publish `To=Resolver`
(stamped with the topic owner's id) and `From=Manager` commands.

## Changes

### 1. Fan-out rules stamp `NimBusSource` (`NimBus.ServiceBus`, `NimBus.Core`)

- `TopologyDescriptor.ResolverFanoutSubscription(X)`:
  - `from-X`: filter `user.To = 'Resolver'`, action
    `SET user.From = 'X'; SET user.NimBusSource = 'X'`.
  - `to-X`: filter `user.To = 'X'`, action `SET user.NimBusSource = 'X'`.
  - The SQL is built by a new `TopologyDescriptor.SourceStampAction(X)` helper so the
    descriptor stays the single source of the rule text.
- `UserPropertyName.NimBusSource` is appended to the enum (no reordering).
- `IReceivedMessage.NimBusSource` (`string?`) is added as a default interface member returning
  `null`, so existing implementations (test doubles, `MessageEntity`) keep compiling and read
  as unstamped. `MessageContext` overrides it by reading the raw application property without
  throwing.
- Migration: `ServiceBusTopologyProvisioner.EnsureRuleAsync` already compares filter and action
  ordinally and updates a mismatched rule in place on a real namespace (delete-then-create on
  the emulator). No provisioner change is needed; a test pins that the subscription is not
  recreated and that a second apply writes no rule.

### 2. Resolver source validation (`NimBus.Resolver`)

In `ResolverService.Handle`, after the heartbeat diversion and before `CreateMessageEntity`:

- A message is *stamped* when `NimBusSource` is non-empty.
- Claimed endpoint: `To` for request types (the existing `IsRequest` set) and `From` for every
  other type, read through the non-throwing helpers (`GetEndpointIdOrDefault`,
  `GetFromOrDefault`).
- Stamped and claimed endpoint differs (ordinal-ignore-case) or is missing: log a warning
  (`stamped source`, `claimed endpoint`, `message type`, `EventId`) and dead-letter with the
  stable reason `SourceMismatch` (constant `ResolverService.SourceMismatchDeadLetterReason`).
  Nothing is written, no notifier is called.
- Stamped and matching: the message is recorded and notified under the stamp
  (`DetermineEndpoint` prefers a non-empty `NimBusSource`), so a claim that differs only in
  case cannot split an endpoint's history across storage keys.
- Unstamped: unchanged.

### 3. Heartbeats (`NimBus.Resolver`)

- `GetHeartbeatEndpointId`: when stamped, the stamp is the endpoint; a body endpoint is accepted
  only when it equals the stamp (ignore case). A different body endpoint returns no endpoint
  and logs a warning; the existing "no endpoint" branch completes the message. Unstamped:
  body endpoint, then `From`, as today.
- `CreateHeartbeat`: `StartTime = min(ForwardSendTime, enqueued)` where `enqueued` is the
  broker enqueued time, or the Resolver's current time when the message has none. Applies to
  stamped and unstamped heartbeats.

### 4. Reply forwarding (`NimBus.ServiceBus`, `NimBus.Core`, `NimBus.SDK`)

**Topology.** `TopologyDescriptor.ReplyForwarderSubscription(requester, responder)`:
name `{requester}-reply`, sessions off, `ForwardTo = requester`, one rule `reply-{requester}`
with filter `user.To = '{requester}-reply'` and action `SET user.From = '{responder}'`.
`ForEndpointTopic(C)` adds one for every declared endpoint P ≠ C whose topic carries a
forwarder to C — P produces an event type C consumes (`platform.GetConsumers`), or P is the
source of a dynamic forward targeting C — ordered by P's id. The forwarded copy cannot match
anything on P's topic except P's own `{P}-reply` subscription: P's endpoint subscription and
fan-out filter on `To ∈ {P, Resolver, Continuation, Retry}`, `Deferred` and
`DeferredProcessor` filter on their own `To`, P's event forwarders need `From IS NULL`, and P's
reply forwarders filter on `To = '{Q}-reply'` with Q ≠ P.

**How the dispatcher learns the responder endpoint.**
- `ReplyMessage` gains `ResponderEndpoint` (`string?`, init): the endpoint that handled the
  request; its topic carries the reply.
- `RequestJsonHandler` sets it from the request's `To` (`GetEndpointIdOrDefault`). On the
  endpoint subscription `To` is always that endpoint: the subscription's rules match
  `To = X` or rewrite `To` to `X` (continuation, retry). This is per message, so one process
  hosting several endpoints replies through the right topic each time.
- `ReplyDispatcher` gains a constructor `ReplyDispatcher(ServiceBusClient, string? responderEndpoint)`
  used as a fallback when a reply carries no `ResponderEndpoint`; `AddNimBusSubscriber`
  registers it with `options.Endpoint`. The topic is
  `reply.ResponderEndpoint ?? responderEndpoint ?? reply.ReplyTo`. The last fallback keeps the
  existing one-argument constructor working for callers that build `ReplyMessage` themselves;
  it is documented as the pre-forwarding behaviour. No public member is removed.
- Wire shape unchanged: `To = '{ReplyTo}-reply'`, session id, correlation id, 5-minute TTL,
  `ReplyStatus`, error properties.
- The requester side (`PublisherClient.Request`, the `{endpoint}-reply` receiver) is unchanged.

### 5. Docs

- `docs/worker-hosting.md`: per-entity roles — Data Sender on the endpoint's own topic only;
  Data Receiver on the subscriptions the worker consumes on its own topic: the endpoint
  subscription, `{endpoint}-reply`, `Deferred` and `DeferredProcessor`. Why namespace scope is
  unsafe; Data Sender on a topic is full authority over that endpoint.
- `docs/message-flows.md`: new fan-out actions and the reply-forwarder subscription; existing
  namespaces migrate with `nb topology apply`.
- `docs/sdk-api-reference.md`: the reply is sent to the responder's own topic and forwarded.

## Legitimate flows that reach the Resolver

| Flow | Path to Resolver | Stamp | Claimed | Passes |
| --- | --- | --- | --- | --- |
| Event published by P, consumed by C | forwarded to C's topic (`To=C`, `From=P`), C's `to-C` | C | `To` = C (EventRequest) | yes |
| Response from C (`Resolution`, `Error`, `Skip`, `Deferral`, `Unsupported`, `PendingHandoff`) | `To=Resolver` on C's topic, `from-C` sets `From=C` | C | `From` = C | yes |
| Manager `ResubmissionRequest`, `SkipRequest`, `HandoffCompleted/FailedRequest` to C | `To=C` on C's topic, `to-C` | C | `To` = C | yes |
| `ContinuationRequest`, `RetryRequest` | `To=Continuation` / `To=Retry`; no fan-out rule matches | — | — | not seen |
| `ProcessDeferredRequest` | `To=DeferredProcessor`; no fan-out rule matches | — | — | not seen |
| Heartbeat request copy (WebApp → C) | `to-C` | C | dropped by heartbeat diversion | n/a |
| Heartbeat response from C | `from-C` | C | body endpoint = C (or none) | yes |
| WebApp Resolver liveness probe | sent directly to the Resolver topic | none | unstamped path | yes |
| Resolver `ScheduleRedelivery` copy | resent to the Resolver topic with all properties | original stamp kept | same as first delivery | yes |
| Replies | `To={P}-reply`; matches no fan-out rule | — | — | not seen |
| In-flight / unmigrated namespace | no stamp | none | unstamped path | yes |

## Tests (written first)

- `NimBus.ServiceBus.Tests`: `TopologyDescriptor` fan-out rules; reply forwarder present for a
  producer→consumer pair and a dynamic forward, absent otherwise and towards itself;
  `ReplyDispatcher` sends to the responder topic with the unchanged wire shape;
  `MessageContext.NimBusSource`.
- `NimBus.SDK.Tests`: `RequestJsonHandler` sets `ResponderEndpoint` from `To`.
- `NimBus.CommandLine.Tests` (provisioner): old fan-out rules updated in place with no
  subscription delete/create and a second apply writes nothing; reply forwarder created on an
  existing namespace, second apply writes nothing.
- `NimBus.Resolver.Tests`: forged responses of every listed type and a forged request are
  dead-lettered with nothing written or notified and a warning logged; matching stamped
  messages are recorded; heartbeat attribution and the `ForwardSendTime` clamp;
  `ResolverResponseContractTests` apply the provisioned fan-out stamps.
- `NimBus.ServiceBusEmulator.Tests`: the in-process broker loaded with the provisioned topology
  for two endpoints X and Billing: stamping overrides a forged `NimBusSource`; a reply reaches
  `{P}-reply` through the responder's topic; a reply to an endpoint with no forwarder lands
  nowhere; the forged-message matrix of acceptance criterion 7.

## Rollout order

1. `nb topology apply` — new fan-out actions and reply forwarders. Harmless to old code: the
   stamp is an extra property, and the forwarders match only replies sent to a responder's own
   topic.
2. Resolver — starts validating stamped messages.
3. Workers (SDK) — replies go through the responder's own topic. A responder on the new SDK
   against a namespace without reply forwarders loses its replies (requester times out), hence
   step 1 first.
4. Per-entity role assignments. A responder on an older SDK still sends to the requester's
   topic and works only while it holds Send there, so lock a requester's topic down only after
   every endpoint replying to it is upgraded.

## Out of scope

HMAC signing of Manager commands, separate `ReplyTo` validation, on-demand Cosmos container
creation, the worker Bicep template in `nimbus-adapter-kit`, Resolver/WebApp role scope.
