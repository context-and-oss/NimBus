# Building Adapters

This guide explains how to build a **NimBus adapter**: a process that connects an
external system to the NimBus event bus. An adapter can publish events, subscribe
to events, or do both in the same host.

Use this page when you are building a real integration and need to decide how to
wire hosting, handlers, retries, the outbox, deferred-message replay,
observability and resilience, how to test the adapter, and how to run a local
stack from packages. For the first "hello world" path, start with
[getting-started.md](getting-started.md). For API details, see
[sdk-api-reference.md](sdk-api-reference.md).

## Adapter responsibilities

An adapter usually owns four things:

- **Translation** between external-system models and NimBus event contracts.
- **Publishing** events when its backing system changes.
- **Subscribing** to events published by other endpoints.
- **Reliability boundaries**, including retries, idempotency, and optionally a
  transactional outbox for publish-after-commit scenarios.

Adapters are independent deployables. They use `NimBus.SDK`, Azure Service Bus,
normal .NET dependency injection, and whatever clients they need for the external
system. They do not share in-memory state with the Resolver or WebApp.

Architecture context for Resolver, WebApp, message state, and sessions lives in
[architecture.md](architecture.md). This guide stays focused on adapter code.

## Quick decision guide

### What is the adapter doing?

| Adapter shape | Register |
| --- | --- |
| Publish only | `AddNimBusPublisher("EndpointName")` |
| Subscribe only | `AddNimBus(...)`, `AddNimBusSubscriber(...)`, and a receiver/trigger |
| Publish and subscribe | All of the above |
| Publish after local DB commit | Add `NimBus.Outbox.SqlServer` and the outbox dispatcher |

### How should it be hosted?

| Host | Use when | Sample |
| --- | --- | --- |
| Long-running Worker | Simple local debugging, stateful adapters, in-process outbox dispatcher, explicit control over background services, a circuit breaker that pauses receiving | The [adapter kit template](https://github.com/akakaule/nimbus-adapter-kit/blob/main/skills/nimbus-adapter/template/src/TemplateAdapter.Adapter/Program.cs) (production shape), [`samples/CrmErpDemo/Crm.Adapter/Program.cs`](../samples/CrmErpDemo/Crm.Adapter/Program.cs) (minimal) |
| Azure Functions isolated worker | Serverless scaling, bursty workloads, session-trigger based consumption, no always-on process | [`samples/CrmErpDemo/Erp.Adapter.Functions/Program.cs`](../samples/CrmErpDemo/Erp.Adapter.Functions/Program.cs) |

Functions-specific setup is covered in
[azure-functions-hosting.md](azure-functions-hosting.md), and running the Worker in
Azure Container Apps in [worker-hosting.md](worker-hosting.md).

### Do you need an outbox?

| Publish path | Use when | Tradeoff |
| --- | --- | --- |
| Direct publish | The adapter does not need to make local DB writes atomic with event publishing | Lower I/O and simpler wiring |
| SQL Server outbox | The adapter writes local state and must only publish if that write commits | Adds table storage and a dispatcher, but closes the commit-then-crash gap |

The outbox is a publisher-side reliability feature. Subscriber handlers still
need to be idempotent because Service Bus delivery, retries, operator resubmit,
and dispatcher recovery are all at-least-once paths.

## Endpoint and contract checklist

Before wiring `Program.cs`, settle these items:

- **Endpoint name**: the NimBus endpoint/topic name, for example
  `CrmEndpoint` or `ErpEndpoint`.
- **Subscription name**: usually the same as the endpoint for the main
  subscriber.
- **Session key**: every event must produce the session ID that should preserve
  ordering. Use `GetSessionId()` or `[SessionKey]`.
- **Event identity**: publish with a stable `MessageId` when the source system
  already has a natural idempotency key.
- **Topology**: create topics, subscriptions, rules, and deferred subscriptions
  before the adapter runs. The SDK does not auto-provision Service Bus topology.
- **Several targets of one kind**: when one event must reach one of several
  instances (one ERP per country, for example), give each instance its own
  endpoint and route by a payload field. See [Routing keys](routing-keys.md).

Example event:

```csharp
using NimBus.Core.Events;

public sealed class AccountCreated : Event
{
    public required string AccountId { get; init; }
    public required string Name { get; init; }

    public override string GetSessionId() => AccountId;
}
```

### Sensitive data in an event

Mark a property that carries personal data with `[Sensitive]`. Without the PII Reader role, the
WebApp masks its value in payloads and replaces it in error text, stack traces and logs. The
attribute's `Mode` sets how a payload shows it: `Redact` (`***`, the default), `PartialReveal` (the
last `Reveal` characters) or `Hash`.

```csharp
using NimBus.Core.Messages.PII;

public sealed class ContactPerson
{
    [Sensitive]
    public required string Email { get; init; }
    public string? Department { get; init; }
}

public sealed class AccountContactsChanged : Event
{
    public required string AccountId { get; init; }
    public Dictionary<string, ContactPerson> ContactsByRole { get; init; } = [];
}
```

NimBus follows the declared types of public properties to the marked ones: nested objects, structs,
the elements of a list or array, and the values of a dictionary, also when a value is itself a list
or a dictionary. In the example every `Email` is masked and every `Department` stays readable. A mark
on a property covers everything inside it.

**Dictionary keys are never masked**, not even in a property marked `[Sensitive]`. Don't use personal
data as a key; use a list of entries with a marked property instead.

The marks inside these are not followed. Put `[Sensitive]` on the property that holds them:

- a nullable struct (`Address?`) or a list of them; as a dictionary's value it is followed
- a list or array directly inside another one, such as `List<List<ContactPerson>>`
- a list class that is marked itself, such as `[Sensitive] class Names : List<string>`
- free-form content: `object`, `JObject`, `Dictionary<string, object>`
- what the value's run-time class adds to the declared base class or interface, and what an interface
  inherits from another one
- a list written with reference tracking (`IsReference`, `ItemIsReference`,
  `PreserveReferencesHandling`), which Newtonsoft writes as an object with `$id` and `$values`
- a dictionary with a custom JSON converter, and any other value that a converter writes in another
  form than its class

A mark on a private property or on `[JsonExtensionData]` has no effect, and a public field is not
followed. Declare such a value as a public property and mark that.

Some unusual events reach a limit:

- When a dictionary class has a property with the same name as a key, that entry is read as both types.
  If they give one value different marks, `Redact` wins; otherwise the first mark stays.
- An object can be read in up to eight distinct ways. Reading the same dictionary type with and without
  following its entries counts as two. A payload that needs more is withheld as a whole.
- To decide whether an event class holds sensitive data, NimBus looks at up to 1,000 distinct types. A
  class that reaches more counts as sensitive, also when nothing in it is marked.
- When two keys of a dictionary are written as the same JSON name, only the last value can be read, and
  only that one is masked in error text and logs.

## Common bootstrap

Most adapters start by creating a host and registering an Azure
`ServiceBusClient`.

Aspire-managed Worker:

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.AddAzureServiceBusClient("servicebus");
```

Manual registration, common in Functions and non-Aspire hosts:

```csharp
builder.Services.AddSingleton<ServiceBusClient>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["AzureWebJobsServiceBus"]
        ?? throw new InvalidOperationException("AzureWebJobsServiceBus is required.");

    return new ServiceBusClient(connectionString);
});
```

`ServiceBusClient` must be in DI before `AddNimBusPublisher`,
`AddNimBusSubscriber`, or `AddNimBusReceiver` are used.

## Publisher setup

Register the publisher for the endpoint whose topic receives messages:

```csharp
builder.Services.AddNimBusPublisher("CrmEndpoint");
```

This registers:

- `IPublisherClient`, the usual service to inject into application code.
- `ISender`, the lower-level NimBus sender abstraction.
- NimBus OpenTelemetry runtime components for publish instrumentation.

Publishing from application code:

```csharp
public sealed class CrmEventPublisher(IPublisherClient publisher)
{
    public Task AccountCreatedAsync(Account account)
    {
        var evt = new AccountCreated
        {
            AccountId = account.Id,
            Name = account.Name,
        };

        return publisher.Publish(evt);
    }
}
```

If the external system gives you a stable idempotency key, pass it as the
message ID:

```csharp
await publisher.Publish(
    evt,
    sessionId: evt.AccountId,
    correlationId: command.CorrelationId,
    messageId: $"crm-account-created-{account.Id}");
