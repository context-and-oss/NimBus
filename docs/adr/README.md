# Architecture Decision Records

This directory contains Architecture Decision Records (ADRs) for the NimBus platform. Each ADR captures the context, decision, and consequences of a significant technical choice.

## Index

| ADR | Title | Status | Date |
|-----|-------|--------|------|
| [001](001-session-based-ordering.md) | Use Service Bus sessions for ordered delivery | Accepted | 2026-01 |
| [002](002-centralized-resolver.md) | Centralized Resolver for message state tracking | Accepted | 2026-01 |
| [003](003-separated-deferred-processor.md) | Separated DeferredProcessor in subscriber apps | Accepted | 2026-03 |
| [004](004-pipeline-behavior-pattern.md) | Delegate-based pipeline behaviors over ASP.NET middleware | Accepted | 2026-03 |
| [005](005-transactional-outbox-sql-server.md) | Transactional outbox with SQL Server | Accepted | 2026-02 |
| [006](006-standard-logging.md) | Microsoft.Extensions.Logging over custom abstraction | Accepted | 2026-04 |
| [007](007-code-first-catalog-export.md) | Code-first EventCatalog and AsyncAPI export | Accepted | 2026-04 |
| [008](008-per-endpoint-cosmos-containers.md) | Per-endpoint Cosmos DB containers | Accepted | 2026-01 |
| [009](009-orchestration-via-application-services.md) | Orchestration via application services, not a saga framework | Accepted | 2026-04 |
| [010](010-pluggable-message-storage.md) | Pluggable message storage providers (SQL Server + Cosmos DB) | Accepted | 2026-05 |
| [012](012-pending-handoff.md) | PendingHandoff outcome for async message completion | Accepted | 2026-05 |
| [013](013-cloudevents-interoperability.md) | CloudEvents 1.0 interoperability layer | Accepted | 2026-07 |
| [014](014-commands-single-consumer.md) | Commands are events with an enforced single consumer | Accepted | 2026-07 |
| [015](015-customer-deployment-distribution.md) | Customer deployments: starter repo now, packaged deployables next | Accepted | 2026-08 |
| [016](016-private-networking-mode.md) | Private networking is an opt-in, bring-your-own-network deployment mode | Accepted | 2026-09 |
| [017](017-single-cosmos-tracking-container.md) | One Cosmos DB tracking container, partitioned by endpoint | Deferred | 2026-09 |
| [018](018-optional-store-capabilities-and-dashboard-tokens.md) | Optional store capabilities for the Monitor, and read-only dashboard tokens | Accepted | 2026-11 |
| [019](019-terminal-response-stale-write-guard.md) | A store-side stale-write guard, with terminal responses recognised by message id | Accepted | 2026-09 |
| [020](020-in-repo-service-bus-emulator.md) | An in-repo Service Bus emulator instead of the Microsoft emulator | Accepted | 2026-08 |
| [021](021-mcp-operator-access-model.md) | The operator MCP server lives in the WebApp, under a deployment ceiling and a live Owner policy | Accepted | 2026-10 |
| [022](022-agent-api-keys.md) | Agent API keys for agents that cannot use Entra tokens | Accepted | 2026-10 |
| [023](023-agents-classify-nimbus-calls-no-model.md) | Customer agents classify and act; NimBus calls no model | Accepted | 2026-11 |
| [024](024-webapp-manage-pages-and-workspace.md) | Manage pages split by job, in a workspace with an inspector drawer | Accepted | 2026-10 |
| [025](025-aspire-hosting-api.md) | `AddNimBus()` as one Aspire resource, deployed through `nb setup` | Accepted | 2026-12 |
| [026](026-azure-cost-visibility.md) | Azure cost visibility in the WebApp, read live from Cost Management | Accepted | 2026-12 |
