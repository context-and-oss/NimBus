# Where contributions are most welcome

This is a curated list of areas where external contributions are actively wanted, with a rough size and whether the work touches core (and therefore needs an ADR/design review first — see [CONTRIBUTING.md](../CONTRIBUTING.md#design-review--adrs)). It's a starting point for the conversation, not a fixed backlog — open a [backlog issue](../.github/ISSUE_TEMPLATE/backlog-item.yml) to claim or propose an item.

Sizes are rough, pre-discovery: **S** ≈ a few days, **M** ≈ ~1–2 weeks, **L** ≈ multi-week.

## Best first areas

These are self-contained, have clear boundaries, and don't require deep changes to core contracts.

| Area | Size | Core change / ADR? | Notes |
|------|------|--------------------|-------|
| **Additional pipeline behaviors** — for example consumer-side rate limiting | S–M | No | Implement `IMessagePipelineBehavior`, register via `AddPipelineBehavior<T>`. The [circuit breaker](circuit-breaker.md) has shipped, and [rate limiting](rate-limiting.md) covers the WebApp's HTTP API, not message handling. Good entry point to the pipeline model — see [Pipeline middleware](pipeline-middleware.md). |
| **More notification channels** | S | No | Webhook, Teams and email ship in `NimBus.Extensions.Notifications` ([Notification channels](notifications.md)); a new channel implements `INotificationChannel`. Purely additive. |
| **WebApp enhancements** | S–L | No (enhance, don't rewrite) | Incremental UI/UX improvements to the Management UI. See the two larger visualization items below. |
| **Docs & samples** | S | No | Getting-started polish, new sample adapters, ADR write-ups, flow diagrams. |

## Larger, higher-value items

Worth co-designing. These map directly to what evaluating teams have asked for.

| Area | Size | Core change / ADR? | Notes |
|------|------|--------------------|-------|
| **Interface/integration visualization in the Management UI** | L | Partly (new derived model) | Model logical *interfaces* (one-way, single event-type flow) and physical *integrations* (same-direction flows between the same two systems) and render the relationship graph. The underlying data already exists (event types, producers/consumers, forwarding topology); this is a modeling + visualization layer. Confirm the definitions map cleanly first. |
| **Native message-journey view** | L | Partly | A unified cross-adapter message journey / trace waterfall inside the Management UI, with drill-down from a dashboard to the failing/blocking step. The WebApp has a per-event flow timeline and an endpoint Flow page, but no cross-adapter trace waterfall. Tracing data already flows (W3C context + OpenTelemetry, six `ActivitySource`s); this surfaces it natively from the tracking store. |
| **Additional storage providers** | M–L | Yes (implements storage abstractions) | Implement `INimBusMessageStore` and the other store contracts listed in [Adding a new provider](storage-providers.md#adding-a-new-provider), and pass the conformance suite in `NimBus.Testing`. ADR needed; follow the pattern of the Cosmos and SQL Server providers (ADR-010). |

## Roadmap context

The broader roadmap lives in the [backlog issues](../.github/ISSUE_TEMPLATE/backlog-item.yml) and the [ADRs](adr). Current bands:

- **Not yet built:** Claim-Check (offloading large payloads) and Source Generators.

Shipped from earlier bands: the [circuit breaker](circuit-breaker.md), the [consumer inbox](inbox-pattern.md), [notification channels](notifications.md), the [orchestration guide](orchestration.md), [message versioning](message-versioning.md) (a policy plus `nb asyncapi diff`), [CloudEvents](cloudevents.md), and failed-message hooks through `IMessageLifecycleObserver` ([Lifecycle observers](extensions.md#2-lifecycle-observers)).

## Out of scope

Please don't start these without a prior conversation — see [What we will and won't take](../CONTRIBUTING.md#what-we-will-and-wont-take). In short: no transport abstraction, no NServiceBus parity chase, no WebApp rewrite, no event sourcing without a concrete use case.