```

`IPublisherClient` supports:

| Method | Use |
| --- | --- |
| `Publish(IEvent)` | Publish one event using the event's session ID and a new correlation ID |
| `Publish(event, sessionId, correlationId)` | Override the session and correlation IDs |
| `Publish(event, sessionId, correlationId, messageId)` | Also provide an explicit idempotency-oriented `MessageId` |
| `PublishFromContext(event, context, messageId, cancellationToken)` | Publish a workflow follow-up with a deterministic ID while preserving inbound session, correlation, and lineage |
| `PublishBatches(IEnumerable<IEvent>, correlationId)` | **Preferred for bulk publish.** Sends any number of events, automatically paged to the Service Bus batch size; each event is serialized exactly once |
| `PublishBatch(IEnumerable<IEvent>, correlationId)` | Send multiple events in one Service Bus batch — the caller must respect transport size limits |
| `GetBatches(List<IEvent>)` | Split a list into transport-sized batches before publishing (legacy pairing with `PublishBatch`; prefer `PublishBatches`) |
| `Request<TRequest,TResponse>(...)` | Request/response over Service Bus sessions; requires a `PublisherClient` created with a `ServiceBusClient` |

`PublisherClient` also has concrete `Schedule(...)` and `CancelScheduled(...)`
methods. Those methods are not on `IPublisherClient`, so inject or create the
concrete client only when scheduled publish is part of the adapter contract.

## Subscriber setup

A subscriber needs three pieces:

- Handler registrations via `AddNimBusSubscriber(...)`.
- Pipeline/lifecycle configuration via `AddNimBus(...)`.
- A receive loop: `AddNimBusReceiver(...)` in a Worker, or a
  `[ServiceBusTrigger]` function in Azure Functions.

### Register the NimBus pipeline

`AddNimBus(...)` is optional. Call it when you want to register pipeline
behaviors or lifecycle observers; skip it entirely for a no-middleware
subscriber:

```csharp
builder.Services.AddNimBus(n =>
{
    n.AddPipelineBehavior<LoggingMiddleware>();
    n.AddPipelineBehavior<ValidationMiddleware>();
});
```

Adapters do not register a NimBus message-store provider. Storage providers
(`AddCosmosDbMessageStore`, `AddSqlServerMessageStore`) are for platform hosts
such as the Resolver and WebApp; they are not part of normal adapter wiring.

### Write handlers

Handlers are regular DI-created classes:

```csharp
public sealed class AccountCreatedHandler(ICrmApiClient crm, ILogger<AccountCreatedHandler> log)
    : IEventHandler<AccountCreated>
{
    public async Task Handle(AccountCreated message, IEventHandlerContext context, CancellationToken ct)
    {
        log.LogInformation(
            "Handling {EventType} {EventId} for account {AccountId}",
            context.EventType,
            context.EventId,
            message.AccountId);

        await crm.CreateAccountAsync(message.AccountId, message.Name, ct);
    }
}
```

`IEventHandlerContext` exposes `MessageId`, `EventId`, `EventType`, `SessionId`,
`CorrelationId`, `ParentMessageId`, and `OriginatingMessageId`. Pass it to
`PublishFromContext(...)` for workflow follow-ups; the method requires an
explicit deterministic outgoing message ID and does not rely on ambient state.
The context also exposes `MarkPendingHandoff(...)` for integrations that start
long-running external work and need the message recorded as pending rather than
failed. See [error-handling.md](error-handling.md) and the pending handoff
[ADR](adr/012-pending-handoff.md) for the operational implications.

### Register handlers

```csharp
builder.Services.AddNimBusSubscriber("CrmEndpoint", sub =>
{
    sub.AddHandlersFromAssemblyContaining<AccountCreatedHandler>();
});
```

`AddHandlersFromAssemblyContaining<TMarker>()` scans the marker type's assembly
for concrete `IEventHandler<TEvent>` implementations and registers them with the
same transient lifetime as explicit handler registrations. The implemented
interface is the source of truth; handler class names do not need to follow a
specific convention.

Use explicit registration when you want narrow control or need to override a
scanned handler. Put explicit overrides before the scan when the override type
lives in the scanned assembly:

```csharp
builder.Services.AddNimBusSubscriber("CrmEndpoint", sub =>
{
    sub.AddHandler<AccountCreated, SpecialAccountCreatedHandler>();
    sub.AddHandlersFromAssemblyContaining<AccountCreatedHandler>();
});
```

If scanning finds more than one handler for the same event type, NimBus fails
fast with a clear error. Register the intended handler explicitly to resolve the
ambiguity.

`AddNimBusSubscriber` registers:

- `ISubscriberClient`, which dispatches Service Bus messages through NimBus.
- The handler provider and handler registrations.
- The retry-policy provider when configured.
- A default `IDeferredMessageProcessor` for the endpoint's deferred replay path.

## Worker receiver

For a long-running Worker, add the hosted receiver:

```csharp
builder.Services.AddNimBusReceiver(opts =>
{
    opts.TopicName = "CrmEndpoint";
    opts.SubscriptionName = "CrmEndpoint";
    opts.MaxConcurrentSessions = 32;
    opts.MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(5);
});
```

| Option | Default | Notes |
| --- | --- | --- |
| `TopicName` | Required | Service Bus topic to receive from |
| `SubscriptionName` | Required | Subscription within the topic |
| `MaxConcurrentSessions` | `8` | Number of sessions processed concurrently. Increase this for busy endpoints. |
| `MaxAutoLockRenewalDuration` | `5 min` | Maximum lock renewal duration for long-running handlers |
| `SessionIdleTimeout` | `1 s` | How long a drained session is held before the receiver releases it and takes another. Short, because most sessions hold one message (an event without a session key gets a session of its own): 8 sessions handle about 7 such messages per second at 1 s, and roughly 0.3 at 30 s. Raise it only for long-lived sessions that often stay drained longer than this before their next message: each release then costs [another session accept](throughput-tuning.md#sessionidletimeout) |
| `PrefetchCount` | `0` | Messages fetched ahead of processing. Opt-in: a large win for small, fast-handler workloads, but prefetched messages hold their locks, so leave it at `0` for handlers slower than ~1 s |

Per-session ordering is preserved. `MaxConcurrentSessions` only increases
parallelism across different sessions — effective parallelism is
`min(MaxConcurrentSessions, distinct active session IDs)`, so a low-cardinality
session key caps throughput no matter how high this is set. See
[Throughput Tuning](throughput-tuning.md) for recommended values per workload
profile and the other dials (lock duration, prefetch, tier).

## Azure Functions receiver

In Azure Functions, do not call `AddNimBusReceiver`. Register
`AddNimBusSubscriber(...)` in `Program.cs`, then add a Service Bus trigger that
delegates to `ISubscriberClient`:

```csharp
public sealed class CrmEndpointFunction(ISubscriberClient subscriber)
{
    [Function("CrmEndpoint")]
    public Task RunAsync(
        [ServiceBusTrigger(
            "%TopicName%",
            "%SubscriptionName%",
            Connection = "AzureWebJobsServiceBus",
            IsSessionsEnabled = true)]
        ServiceBusReceivedMessage message,
        ServiceBusMessageActions messageActions,
        ServiceBusSessionMessageActions sessionActions,
        CancellationToken ct) =>
        subscriber.Handle(message, messageActions, sessionActions, ct);
}
```

Both pieces are required:

- `AddNimBusSubscriber(...)` configures handlers and the dispatch pipeline.
- `[ServiceBusTrigger]` feeds Service Bus messages into that pipeline.

Missing either one leaves the adapter configured but not consuming messages. See
[azure-functions-hosting.md](azure-functions-hosting.md) for `host.json`,
session settings, local settings, and the deferred processor function.

## Retry and permanent failures

Retry policies are configured per subscriber. Match them on the exception types
your client throws:

```csharp
builder.Services.AddNimBusSubscriber("CrmEndpoint", sub =>
{
    sub.AddHandler<AccountCreated, AccountCreatedHandler>();

    sub.ConfigureRetryPolicies(policies =>
    {
        policies.AddExceptionRule<CrmUnavailableException>(new RetryPolicy
        {
            MaxRetries = 5,
            Strategy = BackoffStrategy.Exponential,
            BaseDelay = TimeSpan.FromSeconds(30),
            MaxDelay = TimeSpan.FromMinutes(10),
            Jitter = JitterMode.Bounded,
        });
    });
});
```

`DefaultRetryPolicyProvider` resolves a policy in this order:

| Registration | Matches |
| --- | --- |
| `AddExceptionRule<TException>(policy, eventTypeIds)` | The handler's exception, or any inner exception, is a `TException` (subclasses too) |
| `AddExceptionRule(text, policy, eventTypeIds)` | The text appears, ignoring case, in `$"{exception.InnerException} {exception}"` |
| `AddEventTypePolicy(eventTypeId, policy)` | Any failure of that event type |
| `SetDefaultPolicy(policy)` | Everything else |

Typed and text exception rules are checked together in registration order, and
the first match wins. Pass event type IDs to scope a rule to those events. When
nothing matches, the message is not retried: it fails and its session stays
blocked until an operator resubmits or skips it.

Prefer typed rules. The text that string rules search includes type names,
messages and stack traces, so a short fragment such as `"429"` can match a line
number, an ID or a response body.

When the exception, or an inner exception, implements `IRetryAfterHint`, the
scheduled retry waits for the longer of the policy delay and the hint, capped at
`MaxDelay`. See [Resilience](#resilience).

Use a permanent failure classifier for exceptions that should bypass retries and
go directly to dead-letter handling:

```csharp
builder.Services.AddNimBusSubscriber("CrmEndpoint", sub =>
{
    sub.AddHandler<AccountCreated, AccountCreatedHandler>();

    sub.ConfigurePermanentFailureClassifier(classifier =>
    {
        classifier.AddPermanentExceptionType<InvalidPayloadException>();
    });
});
```

Once configured, the classifier also dead-letters `FormatException`,
`InvalidCastException`, `ArgumentException`, `NotSupportedException` and any
exception whose type name contains `Validation`, `Serialization` or
`Deserialization`. Name your own exception types with that in mind.

The full exception routing model is documented in
[error-handling.md](error-handling.md).

## Deferred messages

NimBus uses Service Bus sessions to preserve ordering. When a session is blocked
by a failed or pending message, later messages in that session are parked on the
deferred subscription and replayed after the blocking message is resolved.

`AddNimBusSubscriber(...)` registers the default `IDeferredMessageProcessor`, but
the adapter still needs something to drive replay:

- In a Worker, add a hosted service like
  [`Crm.Adapter/Program.cs`](../samples/CrmErpDemo/Crm.Adapter/Program.cs),
  which registers `AddNimBusDeferredProcessorHostedService(...)`.
- In Azure Functions, add a second non-session `[ServiceBusTrigger]` like
  [`ErpDeferredProcessorFunction.cs`](../samples/CrmErpDemo/Erp.Adapter.Functions/Functions/ErpDeferredProcessorFunction.cs).

The mechanics are covered in [deferred-messages.md](deferred-messages.md).

## Transactional outbox

Use the SQL Server outbox when the adapter must publish only after a local SQL
transaction commits:

```csharp
builder.Services.AddNimBusSqlServerOutbox(crmConnectionString);

