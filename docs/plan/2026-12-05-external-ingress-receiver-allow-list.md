# External ingress receivers: an allow-list for topics outside the endpoint topology

Date: 2026-12-05. Branch: `fix/sdk-external-ingress-receiver`. Source: finding 1 of the
2026-12-05 security review.

## Problem

`AddNimBusReceiver` can be called more than once, and every receiver hands its messages to the
endpoint's one `ISubscriberClient`. CrmErpDemo uses this to drain `PartnerInbound`, a plain topic
with a catch-all session subscription that an external partner writes to.

The subscriber pipeline trusts the application properties on a message:

- `EventContextHandler` dispatches on `MessageContext.EventTypeId`, which is the raw `EventTypeId`
  property or, for a CloudEvent, the last segment of its `type`.
- `StrictMessageHandler.AuthorizeManagerRequest` accepts a resubmit, skip or handoff settlement
  when `From` equals `Manager`.
- `RetryCount`, `DeferralSequence` and `InboxMessageId` steer retry, deferred replay and the inbox.

On the endpoint's own subscription the provisioned rules decide what arrives (`To`, the forward
rules' `From IS NULL` filter and their `SET` actions). A subscription on another topic has no such
rules. A partner allowed to send `PartnerLeadSubmitted` can therefore send a CloudEvent typed
`x.ErpCustomerDeleted` and run crm-adapter's `ErpCustomerDeletedHandler`, or send
`From=Manager, MessageType=SkipRequest` and have it taken as an operator command.

## Change

An opt-in guard on the receiver, in `NimBus.SDK`. No transport, Resolver or storage contract
changes; nothing changes for a receiver that does not opt in.

1. `ExternalIngressOptions` (public, `NimBus.SDK.Hosting`): `AllowedEventTypes`, `Allow<TEvent>()`
   and `Allow(string)`. `NimBusReceiverOptions.ExternalIngress` holds it; `null` (the default)
   keeps today's behavior.
2. `ExternalIngressGuard` (internal). For each message it:
   - refuses any NimBus property a freshly published event does not carry. The refused set is
     derived from `UserPropertyName`, so a property added later is refused until someone allows it;
     `ThrottleRetryCount` is added by name. `RetryCount` is allowed only when it is exactly `0`,
     because `MessageHelper` writes `0` on every published event.
   - builds a `MessageContext` the way `ServiceBusAdapter` does, with the subscriber's
     `CloudEventReadOptions`, and requires `MessageType == EventRequest`, an `EventTypeId` on the
     allow-list (ordinal), and a `From` that is neither `Manager` nor `Resolver`. Reading through
     the same class with the same options means the guard checks the values the pipeline acts on.
   - treats any failure to read those values as a refusal.
3. `NimBusReceiverHostedService` runs the guard before `IServiceBusAdapter.Handle`. A refused
   message is dead-lettered with reason `ExternalIngressRejected` and a description naming the
   topic and the rule; a warning is logged. The pipeline, inbox and session state are not touched,
   and no response reaches the Resolver. A new internal constructor carries the CloudEvents options
   and the subscriber's endpoint; the public constructor is unchanged.
4. `AddNimBusReceiver` validates the options (an empty allow-list throws) and passes the
   subscriber's CloudEvents options and endpoint, read from the existing `SubscriberEndpointMarker`.
5. At start, a receiver whose topic is not the subscriber's endpoint and that has no allow-list
   logs a warning. It keeps working: refusing to start would break hosts that upgrade.
6. CrmErpDemo's `PartnerInbound` receiver opts in with `Allow<PartnerLeadSubmitted>()`.
7. Docs: `docs/sdk-api-reference.md` (the rule), `docs/cloudevents.md` (external producers),
   `samples/CrmErpDemo/README.md`.

## Not in this change

- A host that calls `ISubscriberClient.Handle` itself (an Azure Functions trigger on an ingress
  subscription) is not covered; the docs say so.
- Forwarding an ingress topic into the endpoint topic with a rule action that pins the routing
  properties would also put ingress events under the Resolver's Pending tracking and the endpoint's
  own session state. That is a topology change and is left for a separate design.

## Tests

- `ExternalIngressGuardTests`: accepted native event and CloudEvent; refused other event types
  (native and CloudEvent), every non-event message type, forged `From=Manager`, CloudEvents `source`
  of `Manager`, non-zero `RetryCount`, each control property, every `UserPropertyName` outside the
  event set, missing message type, CloudEvent without CloudEvents options, custom type mapping.
- `NimBusReceiverHostedServiceTests.ExternalIngress`: a refused message is dead-lettered and does
  not reach the adapter; an allowed one does; a receiver without the option is unchanged; the DI
  registration gives the guard the subscriber's CloudEvents options; an empty allow-list throws;
  the startup warning fires only for an unguarded receiver on another topic.

## Verification

`dotnet build src/NimBus.slnx -c Release`, `dotnet test src/NimBus.slnx -c Release --no-build`,
and the docs portal build (new anchor in `sdk-api-reference.md`).