builder.Services.AddSingleton<OutboxDispatcherSender>(sp =>
{
    var client = sp.GetRequiredService<ServiceBusClient>();
    return new OutboxDispatcherSender(client.CreateSender("CrmEndpoint"));
});

builder.Services.AddNimBusOutboxDispatcher(TimeSpan.FromSeconds(1));
builder.Services.AddNimBusPublisher("CrmEndpoint");
```

Dispatched rows stay in the outbox table by default. To purge dispatched rows
periodically through `IOutboxCleanup`, opt in with `AddNimBusOutboxCleanup`:

```csharp
builder.Services.AddNimBusOutboxCleanup(options =>
{
    options.RetentionPeriod = TimeSpan.FromDays(7); // default; allowed range: 1 hour to 3,650 days
    options.CleanupInterval = TimeSpan.FromHours(1); // default; allowed range: 1 ms to 49 days
});
```

Cleanup runs outside any ambient `TransactionScope`, logs a warning on failure,
and retries on the next tick. It works for singleton outboxes; because a second
`AddNimBusSqlServerOutbox` call resolves to the first registration, hosts with
more than one outbox should pass a factory (`AddNimBusOutboxCleanup(sp => ..., ...)`)
so each outbox gets its own cleanup hosted service. Repeating a dispatch
checkpoint is recognised only while the dispatched row is still in the table.
When clearing a large backlog, run cleanup on one host rather than across every
replica.

When `IOutbox` is registered, `AddNimBusPublisher` writes outgoing messages to
the outbox instead of sending directly. The dispatcher reads committed outbox
rows and sends them to Service Bus.

With `AutoCreateTable` on (the default) the outbox creates its table, or upgrades
one created by an earlier NimBus version, before its first read or write. Call
`EnsureTableExistsAsync` on startup to do that before traffic arrives; the call is
idempotent:

```csharp
var outbox = (SqlServerOutbox)host.Services.GetRequiredService<IOutbox>();
await outbox.EnsureTableExistsAsync();
```

Two important notes:

- Register `OutboxDispatcherSender`; the dispatcher needs a real Service Bus
  sender, not the outbox-decorated `ISender`.
- Outbox dispatch is at-least-once. Consumers must tolerate duplicates.

A complete sample is
[`samples/CrmErpDemo/Erp.Api/Program.cs`](../samples/CrmErpDemo/Erp.Api/Program.cs),
which also creates the table on startup. It hosts the dispatcher in the API that
owns the database, not in an adapter.

## Middleware and observers

NimBus dispatches received messages through `IMessagePipelineBehavior`
implementations before invoking the handler.

Built-in behaviors:

| Behavior | Purpose |
| --- | --- |
| `LoggingMiddleware` | Logs start, completion, failure, elapsed time, and message metadata |
| `ValidationMiddleware` | Dead-letters invalid messages, such as messages missing required event metadata |

Register middleware in the order you want it to wrap the handler:

```csharp
builder.Services.AddNimBus(n =>
{
    n.AddPipelineBehavior<LoggingMiddleware>();
    n.AddPipelineBehavior<ValidationMiddleware>();
});
```

Behaviors execute in registration order, outermost first. With the registration
above, the receive path is:

```text
Logging -> Validation -> Handler -> Validation -> Logging
```

For passive observation, use `IMessageLifecycleObserver` instead of middleware.
Observers can emit metrics, alerts, or audit records without changing dispatch
flow. Register observers with `n.AddLifecycleObserver<T>()`.

For custom middleware examples, short-circuiting, and observer details, see
[pipeline-middleware.md](pipeline-middleware.md).

## Observability

`AddNimBusPublisher(...)` registers NimBus instrumentation runtime components
for publisher-side decorators. Subscriber-only hosts can register the same
runtime package explicitly:

```csharp
builder.Services.AddNimBusInstrumentation();
```

To export spans and metrics, the host's OpenTelemetry setup must also add the
NimBus meters and activity sources:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddNimBusInstrumentation())
    .WithTracing(tracing => tracing.AddNimBusInstrumentation());
```

NimBus emits publisher, consumer, outbox, deferred processor, resolver, and store
instrumentation through the `NimBus.OpenTelemetry` package. Consumer spans and
metrics are emitted by the transport adapter; they are not middleware behaviors.

## Resilience

An adapter talks to an external system that throttles, goes down and rejects
data. Decide how each of those reaches NimBus, so that retries, the circuit
breaker and the audit trail all see the same failure.

The examples below come from a Dynamics 365 Sales (Dataverse) adapter. The
[adapter kit template](https://github.com/akakaule/nimbus-adapter-kit/tree/main/skills/nimbus-adapter/template)
generates the same shape for any system, and its
[Dataverse pack](https://github.com/akakaule/nimbus-adapter-kit/blob/main/skills/nimbus-adapter/references/systems/dataverse/README.md)
covers the Dataverse specifics. The CrmErpDemo adapters stay deliberately
minimal and do not follow it.

### Typed failures at the client boundary

Map every failed call to an exception type inside the client, not in handlers.
Three types cover most systems:

| Failure | Exception | NimBus treatment |
| --- | --- | --- |
| 429 | Throttled, carrying the `Retry-After` delay | Retried; not counted by the circuit breaker |
| 408, 502, 503, 504, other 5xx, timeout, no connection | Unavailable | Retried; counted by the circuit breaker |
| Any other 4xx | Rejected, carrying the status and the vendor's error code | Not retried; the session blocks for an operator |

The Dataverse client does the mapping in one place:

```csharp
var message = await response.DescribeFailureAsync(operation, ApiName, cancellationToken);
var status = (int)response.StatusCode;
throw status switch
{
    429 => new DataverseThrottledException(message, response.Headers.RetryAfter?.Delta),
    408 or 502 or 503 or 504 => new DataverseUnavailableException(message),
    >= 400 and < 500 => new DataverseRequestRejectedException(message, status, await ReadErrorCodeAsync(response, cancellationToken)),
    _ => new DataverseUnavailableException(message),
};
```

An `HttpRequestException`, or a `TaskCanceledException` the caller did not
request, becomes `DataverseUnavailableException` with the original as the inner
exception. The three types share an abstract base class (in the kit template,
[`ExternalSystemExceptions.cs`](https://github.com/akakaule/nimbus-adapter-kit/blob/main/skills/nimbus-adapter/template/src/TemplateAdapter.Adapter/Clients/ExternalSystemExceptions.cs)).

NimBus records only the exception's type name and message. Your properties are
not stored, and neither is the stack trace unless the subscriber opts in (see
below), so put what an operator needs into the message:
the operation, the HTTP method and path, the status, and a truncated response
body. The messages read like this:

```text
Update opportunity 0bb0…0105 failed: Dataverse API PATCH /api/data/v9.2/opportunities(0bb0…0105) → 404 Not Found. Body: {"error":{"code":"0x80040217",…}}
```

To let operators, and failure-handling agents an Owner allows, locate a defect in
your code, a subscriber can store the stack trace of the exception its handler
threw on the error response.
It is off by default:

```csharp
services.AddNimBusSubscriber(
    options =>
    {
        options.Endpoint = "CrmEndpoint";
        options.IncludeStackTraceInErrorResponses = true;
    },
    sub => sub.AddHandlersFromAssemblyContaining<Program>());
```

Only the frames are stored (the message is already in the error text), cut at
8,000 characters. The WebApp shows the trace to endpoint Readers. An agent reads
it from `nimbus_get_failure_evidence` with `includeStackTrace` only when an Owner
turns on **Settings → Failure intelligence → Agents may see stack traces**; it is
then scrubbed (file paths cut to the file name, values marked sensitive and
credential-shaped text replaced).

The message is kept in the audit trail and shown in the WebApp. Use record IDs,
not names, email addresses or other personal data.

Do not name these types with `Validation`, `Serialization` or `Deserialization`
in them. A configured `DefaultPermanentFailureClassifier` dead-letters any
exception whose type name contains one of those words, so a transient failure
would never be retried.

### Retry rules

Register one typed rule per transient type, as the kit template's
[`ExternalSystemResilience.cs`](https://github.com/akakaule/nimbus-adapter-kit/blob/main/skills/nimbus-adapter/template/src/TemplateAdapter.Adapter/Resilience/ExternalSystemResilience.cs)
does:

```csharp
policies
    .AddExceptionRule<DataverseThrottledException>(new RetryPolicy
    {
        MaxRetries = options.ThrottledMaxRetries,
        Strategy = BackoffStrategy.Exponential,
        BaseDelay = TimeSpan.FromSeconds(options.ThrottledBaseDelaySeconds),
        MaxDelay = TimeSpan.FromSeconds(options.ThrottledMaxDelaySeconds),
        Jitter = JitterMode.Bounded,
    })
    .AddExceptionRule<DataverseUnavailableException>(new RetryPolicy
    {
        MaxRetries = options.UnavailableMaxRetries,
        Strategy = BackoffStrategy.Exponential,
        BaseDelay = TimeSpan.FromSeconds(options.UnavailableBaseDelaySeconds),
        MaxDelay = TimeSpan.FromSeconds(options.UnavailableMaxDelaySeconds),
        Jitter = JitterMode.Bounded,
    });
```

A typed rule matches the exception or any inner exception, so it still matches
after the pipeline wraps the handler's exception. A text rule such as
`AddExceptionRule("429", ...)` searches type names, messages and stack traces;
a rejected request whose body mentions "429" would be retried.

There is deliberately no default policy. A rejected request is a data problem,
so its message fails, its session blocks, and later messages for the same
session wait on the deferred subscription. An operator fixes the data in the
external system and resubmits, or skips the message. That is usually the right
outcome for a 4xx. Add `SetDefaultPolicy(...)` only when every unclassified
failure is safe to retry.

### Retry-After

Implement `IRetryAfterHint` on the throttled exception:

```csharp
public sealed class DataverseThrottledException(string message, TimeSpan? retryAfter)
    : DataverseException(message), IRetryAfterHint
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
```

The scheduled retry then waits for the longer of the policy delay and
`RetryAfter`, capped at the policy's `MaxDelay`. The hint only stretches a delay.
The retry rule still decides whether there is a retry at all.

`response.Headers.RetryAfter?.Delta` reads the seconds form of the header. If
the system sends an HTTP date instead, compute the delay from
`RetryAfter.Date`.

### Deduplication with the inbox

Service Bus delivery, retries, resubmits and deferred replay are all
at-least-once. Turn on the [consumer inbox](inbox-pattern.md) so a redelivery of
a message that already succeeded is skipped:

```csharp
builder.Services.AddNimBusSqlServerInbox(options =>
{
    options.ConnectionString = nimbusDbConnectionString;
    options.TableName = "D365SalesInboxMessages";
});

builder.Services.AddNimBusSubscriber(
    configure: options => options.Endpoint = "D365SalesEndpoint",
    configureBuilder: sub =>
    {
        sub.AddHandlersFromAssemblyContaining<BcSalesQuoteCreatedHandler>();
        sub.UseInbox(inbox =>
        {
            inbox.DeduplicationStore = InboxStore.SqlServer;
            inbox.RetentionPeriod = TimeSpan.FromDays(2);
            inbox.CleanupInterval = TimeSpan.FromMinutes(15);
        });
    });
```

The inbox key is `(endpoint, MessageId)`, so it only works when publishers send
deterministic message IDs: the same change must always get the same
`MessageId`. See [Publisher setup](#publisher-setup).

An adapter that already has an Azure Storage account can keep its inbox there.
Provision one table, register its `TableClient` with `AddNimBusAzureTableInbox`,
and select `InboxStore.AzureTable`. See [Azure Table Storage setup](inbox-pattern.md#azure-table-storage-for-lightweight-adapters).

Keep the inbox in storage owned by the integration platform. A SaaS system such as Dataverse or Business Central gives you
no tables of your own, and its writes could not share a transaction with the
inbox record anyway. The inbox narrows the duplicate window; it does not close
it, so handlers still need idempotent writes (see below).

### Circuit breaker

Pause the adapter while the external system is down, and count only outages:

```csharp
circuit.MinimumThroughput = options.CircuitMinimumThroughput;
circuit.FailurePercentageThreshold = options.CircuitFailurePercentageThreshold;
circuit.SamplingWindow = TimeSpan.FromSeconds(options.CircuitSamplingWindowSeconds);
circuit.BreakDuration = TimeSpan.FromSeconds(options.CircuitBreakDurationSeconds);
circuit.HalfOpenProbeCount = options.CircuitHalfOpenProbeCount;
circuit.Exclude<DataverseRequestRejectedException>();
circuit.Exclude<DataverseThrottledException>();
```

Throttling is paced by retries and a rejection is a data problem; neither means
the system is unhealthy.

Only a Worker can pause its receivers. An Azure Functions trigger owns its
receive loop and keeps receiving while the circuit is open (see
[circuit-breaker.md](circuit-breaker.md#azure-functions-limitation)). Host an
adapter that needs the breaker as a Worker, and keep `PrefetchCount = 0` on its
receiver: prefetched messages already count a delivery attempt, so each open
cycle would burn one.

### Retry budget and the message lock

Each delivery attempt holds a Service Bus lock. The receiver renews it up to
`MaxAutoLockRenewalDuration` (5 minutes by default). Everything that happens
inside one attempt has to fit in that window:

- retries inside a vendor SDK client;
- retries and timeouts in `HttpClient` handlers;
- the handler's own calls, each bounded by `HttpClient.Timeout`.

NimBus retries do not count against the lock. A retry is a broker-scheduled
message: the failed delivery completes, and the next attempt arrives later as a
new delivery.

This is why the external-system client should carry no resilience handler.
`builder.AddServiceDefaults()` from `Akaule.NimBus.ServiceDefaults` leaves the
standard HTTP resilience handler off unless you pass
`options => options.UseStandardResilienceHandler = true`. Do not opt in for the
external-system client. Its retries would run inside one NimBus attempt, hidden
from the retry rules, the circuit breaker and the audit trail, and could outlast
the lock. Opting in is fine for hosts whose outbound calls are not part of
message handling. Set a short `HttpClient.Timeout` (the samples use 15 seconds)
and turn vendor SDK retries down or off.

### Calling Entra-protected APIs

Dataverse, Business Central and Finance and Operations take Microsoft Entra
bearer tokens. `Akaule.NimBus.Extensions.Http` adds a cached token to a typed
client:

```csharp
builder.Services.AddSingleton<TokenCredential>(new DefaultAzureCredential());

builder.Services.AddHttpClient<IDataverseClient, DataverseClient>(client =>
    {
        client.BaseAddress = new Uri("https://contoso.crm.dynamics.com");
        client.Timeout = TimeSpan.FromSeconds(15);
    })
    .AddAzureBearerToken("https://contoso.crm.dynamics.com/.default");
```

`AddAzureBearerToken(scopes)` uses the `TokenCredential` registered in DI;
`AddAzureBearerToken(credential, scopes)` takes one directly. The token lives in
an `AzureAccessTokenCache` shared by every handler instance that
`IHttpClientFactory` creates for the registration. It is refreshed at the
token's `RefreshOn` time, or 5 minutes before it expires, and concurrent first
calls share one token request.

| System | Scope |
| --- | --- |
| Dataverse (Dynamics 365 Sales) | `https://{org}.crm.dynamics.com/.default` |
| Business Central | `https://api.businesscentral.dynamics.com/.default` |
| Finance and Operations | `https://{env}.operations.dynamics.com/.default` |

### Change detection, echoes and idempotent writes

On the publishing side, detect changes in one of two ways:

- **Thin notification, then re-read.** A webhook or plug-in sends only the
  record ID. The adapter reads the current record and publishes that.
  Duplicated or out-of-order notifications then publish current data, not
  stale data.
- **Watermark polling.** Query records modified after a stored watermark, in
  modification order, publish them, then advance the watermark.

Either way, derive the `MessageId` from the record and its version, for example
`$"crm-account-{id}-{versionNumber}"`, so a repeated publish is a duplicate the
inbox can drop.

When two adapters sync the same entity in both directions, a write by one
adapter shows up as a change in the other system and comes back. Write with a
dedicated integration identity (an application user) and ignore changes made by
that identity when you detect changes.

On the subscribing side, make writes idempotent. Upsert by an alternate key or
external ID instead of creating records. The Dataverse client upserts accounts
with `PATCH accounts(cs_bccustomerid={bcCustomerId})`, so a replay updates the
same row instead of creating a second one.

## Complete Worker shape

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.AddAzureServiceBusClient("servicebus");

// No resilience handler on the external-system client: AddServiceDefaults() leaves it
// off, and you should not opt in for this client. Retries belong to NimBus (see Resilience).
builder.Services.AddHttpClient<ICrmApiClient, CrmApiClient>();

builder.Services.AddNimBus(n =>
{
    n.AddPipelineBehavior<LoggingMiddleware>();
    n.AddPipelineBehavior<ValidationMiddleware>();
});

builder.Services.AddNimBusSubscriber("CrmEndpoint", sub =>
{
    sub.AddHandlersFromAssemblyContaining<AccountCreatedHandler>();
    sub.ConfigureRetryPolicies(CrmResilience.ConfigureRetries);
    sub.WithCircuitBreaker(CrmResilience.ConfigureCircuitBreaker);
});

builder.Services.AddNimBusReceiver(opts =>
{
    opts.TopicName = "CrmEndpoint";
    opts.SubscriptionName = "CrmEndpoint";
    opts.MaxConcurrentSessions = 32;
    // With a circuit breaker, prefetched messages would burn a delivery attempt per open cycle.
    opts.PrefetchCount = 0;
});

// Replays messages parked behind a blocked session.
builder.Services.AddNimBusDeferredProcessorHostedService("CrmEndpoint");

builder.Services.AddNimBusPublisher("CrmEndpoint");

var host = builder.Build();
host.Run();
```

`CrmResilience` holds the retry rules and breaker settings, shaped like the kit
template's
[`ExternalSystemResilience.cs`](https://github.com/akakaule/nimbus-adapter-kit/blob/main/skills/nimbus-adapter/template/src/TemplateAdapter.Adapter/Resilience/ExternalSystemResilience.cs).
Add the outbox when publishing is coupled to a local database transaction, and
the inbox when the adapter has durable storage for its receipts.

## Adapter testing

Most adapter behaviour can be tested without Service Bus. The examples here
continue the Dataverse adapter; the kit template's
[test project](https://github.com/akakaule/nimbus-adapter-kit/tree/main/skills/nimbus-adapter/template/tests/TemplateAdapter.Tests)
has failure-mapping and resilience tests for its generated adapter. NimBus's own test suite is
described in [testing.md](testing.md).

### Handlers

Handlers are plain classes. Construct one with a fake client and assert on what
it wrote:

```csharp
var dataverse = new RecordingDataverseClient();

await new BcSalesQuoteCreatedHandler(dataverse).Handle(quote, null!, CancellationToken.None);

var account = dataverse.Single("account", AccountId);
Assert.AreEqual(2, account["cs_masterdataowner"]);
```

Pass a context only when the handler uses it.

### Failure mapping

Give the real client an `HttpClient` over a stub `HttpMessageHandler` and check
which exception each response becomes:

```csharp
var client = ClientReturning(HttpStatusCode.TooManyRequests, body, retryAfterSeconds: 42);

var ex = await Assert.ThrowsExactlyAsync<DataverseThrottledException>(
    () => client.PatchAccountAsync(Guid.NewGuid(), Columns(), CancellationToken.None));

Assert.AreEqual(TimeSpan.FromSeconds(42), ((IRetryAfterHint)ex).RetryAfter);
```

### Retry rules

Ask the provider for a policy the way the pipeline does: through
`GetRetryPolicy(eventTypeId, exception)`, with the handler's exception wrapped in
`EventContextHandlerException`:

```csharp
var policies = new DefaultRetryPolicyProvider();
D365Resilience.ConfigureRetries(policies, new D365ResilienceOptions());

var rejected = policies.GetRetryPolicy(
    "BcSalesQuoteCreated",
    new EventContextHandlerException(
        new DataverseRequestRejectedException("PATCH … → 400. Body: limits 429/503 apply", 400, "0x80040203")));

Assert.IsNull(rejected);
```

Include a rejection whose message mentions the statuses you retry. It proves the
rules match on type, not text.

### Circuit breaker

Drive an `EndpointCircuitBreaker` directly, with a manual `TimeProvider` so the
test controls the sampling window:

```csharp
var options = new CircuitBreakerOptions();
D365Resilience.ConfigureCircuitBreaker(options, new D365ResilienceOptions());

var breaker = new EndpointCircuitBreaker("D365SalesEndpoint", options, clock);
for (var i = 0; i < 10; i++)
    breaker.RecordFailure(new EventContextHandlerException(new DataverseUnavailableException("503")));

Assert.AreEqual(CircuitState.Open, breaker.State);
```

Record throttled and rejected failures on a second breaker and assert it stays
`Closed`.

### Wiring through the in-memory transport

`AddNimBusTestTransport` from `NimBus.Testing` composes the real subscriber
pipeline over an in-memory bus, including retry rules, the inbox and the
circuit breaker:

```csharp
var services = new ServiceCollection();
services.AddSingleton<IDataverseClient>(dataverse);
services.AddNimBusTestTransport(
    sub => sub.AddHandlersFromAssemblyContaining<BcSalesQuoteCreatedHandler>(),
    endpoint: "D365SalesEndpoint");

using var provider = services.BuildServiceProvider();
await provider.GetRequiredService<IPublisherClient>().Publish(quote);
await provider.GetRequiredService<InMemoryMessageBus>()
    .DeliverAll(provider.GetRequiredService<IMessageHandler>());
```

Assert on the fake client's side effects rather than on message disposition
flags.

### The catalog

Check the platform catalog in the same test project:

```csharp
var errors = PlatformValidation.ValidateCommandConsumers(platform);
Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
```

`ValidateCommandConsumers` reports every `Command` type without exactly one
consuming endpoint. Call `TryValidate()` on each event's example payload to keep
the examples shown in the WebApp valid.

## Topology provisioning

Provision Service Bus topology once per environment before messages flow:

- Use the CLI: `nb topology apply` (see [cli.md](cli.md)).
- Use a provisioner program, such as
  [`samples/AspirePubSub/AspirePubSub.Provisioner/Program.cs`](../samples/AspirePubSub/AspirePubSub.Provisioner/Program.cs).

Topology comes from the `IPlatform` definition: endpoint names, subscriptions,
session settings, retry counts, and routing rules.

## Run a local stack from packages

An adapter repository can run the Service Bus emulator, topology provisioning,
the Resolver and the WebApp from NuGet packages, without a NimBus source
checkout. The AppHost is an ordinary `Microsoft.NET.Sdk` project on Aspire 17.
Add `Akaule.NimBus.AspireHosting` next to Aspire's own `Aspire.Hosting.AppHost`
and `Aspire.Hosting.Dotnet`, and reference the contracts project that holds your
`IPlatform`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Aspire.Hosting.AppHost" Version="17.0.0" />
    <PackageReference Include="Aspire.Hosting.Dotnet" Version="17.0.0" />
    <PackageReference Include="Akaule.NimBus.AspireHosting" Version="$(NimBusVersion)" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\Acme.Contracts\Acme.Contracts.csproj" />
  </ItemGroup>
</Project>
```

Aspire 17 retires `Aspire.AppHost.Sdk` and `AddProject`. An AppHost that still
uses that SDK keeps working, with a warning; there the contracts reference needs
`IsAspireProjectResource="false"`. The adapter itself is added by path and needs
no project reference.

An Azure Functions adapter stays on `AddAzureFunctionsProject<Projects.X>`, which
Aspire 17 keeps; it is not replaced by `AddDotnetProject`. Its `ProjectReference`
needs `IsAspireProjectResource="true" ReferenceOutputAssembly="false"` so that
`Projects.X` is still generated (see the CRM/ERP demo's
[AppHost project](../samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj)).
In Aspire 17.0, `aspire run --watch` does not support projects added with
`AddDotnetProject`.

The AppHost:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var nimbus = builder.AddNimBus<AcmePlatform>("nimbus")
    .WithMcp(); // optional: the operator MCP server at <webapp>/mcp

nimbus.AddEndpoint("acme-adapter", "../Acme.Adapter/Acme.Adapter.csproj");

builder.Build().Run();
```

`AddNimBus` adds one **nimbus** resource that groups the whole stack in the
dashboard:

| Child | Runs |
| --- | --- |
| `nimbus-servicebus` | The Service Bus emulator, and its connection string |
| `nimbus-sql`, `nimbus-db` | A SQL Server container with the NimBus database (needs Docker) |
| `nimbus-topology` | `nb topology apply` for the platform, once; everything else waits for it |
| `nimbus-resolver` | The Resolver |
| `nimbus-webapp` | The WebApp, in Development with the local sign-in bypass |

The Resolver and the WebApp get the same Service Bus and store, and the Resolver
notifies the WebApp so its live pages update on SQL Server, which has no change
feed. The **nimbus** resource shows Running once both run, and Failed when either
stops.

### Connect endpoints

`nimbus.AddEndpoint(name, projectPath)` adds a project and connects it. For a
resource you add yourself, such as a Functions project, a container or an
executable, call `WithReference(nimbus)`:

```csharp
builder.AddAzureFunctionsProject("erp-adapter", "../Erp.Adapter.Functions/Erp.Adapter.Functions.csproj")
    .WithReference(nimbus, o => o.Endpoint("ErpEndpoint").Database());
```

Either way the endpoint gets the Service Bus as the `servicebus` connection
string, which `AddAzureServiceBusClient("servicebus")` and the SDK read, and as
`AzureWebJobsServiceBus` for `[ServiceBusTrigger]` functions. It starts only once
the topology is provisioned. `o => o.Database()` also passes the NimBus SQL
Server database as the `nimbus` connection string, for an inbox or outbox kept
there. It is not available with a Cosmos DB store, and for `aspire deploy` it needs a database
you pass to `WithSqlServerStore(database)`: the one `nb setup` creates is private to the platform.

`o => o.Endpoint("ErpEndpoint")` names the NimBus endpoint the app hosts, by its id
in your platform catalog. It is optional for `aspire run`, which only checks that it can be an
endpoint id, and required for [`aspire deploy`](#service-bus-roles-per-endpoint) to an Azure Service
Bus. With an external connection string from `AddConnectionString`, it isn't needed and NimBus assigns
no roles.

### Change the defaults

| Method | Effect |
| --- | --- |
| `.WithMcp()` | Serves the operator MCP endpoint; see [mcp-server.md](mcp-server.md#local-development-aspire) |
| `.WithServiceBus(serviceBus)` | A real Service Bus namespace instead of the emulator |
| `.WithServiceBusEmulator(port)` | Keeps the emulator on a fixed port |
| `.WithSqlServerStore(database)` | An existing SQL Server database instead of the container |
| `.WithCosmosStore(cosmos)` | Cosmos DB instead of SQL Server |
| `.WithWebAppPorts(httpsPort, httpPort)` | Fixed WebApp ports, for bookmarks and MCP clients |
| `.WithIdentity(email, password, database?)` | NimBus Identity sign-in instead of the bypass |
| `.WithAlertMail()` | Mailpit, which catches the Resolver's and WebApp's alert mail |
| `.WithTopology(resource)` | Your own provisioner instead of `nb topology apply` (run mode only) |
| `.WithResolver(resource)`, `.WithWebApp(resource)` | Your own Resolver or WebApp resource instead of the tool, for example run from source (run mode only) |
| `.WithWebApp(w => ...)`, `.WithResolver(r => ...)` | Anything else on those resources (run mode only) |
| `.WithAzureDeployment(o => ...)` | Customize how `aspire deploy` invokes `nb setup` (solution ID, environment, resource group, storage, auth, `--platform-package`, or `SkipPlatformDeploy`) |

A replaced default is removed from the app model, and anything that waited on
it waits on its replacement instead. The one exception is the SQL Server
container when you gave Identity its database explicitly
(`WithIdentity(email, password, nimbus.Resource.Store)`): it stays for
Identity when the store moves to Cosmos DB.
Combinations that cannot work throw at the call that makes them, and leave the
stack as it was: `WithMcp()` with `WithIdentity(...)`, for example, since
local-development MCP needs the sign-in bypass.

`AddNimBus("nimbus")` creates its defaults before you replace them, so it
reserves `nimbus-servicebus`, `nimbus-sql`, `nimbus-db`, `nimbus-topology`,
`nimbus-resolver` and `nimbus-webapp`; give your own resources other names.

### Bring your own NimBus resources

`WithTopology`, `WithResolver` and `WithWebApp` hand the stack a resource you
added yourself. The stack removes the tool it replaces, groups your resource
under itself, waits it for what it needs, and writes the same settings the
tool gets; the name and everything else stay yours. A WebApp needs endpoints
named `https` and `http`. The CRM/ERP demo runs NimBus from this repository's
source this way, with the Functions-hosted Resolver and its own provisioner
([`Program.cs`](../samples/CrmErpDemo/CrmErpDemo.AppHost/Program.cs)):

```csharp
var nimbus = builder.AddNimBus<CrmErpPlatformConfiguration>("nimbus")
    .WithServiceBus(servicebus)
    .WithSqlServerStore(nimbusDb)
    .WithTopology(provisioner)
    .WithResolver(builder.AddAzureFunctionsProject<Projects.NimBus_Resolver>("resolver"))
    .WithWebApp(builder.AddDotnetProject("nimbus-ops", "../../../src/NimBus.WebApp/NimBus.WebApp.csproj"))
    .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
    .WithAlertMail()
    .WithMcp();
```

### What runs

Each NimBus resource is a dotnet tool, run with `dotnet tool exec` in the
AppHost directory, so the AppHost's `nuget.config` decides where packages come
from. Nothing is installed globally.

| Package | Command | Runs |
| --- | --- | --- |
| `Akaule.NimBus.ServiceBusEmulator` | `nimbus-sb-emulator` | The Service Bus emulator |
| `Akaule.NimBus.CommandLine` | `nb` | Topology provisioning |
| `Akaule.NimBus.Resolver.Host` | `nimbus-resolver` | The Resolver, as a plain worker |
| `Akaule.NimBus.WebApp` | `nimbus-webapp` | The WebApp |

The tool version defaults to the version of the hosting package, so the tools
match the NimBus packages the AppHost references. Set `NIMBUS_TOOL_VERSION` in
the AppHost's configuration, or pass `version:` to `AddNimBus`, to override it.

Open the WebApp on its `https` endpoint. Its UI calls the API over HTTPS with
the ASP.NET Core development certificate, which `aspire run` trusts. The WebApp
runs in Development with the local sign-in bypass
(`EnableLocalDevAuthentication`) unless you add `WithIdentity`, so use it for
local work only.

Why the API is shaped this way (one parent resource, defaults swapped by
removal, MCP off unless `WithMcp()`, `aspire deploy` running `nb setup`) is
recorded in [ADR-025](adr/025-aspire-hosting-api.md).

### Deploy to Azure with `aspire deploy`

The same AppHost deploys both the NimBus platform and your endpoints/adapters to Azure when you add an Azure Container Apps environment (`Aspire.Hosting.Azure.AppContainers`):

```csharp
var builder = DistributedApplication.CreateBuilder(args);

builder.AddAzureContainerAppEnvironment("aca");

var nimbus = builder.AddNimBus<AcmePlatform>("nimbus")
    .WithMcp();

nimbus.AddEndpoint("publisher", "../Acme.Publisher/Acme.Publisher.csproj", o => o.Endpoint("StorefrontEndpoint"))
    .WithExternalHttpEndpoints();
nimbus.AddEndpoint("subscriber", "../Acme.Subscriber/Acme.Subscriber.csproj", o => o.Endpoint("BillingEndpoint"));

builder.Build().Run();
```

In publish/deploy mode (`builder.ExecutionContext.IsPublishMode`), `AddNimBus<T>()` switches automatically:

1. **Skips local-only resources** — no Service Bus emulator, no SQL Server container, no Mailpit container, and no `dotnet tool exec` runtimes are added. Local-only calls (`WithMcp()`, `WithWebAppPorts()`, `WithAlertMail()`, `WithServiceBusEmulator()`) become no-ops so one `Program.cs` works for both `aspire run` and `aspire deploy`.
2. **Deploys the NimBus platform in the Aspire 17 pipeline** — registers a `deploy-<name>-platform` step that runs during `aspire deploy` (never during `aspire publish`), after Aspire resolves Azure login, subscription, region, and resource group (`create-provisioning-context`) and before Aspire binds the Service Bus resource (`provision-<name>-servicebus`). The step runs `nb setup` with:
   - `--storage-provider sqlserver --create-network` (provisioned Azure SQL with delegated subnets, `Microsoft.Sql` service endpoints, and a NAT Gateway; switches to `--storage-provider cosmos` if `WithCosmosStore` was called);
   - `--create-resource-group` (creates the resource group if missing);
   - `--auth entra-auto` (secretless Entra ID app registration bound to the WebApp's System-Assigned Managed Identity via Workload Identity Federation);
   - `--assembly <PlatformAssemblyPath> --platform <PlatformType>` (provisions your Service Bus topology and stages your contracts assembly on the deployed WebApp, or uses `--platform-package` when configured).
3. **Wires endpoints to Azure Container Apps with Managed Identity and RBAC** — binds the platform's Service Bus namespace (`sb-{solutionId}-{env}`) via `PublishAsExisting`, connects every `AddEndpoint(...)` / `.WithReference(nimbus)` resource with `ConnectionStrings__servicebus` and `AzureWebJobsServiceBus__fullyQualifiedNamespace`, and gives each app's Managed Identity `Azure Service Bus Data Sender` and `Azure Service Bus Data Receiver` on its own endpoint's topic and subscriptions only; see [Service Bus roles per endpoint](#service-bus-roles-per-endpoint).

Preview or deploy with the Aspire CLI:

```bash
aspire deploy --list-steps        # inspect the pipeline graph without touching Azure
aspire publish -o azure-artifacts # emit Bicep/manifest preview (never runs nb setup)
aspire deploy                     # deploy NimBus platform + Container Apps endpoints
```

#### Service Bus roles per endpoint

Name the endpoint each app hosts with `o => o.Endpoint("BillingEndpoint")`, using its id in your
platform catalog (the endpoint's class name), not the Aspire resource name. Call it once per
endpoint when an app hosts several. The app's identity then gets the
[roles a Worker needs](worker-hosting.md#identity-instead-of-keys) on those endpoints and no role on
the namespace:

- Data Sender on the topic `{endpoint}`
- Data Receiver on its subscriptions `{endpoint}`, `{endpoint}-reply`, `Deferred` and
  `DeferredProcessor`

Publishing stops with an error when an app names no endpoint while the stack uses Azure Service Bus.
A misspelled id fails the deployment, because its topic does not exist, unless it is another
endpoint's id. The topology must exist in the namespace before the roles are assigned: `aspire deploy`
applies it first, and with `SkipPlatformDeploy`, or when you deploy the published Bicep yourself, you
apply it with `nb topology apply`.

`WithServiceBus` changes only the namespace your apps use. `nb setup` deploys the Resolver, the WebApp
and the topology to the namespace set in `WithAzureDeployment`, so with your own Azure Service Bus set
`ServiceBusNamespaceName` and `ResourceGroup` there to match it, or set `SkipPlatformDeploy` when you
deploy that namespace's platform separately.

These roles do not cover:

- **`AddServiceBusHealthCheck()` with its defaults**, which peeks the Resolver's subscription. Point it
  at [the app's own endpoint](sdk-api-reference.md#health-checks).
- **Settling another endpoint's handoffs** (`AddNimBusHandoffClient("OtherEndpoint")`), which needs Data
  Sender on that endpoint's topic. Assign that role yourself, or name the endpoint too, which also lets
  the app receive its messages.
- **Subscriptions or queues of your own** outside the NimBus topology.

Roles you add with Aspire's `WithRoleAssignments` apply to the whole namespace, and apps that share one
identity share all its roles, so avoid both.

**Upgrading a deployment made with 5.14.0 or 5.15.0.** Those versions gave each app both roles on the
whole namespace. A redeploy adds the new assignments but does not remove the old ones, because Azure
Resource Manager's incremental deployments leave existing assignments in place. After upgrading:

1. Name every app's endpoint in the AppHost, upgrade the apps' NimBus packages, and run `aspire deploy`.
2. List each app identity's roles on the namespace itself. The identity is named after the app, such as
   `billing_identity-…`:

   ```bash
   namespace=$(az servicebus namespace show -g <resource-group> -n <namespace> --query id -o tsv)
   principal=$(az identity show -g <resource-group> -n <app-identity> --query principalId -o tsv)
   az role assignment list --scope "$namespace" --assignee-object-id "$principal" \
     --query "[].{assignmentId:id, role:roleDefinitionName}" -o table
   ```

3. Check that the app has its five assignments per endpoint on the topic and subscriptions, then delete
   its namespace-wide Data Sender and Data Receiver by id: `az role assignment delete --ids <id>`. Keep
   any role you added on purpose, and leave the assignments of the Resolver's and the WebApp's
   identities; they work across all endpoints.
4. Check that the apps still send and receive. Role changes can take several minutes to apply.

Removing an endpoint from an app leaves its assignments behind in the same way; delete those by hand too.

Customize platform deployment settings in `Program.cs` with `.WithAzureDeployment(o => ...)`:

```csharp
var nimbus = builder.AddNimBus<AcmePlatform>("nimbus")
    .WithMcp()
    .WithAzureDeployment(o =>
    {
        o.SolutionId = "acme";
        o.Environment = "prod";              // defaults to Aspire --environment (Production -> prod)
        o.PlatformPackage = "Acme.Contracts@1.0.0"; // optional: deploy from NuGet feed instead of local assembly
        o.AdminGroupObjectIds.Add("<entra-group-oid>");
    });
```

| Option | Default | Effect |
| --- | --- | --- |
| `SolutionId` | Derived from `TPlatform` | `--solution-id` used in Azure resource names (`sb-{solutionId}-{env}`) |
| `Environment` | Aspire environment (`Production` → `prod`) | `--environment` used in Azure resource names |
| `ResourceGroup`, `Location` | Aspire's Azure deployment context | `--resource-group` / `--location` (omit to share one RG with ACA) |
| `StorageProvider` | Stack store (`SqlServer`) | `--storage-provider sqlserver \| cosmos` |
| `CreateNetwork`, `VnetAddressPrefix` | `true` for SQL, `false` for Cosmos | `--create-network` starter VNet + NAT Gateway |
| `CreateResourceGroup` | `true` | `--create-resource-group` |
| `Auth` | `EntraAuto` | `--auth entra-auto \| identity \| none` |
| `AdminUserObjectIds`, `AdminGroupObjectIds` | Signed-in user | Initial Site Owners for `EntraAuto` |
| `IdentityAdminEmail`, `IdentityAdminPassword` | — | Initial admin for `Auth = Identity` (password passed via env var only) |
| `PlatformPackage`, `PlatformFeed` | Local `--assembly` | `--platform-package` / `--platform-feed` |
| `SkipPlatformDeploy` | `false` | Skips `nb setup` when CI deploys the platform separately; keeps Service Bus binding and endpoint RBAC |
| `AdditionalArguments` | Empty | Extra flags forwarded verbatim to `nb setup`, one argument per entry, for example `--environment-setting` and `prod` ([Environment setting](deployment.md#environment-setting)) |

To deploy the NimBus platform independently without Aspire (for example from CI/CD pipelines or raw Bicep), see [deployment.md](deployment.md).

### Wire the stack yourself

`AddNimBus` is built from lower-level methods you can use directly, for a
layout it does not cover. They are unchanged, and `AddNimBusWebApp` always
serves `/mcp` in local development.

```csharp
var servicebus = builder.AddNimBusServiceBusEmulator("servicebus").ConnectionString;
var nimbusDb = builder.AddSqlServer("sql").AddDatabase("nimbus");

var platformAssembly = typeof(AcmePlatform).Assembly.Location;
var platformType = typeof(AcmePlatform).FullName!;

var topology = builder.AddNimBusTopology("topology", servicebus, platformAssembly, platformType);

var webApp = builder.AddNimBusWebApp("nimbus-ops", platformAssembly, platformType)
    .WithNimBusServiceBus(servicebus)
    .WithNimBusSqlServerStore(nimbusDb)
    .WaitForCompletion(topology);

builder.AddNimBusResolver()
    .WithNimBusServiceBus(servicebus)
    .WithNimBusSqlServerStore(nimbusDb)
    .WithNimBusWebAppNotifications(webApp)
    .WaitForCompletion(topology);
```

The Resolver and the WebApp must get the same store, and every endpoint must
`WaitForCompletion(topology)`: `WaitFor(topology)` can pass on first start but hangs a
rebuild or restart once the job has finished. Use `WithNimBusCosmosStore` for a Cosmos DB
store, and `httpsPort:` or `httpPort:` on `AddNimBusWebApp` for fixed ports.

For platform-only CLI/CI deployments without Aspire, `nb setup` and `nb deploy apps` deploy the
Functions-hosted Resolver and the WebApp from `Akaule.NimBus.Deploy`. See
[deployment.md](deployment.md).

## Production checklist

- Set `MaxConcurrentSessions` deliberately. The Worker default is `8`; raise it
  for high-throughput endpoints (16–32 is the usual first move) or lower it to
  `1` if you need to serialize the endpoint. See
  [Throughput Tuning](throughput-tuning.md).
- Keep handlers idempotent. NimBus gives ordered, at-least-once processing, not
  exactly-once side effects.
- Use a stable `MessageId` when the source event has a natural unique key.
- Prefer the outbox when publishing is coupled to a local database transaction.
- Run the deferred-message replay path for every subscriber endpoint.
- Classify poison payloads as permanent failures so they do not burn retry
  budget.
- Map external-system failures to typed exceptions in the client, and retry
  them with `AddExceptionRule<T>` rules, not text rules.
- Keep hidden HTTP retries off the external-system client: no standard
  resilience handler, a short timeout, and vendor SDK retries turned down. Every
  attempt must fit inside the message lock.
- With a circuit breaker, host the adapter as a Worker and set
  `PrefetchCount = 0`.
- Export NimBus OpenTelemetry meters and sources from every host.
- Provision topology before deployment and keep endpoint names consistent across
  code, config, and platform definitions.

## Common pitfalls

- **Messages stay pending**: the handler is not registered, the receiver/trigger
  is missing, or the trigger's topic/subscription settings point to the wrong
  entity.
- **A Worker processes one message at a time**: `MaxConcurrentSessions` was set
  to `1` (or the endpoint only ever has a single session).
- **Functions app starts but nothing is consumed**: `AddNimBusSubscriber(...)`
  exists, but there is no `[ServiceBusTrigger]` function, or
  `IsSessionsEnabled = true` is missing on the main subscription trigger.
- **Outbox rows are written but never published**: `OutboxDispatcherSender` or
  `AddNimBusOutboxDispatcher(...)` is missing.
- **Outbox dispatcher fails on first startup**: `AutoCreateTable` is false and the
  outbox table has not been created or upgraded with `EnsureTableExistsAsync()`
  (`Invalid object name` or `Invalid column name 'ParkedAtUtc'`).
- **Every message is dead-lettered by validation**: required event metadata such
  as `EventId` or `EventTypeId` is missing. Fix the publisher side.

## Where to go next

- [getting-started.md](getting-started.md) - first publisher/subscriber path.
- [sdk-api-reference.md](sdk-api-reference.md) - publisher, subscriber, retry,
  outbox, and request/response APIs.
- [orchestration.md](orchestration.md) - application-owned process managers,
  durable state, timeouts, and compensation.
- [azure-functions-hosting.md](azure-functions-hosting.md) - isolated worker
  setup, `host.json`, triggers, and deferred processor function.
- [worker-hosting.md](worker-hosting.md) - the Worker in Azure Container Apps:
  identity, scaling, replicas, and shutdown.
- [pipeline-middleware.md](pipeline-middleware.md) - custom middleware and
  lifecycle observers.
- [error-handling.md](error-handling.md) - retry, dead-letter, and failure
  classification behavior.
- [deferred-messages.md](deferred-messages.md) - session blocking and deferred
  replay.
- [circuit-breaker.md](circuit-breaker.md) - breaker options, what counts, and
  the Functions limitation.
- [inbox-pattern.md](inbox-pattern.md) - consumer inbox registration and
  guarantees.
- [testing.md](testing.md) - NimBus's own test suites and instrumentation tests.
