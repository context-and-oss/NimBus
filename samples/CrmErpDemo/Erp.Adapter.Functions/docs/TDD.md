# Technical Design Document — Erp.Adapter.Functions

<!--
  Legend:
    [AUTO]  — derived from source code; safe to regenerate.
    [HUMAN] — owned by business / NFR / security; see Appendix B.
    [MIXED] — AI-drafted, human must review.
-->

| | |
|---|---|
| **Document type** | TDD (Technical Design Document) |
| **Adapter** | Erp.Adapter.Functions (`Erp.Adapter.Functions`, Aspire resource `erp-adapter`) |
| **Status** | Draft |
| **Version** | 0.1 |
| **Owner** | {TBD — see Appendix B} |
| **Source repository** | `samples/CrmErpDemo/Erp.Adapter.Functions` (in the NimBus repo) |
| **Deployment unit(s)** | `erp-adapter` Functions app (via Aspire / Azure Functions isolated worker) |
| **Runtime** | .NET 10 (`net10.0`), Azure Functions isolated worker (`FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`) |
| **NimBus version** | Project references (`NimBus.SDK`, `NimBus.ServiceDefaults`) — no NuGet pin |
| **Last reviewed** | 2026-05-22 |
| **Next review** | {TBD} |

> **Scope of this document.** Technical implementation of `Erp.Adapter.Functions` for developers and operations. Covers the subscriber path that applies CRM-originated events to the ERP API, and the PendingHandoff async-completion path that delegates settlement to `Erp.Api`. The ERP-originated publishes (`ErpCustomerCreated`, `ErpContactCreated`, ...) are produced by `Erp.Api`'s transactional outbox, not by this adapter — they appear in the endpoint contract for completeness but are out of scope here. Contains no business rationale; the demo's storyline lives in [`../../README.md`](../../README.md) and the higher-level NimBus docs.

---

## 1. Adapter purpose, scope, responsibilities

### 1.1 Purpose  <!-- [MIXED] -->

Bridge from NimBus to the ERP API on the `ErpEndpoint` topic: apply CRM-originated events (account/contact create, update, delete) into ERP via idempotent HTTP calls, plus host the async PendingHandoff demo path for `CrmAccountCreated`.

### 1.2 Scope  <!-- [MIXED] -->

| In scope | Out of scope |
|---|---|
| Subscribing to `ErpEndpoint` and applying inbound `Crm*` events via the ERP REST API | Originating outbound `Erp*` events — owned by `Erp.Api` via the transactional outbox |
| Deferred-message replay on the `deferredprocessor` subscription | NimBus topology provisioning (owned by `CrmErpDemo.Provisioner`) |
| Answering CRM's synchronous credit check, and executing the credit-hold and order process commands | Sign-in to the ERP API, which `Erp.Api` owns (§2.5) |
| PendingHandoff registration: hand off a `CrmAccountCreated` to `Erp.Api`'s `HandoffJobBackgroundService` and return `MarkPendingHandoff` so siblings defer | Realistic tax/currency/shipping math, multi-tenancy |
| Demo-only ErrorMode / ServiceMode / processing-delay switches | Topics and subscriptions of the other endpoints |
| A read-only MCP server that shows an operations agent what ERP holds (§6.6) | |
| Idempotent HTTP calls to `Erp.Api` (upsert / delete) | The `IHandoffClient.CompleteAsync` / `FailAsync` settlement itself — that lives in `Erp.Api` |

### 1.3 Responsibilities  <!-- [AUTO] — derived from `Program.cs`, `Functions/*`, `Handlers/*` -->

1. **Subscribe to `ErpEndpoint` via Azure Functions Service Bus trigger.** `ErpEndpointFunction` is decorated with `[ServiceBusTrigger("%TopicName%", "%SubscriptionName%", Connection = "AzureWebJobsServiceBus", IsSessionsEnabled = true)]` and delegates to `ISubscriberClient.Handle(...)` — NimBus then runs the pipeline (§4.7) and dispatches to registered `IEventHandler<T>` implementations. Topic and subscription are bound from `%TopicName%` / `%SubscriptionName%` environment variables (`ErpEndpoint` / `ErpEndpoint` in `local.settings.json`).
2. **Apply inbound CRM events.** `HttpClient`-typed `IErpApiClient` calls back into `Erp.Api`:
   - `CrmAccountCreated` → `CrmAccountCreatedHandler` → `PUT /api/customers/by-crm/{AccountId}` (or PendingHandoff path — see §5).
   - `CrmAccountUpdated` → `CrmAccountUpdatedHandler` → `PUT /api/customers/by-crm/{AccountId}` with the optional `ErpCustomerId` threaded through.
   - `CrmAccountDeleted` → `CrmAccountDeletedHandler` → `POST /api/customers/by-crm/{AccountId}/deleted`.
   - `CrmContactCreated` / `CrmContactUpdated` → `PUT /api/contacts/upsert/{ContactId}`.
   - `CrmContactDeleted` → `POST /api/contacts/{ContactId}/deleted`.
   - `ErpCreditCheckRequested` → `ErpCreditCheckRequestedHandler` → `GET /api/customers/by-crm/{AccountId}`, answered with an `ErpCreditCheckResult` (see §6.5).
   - `PlaceCustomerOnCreditHold` (command) → `PlaceCustomerOnCreditHoldHandler` → `PUT /api/customers/credit-hold/by-crm/{AccountId}` (see §6.5).
   - `ReserveOrderStock`, `IssueOrderInvoice`, `ReleaseOrderStock` (commands from the order process manager) → `PUT /api/sales-orders/{OrderId}/reservation`, `/invoice`, `/release` (see §6.4).
3. **PendingHandoff registration.** When `Erp.Api` reports handoff mode ON, `CrmAccountCreatedHandler` POSTs the job coordinates to `Erp.Api`'s `/api/internal/handoff-jobs` endpoint, then calls `context.MarkPendingHandoff(reason, externalJobId, expectedBy)` and returns. NimBus settles the inbound message as `Pending+Handoff`; siblings on the same session defer. Settlement happens later via `IHandoffClient` from `Erp.Api`'s `HandoffJobBackgroundService` — out of scope for this adapter (see §6.2).
4. **Deferred-message replay.** `ErpDeferredProcessorFunction` is triggered by `[ServiceBusTrigger("%TopicName%", "deferredprocessor", IsSessionsEnabled = false)]` and forwards to `DeferredMessageDispatcher.ProcessAsync(message, processor, "ErpEndpoint")` so messages parked behind an unblocked session are replayed in the order they were deferred.
5. **Surface demo switches.** ErrorMode (handler-level, throws the exception of the selected failure reason), ServiceMode (pipeline middleware, throws `ServiceModeRejectedException`) and the processing delay (pipeline middleware, holds a message that passed service mode for the configured time) let the demo exercise NimBus from the ERP web UI without touching real downstream code.
6. **Raise alerts.** `AddNimBusNotifications` posts a webhook to `Erp.Api`'s `/api/webhooks/notifications` when a message's initial delivery fails, or when a message is dead-lettered or meets a blocked session; `erp-web` shows it as an operator alert. An adapter instance sends one alert per event and severity in five minutes.
7. **Serve the adapter MCP server.** `AdapterMcpFunction` answers at `/api/mcp` when an Entra tenant and audience are configured, and with 404 otherwise (see §6.6).

### 1.4 Versioning  <!-- [MIXED] -->

The adapter ships with the demo (`samples/CrmErpDemo/`) and follows the NimBus repo version. The public surface is the NimBus event contract (`Produces<>` / `Consumes<>` in `CrmErpDemo.Contracts/Endpoints/ErpEndpoint.cs`); breaking it requires coordinated changes in `Crm.Adapter` and `Erp.Api`. New handlers and additive event fields are MINOR. Schema-breaking changes (renamed property, type change, removed `[SessionKey]`, removed event) are MAJOR.

### 1.5 Architecture at a glance  <!-- [MIXED] -->

`Erp.Adapter.Functions` is an Azure Functions isolated worker that hosts two independent Service Bus triggers, a session-aware subscriber (`ErpEndpointFunction`) and a deferred-message replayer (`ErpDeferredProcessorFunction`), and one HTTP trigger, the adapter MCP server (`AdapterMcpFunction`). Inbound handlers are stateless — they call back into `Erp.Api` over HTTP (typed `HttpClient` with Aspire service discovery). The CrmErpDemo follows an origin-prefixed event-naming convention: `Crm*` events come from CRM and `Erp*` events from ERP, except `ErpCreditCheckRequested`, which CRM sends. `Erp.Api` owns the transactional outbox and dispatches ERP's events — the adapter publishes no event (it only sends the credit check's reply), even though `ErpEndpoint` declares `Produces<>` rows (those declarations describe what the *endpoint* produces; the publisher is `Erp.Api`).

| Direction | Source | Target | Event family | Handler / route | Ordering key | Criticality | Owner |
|---|---|---|---|---|---|---|---|
| NimBus → ERP | NimBus topic `ErpEndpoint` | `Erp.Api` (HTTP) | `CrmAccountCreated`, `CrmAccountUpdated`, `CrmAccountDeleted` | [`CrmAccount*Handler`](#5-worked-integration--crm-account-mirroring) | `AccountId` | {TBD} | {TBD} |
| NimBus → ERP | NimBus topic `ErpEndpoint` | `Erp.Api` (HTTP) | `CrmContactCreated`, `CrmContactUpdated`, `CrmContactDeleted` | [`CrmContact*Handler`](#61-crm-originated-contact-mirroring) | `ContactId` | {TBD} | {TBD} |
| NimBus → ERP | NimBus topic `ErpEndpoint` | `Erp.Api` (HTTP) | `ErpCreditCheckRequested` (request), `PlaceCustomerOnCreditHold` (command) | [Credit check and credit hold](#65-credit-check-and-credit-hold) | `AccountId` | {TBD} | {TBD} |
| NimBus → ERP | NimBus topic `ErpEndpoint` | `Erp.Api` (HTTP) | `ReserveOrderStock`, `IssueOrderInvoice`, `ReleaseOrderStock` (commands) | [Order process commands](#64-order-process-commands) | `OrderId` | {TBD} | {TBD} |
| NimBus → ERP (async) | NimBus topic `ErpEndpoint` | `Erp.Api` `HandoffJobBackgroundService` | `CrmAccountCreated` (when handoff mode ON) | [PendingHandoff registration](#62-pendinghandoff-async-completion) | `AccountId` | {TBD} | {TBD} |
| ERP → NimBus | `Erp.Api` (direct publish via outbox) | NimBus topic `ErpEndpoint` | `ErpCustomerCreated`, `ErpCustomerUpdated`, `ErpCustomerDeleted`, `ErpContact*` | `IPublisherClient` in `Erp.Api` (dispatched from `nimbus.OutboxMessages`) | `AccountId` / `ContactId` | {TBD} | {TBD} |

> Criticality + owner are open questions — see Appendix B.

---

## 2. Technical architecture

### 2.1 System context (C4 Level 1)  <!-- [MIXED] -->

```mermaid
graph TB
    user(["<b>CRM user</b><br/>[Person]<br/><i>Creates / updates accounts<br/>and contacts in Crm.Web</i>"])

    crm["<b>CRM (Crm.Web + Crm.Api + Crm.Adapter)</b><br/>[Software system]<br/><i>Publishes Crm* events directly to NimBus</i>"]
    adapter["<b>Erp.Adapter.Functions</b><br/>[Software system]<br/><i>Applies Crm* events into Erp.Api;<br/>registers PendingHandoff jobs</i>"]
    nimbus["<b>NimBus</b><br/>[Software system]<br/><i>Service Bus topic ErpEndpoint +<br/>Resolver + WebApp</i>"]
    erp["<b>ERP (Erp.Api + Erp.Web + erp DB)</b><br/>[Software system]<br/><i>SPA + REST + outbox dispatcher;<br/>publishes Erp* events</i>"]

    user -->|edits accounts / contacts| crm
    crm -->|publishes Crm* events to| nimbus
    nimbus -->|delivers Crm* events to| adapter
    adapter -->|HTTP upsert / delete /<br/>handoff registration| erp
    erp -->|publishes Erp* events to| nimbus

    classDef person    fill:#08427b,stroke:#0b3d91,color:#ffffff
    classDef system    fill:#1168bd,stroke:#0b3d91,color:#ffffff
    classDef external  fill:#8a8a8a,stroke:#545454,color:#ffffff

    class user person
    class adapter system
    class crm,nimbus,erp external
```

### 2.2 Container diagram (C4 Level 2)  <!-- [AUTO] — derived from `CrmErpDemo.AppHost/Program.cs` and `Erp.Adapter.Functions/Program.cs` -->

```mermaid
graph TB
    crm["<b>Crm.Api / Crm.Adapter</b><br/>[Software system]"]
    nimbusSb["<b>NimBus Service Bus</b><br/>[Software system]<br/><i>Topic ErpEndpoint<br/>(provisioned by CrmErpDemo.Provisioner)</i>"]

    subgraph erpSys["ERP (Erp.Web + Erp.Api + Erp.Adapter.Functions)"]
        web["<b>erp-web</b><br/>[Container: Vite SPA]<br/><i>React + TS UI</i>"]
        api["<b>erp-api</b><br/>[Container: ASP.NET Core minimal API]<br/><i>CRUD over erp DB;<br/>publishes via outbox;<br/>hosts HandoffJobBackgroundService</i>"]
        adapter["<b>erp-adapter</b><br/>[Container: Azure Functions isolated]<br/><i>[ServiceBusTrigger] handlers;<br/>deferred-processor function</i>"]
        sql[("<b>erp DB</b><br/>[Container: SQL Server]<br/><i>Entities + nimbus.OutboxMessages</i>")]
    end

    user(["<b>ERP user / CRM user</b><br/>[Person]"]) -->|HTTPS| web
    web -->|HTTPS<br/>service discovery| api
    api -->|EF Core<br/>same SQL transaction| sql
    api -.->|polls outbox 1s<br/>publishes Erp* events| nimbusSb
    nimbusSb -->|delivers Crm* events<br/>session-aware<br/>topic ErpEndpoint / sub ErpEndpoint| adapter
    adapter -->|HTTP PUT/POST<br/>typed HttpClient| api
    crm -->|publishes Crm* events to| nimbusSb

    classDef container fill:#1168bd,stroke:#0b3d91,color:#ffffff
    classDef store     fill:#1168bd,stroke:#0b3d91,color:#ffffff
    classDef external  fill:#8a8a8a,stroke:#545454,color:#ffffff
    classDef boundary  fill:none,stroke:#1168bd,stroke-dasharray:4 4,color:#1168bd
    classDef person    fill:#08427b,stroke:#0b3d91,color:#ffffff

    class web,api,adapter container
    class sql store
    class crm,nimbusSb external
    class user person
    class erpSys boundary
```

### 2.3 Azure resources  <!-- [AUTO] — from `CrmErpDemo.AppHost/Program.cs` -->

The demo runs locally via .NET Aspire, and `aspire deploy` puts it in Azure Container Apps. The adapter is **not** declared with separate Bicep/Terraform.

| Resource | Aspire reference | Purpose |
|---|---|---|
| SQL Server (a container locally, Azure SQL when deployed) | `builder.AddSqlServer("sql")` / `builder.AddAzureSqlServer("sql")` | Hosts the `erp` database (entities + `nimbus.OutboxMessages`) |
| `erp` database | `sql.AddDatabase("erp")` | ERP entities used by `Erp.Api`; not referenced by the adapter |
| Service Bus connection | `servicebus` (the NimBus emulator, a connection string, or a Service Bus namespace when deployed) | Topic `ErpEndpoint` (provisioned by `CrmErpDemo.Provisioner`) |
| Cosmos DB connection (optional) | `builder.AddConnectionString("cosmos")` | Used by `NimBus.Resolver` and `nimbus-ops` when `--StorageProvider cosmos`; not used by the adapter directly |
| `erp-adapter` Functions project | `builder.AddAzureFunctionsProject<Projects.Erp_Adapter_Functions>("erp-adapter")` | This adapter |
| `erp-api` project | `builder.AddDotnetProject("erp-api", "../Erp.Api/Erp.Api.csproj")` | Target of adapter HTTP callbacks + handoff settlement |
| `provisioner` project | `builder.AddDotnetProject("provisioner", "../CrmErpDemo.Provisioner/CrmErpDemo.Provisioner.csproj")` | Creates the topics and subscriptions of every demo endpoint |

Aspire `WithReference` calls on `erp-adapter`: `servicebus` (as `AzureWebJobsServiceBus`), `erpApi` (service-discovery URL).

> **NimBus topology** (Service Bus topic + subscription, Cosmos containers for Resolver state per ADR-008) is provisioned by `CrmErpDemo.Provisioner` from the `Endpoint` declaration. The adapter does not own the topic; the topic name equals the endpoint class name (`ErpEndpoint`).

### 2.4 Endpoints and authorisation  <!-- [AUTO] -->

**Inbound (adapter exposes):**

| Endpoint | Path | Auth | Caller |
|---|---|---|---|
| NimBus subscription | n/a (Service Bus session-aware trigger on `ErpEndpoint` / sub `ErpEndpoint`) | Connection string locally, managed identity in Azure | NimBus |
| Deferred-processor subscription | n/a (Service Bus trigger on `ErpEndpoint/deferredprocessor`, no sessions) | Connection string locally, managed identity in Azure | NimBus |
| Adapter MCP server | `/api/mcp` (HTTP trigger; 404 without `AdapterMcp:TenantId` and `AdapterMcp:Audience`) | Entra token with the configured read role (`Adapter.Read` by default), checked by `AdapterMcpHandler` | Operations agents |

**Outbound (adapter calls):**

| Target | URL pattern | Auth |
|---|---|---|
| `erp-api` (customer upsert, and lookup for the credit check) | `{erp-api}/api/customers/by-crm/{accountId}` | As below; typed `HttpClient` with Aspire service discovery |
| `erp-api` (customer delete) | `{erp-api}/api/customers/by-crm/{accountId}/deleted` | As below |
| `erp-api` (credit hold) | `{erp-api}/api/customers/credit-hold/by-crm/{accountId}` | As below |
| `erp-api` (contact upsert) | `{erp-api}/api/contacts/upsert/{contactId}` | As below |
| `erp-api` (contact delete) | `{erp-api}/api/contacts/{contactId}/deleted` | As below |
| `erp-api` (sales orders) | `{erp-api}/api/sales-orders/{orderId}/reservation`, `/invoice`, `/release` | As below |
| `erp-api` (demo switch probes) | `{erp-api}/api/admin/error-mode`, `/service-mode`, `/handoff-mode`, `/processing-delay` | As below; 2s timeout |
| `erp-api` (handoff job registration) | `{erp-api}/api/internal/handoff-jobs` | As below |
| `erp-api` (notification webhook) | `{erp-api}/api/webhooks/notifications` | As below |
| Service Bus | `sb://{servicebus-namespace}/ErpEndpoint` | Connection string (`AzureWebJobsServiceBus`) locally, managed identity (`AzureWebJobsServiceBus__fullyQualifiedNamespace`) in Azure |

> **Calls to `erp-api`.** A local run has no sign-in. In the Azure deployment `erp-api` requires it, and every client above presents the shared demo service key (`Demo__ServiceKey`, header `X-Demo-Service-Key`). A production adapter would use an identity of its own instead; see §8.

### 2.5 Security  <!-- [MIXED] -->

| Control | Implementation |
|---|---|
| Adapter → `erp-api` auth | None locally; the shared demo service key in Azure, sent only to `erp-api`'s origin |
| Adapter → Service Bus auth | Connection string from `AzureWebJobsServiceBus` locally; managed identity in Azure |
| Adapter → SQL `erp` | n/a — ERP persistence is owned by `Erp.Api` |
| Inbound HTTP auth | The MCP server at `/api/mcp` is the only HTTP surface. It accepts only Entra tokens issued for the configured app registration that carry the configured read role (`Adapter.Read` by default) |
| Secrets | User secrets on the AppHost locally, Aspire secret parameters in Azure; not stored in code |
| Error text and stack traces | `IncludeStackTraceInErrorResponses` is on: the failing handler's stack trace is stored with the error text, so the WebApp's **Technical details** can show it. The SDK default is off |
| PII in logs | Handlers log identifiers and some business fields: `LegalName`, who requested a credit check (`RequestedBy`, marked `[Sensitive]` on the event), the free-text reasons of a credit hold and a stock release, and an order's SKU and quantity. Review them before any production lift. |
| TLS | Inherits Aspire / Functions host defaults |

> **Production lift checklist** (out of scope for the demo, recorded for §8 / Appendix B):
> - Replace the shared demo service key with an identity of the adapter's own on calls to `Erp.Api`.
> - Decide deliberately whether to store stack traces (`IncludeStackTraceInErrorResponses`).
> - Drop `LegalName` from happy-path logs or scrub via Application Insights telemetry processor.
> - Emit Key Vault references for any non-Aspire-injected secrets.

### 2.6 Configuration  <!-- [AUTO] -->

| Source | Content |
|---|---|
| `host.json` | Functions Service Bus extension settings: `prefetchCount=0`, `autoCompleteMessages=false`, `maxAutoLockRenewalDuration=00:05:00`, `maxConcurrentSessions=32`, `sessionIdleTimeout=00:00:05` (most sessions carry one message, so a long idle wait only holds the slot), exponential client retry (3 attempts, 0.8s base, 1m cap) |
| `local.settings.json` | `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`, `AzureWebJobsStorage=UseDevelopmentStorage=true`, `TopicName=ErpEndpoint`, `SubscriptionName=ErpEndpoint` |
| Connection strings (Aspire-injected) | `AzureWebJobsServiceBus` (used by both `[ServiceBusTrigger]` attributes and the manually-registered `ServiceBusClient`) |
| Service-discovery keys | `services:erp-api:https:0` / `services:erp-api:http:0` — resolved from Aspire `WithReference(erpApi)`; falls back to `Erp:ApiBaseUrl` if missing |
| Azure only | `AzureWebJobsServiceBus__fullyQualifiedNamespace`, `Demo__ServiceKey`, `APPLICATIONINSIGHTS_CONNECTION_STRING` |
| Optional, locally and in Azure | `AdapterMcp__TenantId`, `AdapterMcp__Audience` and `AdapterMcp__ApplicationIdUri` (the MCP server, §6.6) |
| Hard-coded | `deferredprocessor` subscription name (in `ErpDeferredProcessorFunction`); the pipeline order (§4.7) |

> TODO(human): consider promoting `TopicName` and `SubscriptionName` out of `local.settings.json` into App Settings / Key Vault references for any non-Aspire deployment.

---

## 3. Events and triggers

**Source of truth:** `samples/CrmErpDemo/CrmErpDemo.Contracts/Endpoints/ErpEndpoint.cs`.

The endpoint class extends `NimBus.Core.Endpoints.Endpoint` and declares the contract via `Produces<TEvent>()` / `Consumes<TEvent>()`. The class name (`ErpEndpoint`) is the topic name. `ISystem.SystemId = "Erp"`.

See [`events.md`](./events.md) for field-level event schemas and full mapping tables. This section is the index.

### 3.1 Consumed events (NimBus → adapter)  <!-- [AUTO] -->

| Event | Handler (`IEventHandler<T>`) | Direction / outcome | Notes |
|---|---|---|---|
| `CrmAccountCreated` | `CrmAccountCreatedHandler` (`Handlers/`) | Branch: handoff mode ON → register job + `MarkPendingHandoff`; else → `PUT /api/customers/by-crm/{AccountId}` | The only handler that exercises the PendingHandoff path |
| `CrmAccountUpdated` | `CrmAccountUpdatedHandler` (`Handlers/`) | `PUT /api/customers/by-crm/{AccountId}` with optional `ErpCustomerId` threaded through | Idempotent on `AccountId` |
| `CrmAccountDeleted` | `CrmAccountDeletedHandler` (`Handlers/`) | `POST /api/customers/by-crm/{AccountId}/deleted` | Soft-delete |
| `CrmContactCreated` | `CrmContactCreatedHandler` (`Handlers/`) | `PUT /api/contacts/upsert/{ContactId}` | ERP API resolves `AccountId` → `Customer.Id` via `Customers.CrmAccountId` |
| `CrmContactUpdated` | `CrmContactUpdatedHandler` (`Handlers/`) | `PUT /api/contacts/upsert/{ContactId}` | Idempotent on `ContactId` |
| `CrmContactDeleted` | `CrmContactDeletedHandler` (`Handlers/`) | `POST /api/contacts/{ContactId}/deleted` | Soft-delete |
| `ErpCreditCheckRequested` (request) | `ErpCreditCheckRequestedHandler` (`IRequestHandler<ErpCreditCheckRequested, ErpCreditCheckResult>`) | `GET /api/customers/by-crm/{AccountId}`, then a reply with `Active`, `OnHold`, `Deleted` or `NotFound` | Registered with `AddRequestHandler`; not scanned from the assembly |
| `PlaceCustomerOnCreditHold` (command) | `PlaceCustomerOnCreditHoldHandler` (`Handlers/`) | `PUT /api/customers/credit-hold/by-crm/{AccountId}` | Completes with a warning in the log when ERP has no customer for the account |
| `ReserveOrderStock` (command) | `ReserveOrderStockHandler` (`Handlers/`) | `PUT /api/sales-orders/{OrderId}/reservation` | ERP answers `ErpStockReserved` or `ErpStockRejected` |
| `IssueOrderInvoice` (command) | `IssueOrderInvoiceHandler` (`Handlers/`) | `PUT /api/sales-orders/{OrderId}/invoice` | ERP answers `ErpInvoiceIssued` or `ErpInvoiceRefused` |
| `ReleaseOrderStock` (command) | `ReleaseOrderStockHandler` (`Handlers/`) | `PUT /api/sales-orders/{OrderId}/release` | Compensation; ERP answers `ErpStockReleased` |

### 3.2 Published events (ERP → NimBus, direct from `Erp.Api`)  <!-- [AUTO] -->

The adapter publishes no event. `Erp.Api` writes outbox rows in the same SQL transaction as the entity mutation (via `OutboxScope`), and `Erp.Api`'s `AddNimBusOutboxDispatcher` polls and forwards them to Service Bus.

| Event | Trigger (in `Erp.Api`) | Published via |
|---|---|---|
| `ErpCustomerCreated` | `PUT /api/customers/by-crm/{id}` (insert path) or `POST /api/customers/` | `OutboxScope` → outbox row → dispatcher → topic `ErpEndpoint` |
| `ErpCustomerUpdated` | `PUT /api/customers/{id}` | Same |
| `ErpCustomerDeleted` | `DELETE /api/customers/{id}` | Same |
| `ErpContactCreated` | `POST /api/contacts/` | Same |
| `ErpContactUpdated` | `PUT /api/contacts/{id}` | Same |
| `ErpContactDeleted` | `DELETE /api/contacts/{id}` | Same |
| `ErpStockReserved`, `ErpStockRejected` | `PUT /api/sales-orders/{orderId}/reservation` | Same |
| `ErpInvoiceIssued`, `ErpInvoiceRefused` | `PUT /api/sales-orders/{orderId}/invoice` | Same |
| `ErpStockReleased` | `PUT /api/sales-orders/{orderId}/release` | Same |

Except for the first acknowledgement of a CRM account (`ErpCustomerCreated`), the customer and contact routes this adapter calls publish nothing: a change that came from CRM is not sent back to it.

### 3.3 Triggers  <!-- [HUMAN] -->

| Trigger | Type | Frequency / schedule | Notes |
|---|---|---|---|
| `[ServiceBusTrigger("%TopicName%", "%SubscriptionName%", IsSessionsEnabled=true)]` | Continuous | Driven by Service Bus delivery | Session-aware. `maxConcurrentSessions=32`, `sessionIdleTimeout=00:00:05`, `prefetchCount=0` (from `host.json`). |
| `[ServiceBusTrigger("%TopicName%", "deferredprocessor", IsSessionsEnabled=false)]` | Continuous | Driven by Service Bus delivery on the `deferredprocessor` sub | Non-session. Forwards to `DeferredMessageDispatcher.ProcessAsync`. |
| `[HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", "delete", Route = "mcp")]` | On request | Driven by operations agents | The adapter MCP server; the handler checks the caller's token itself. |

---

## 4. Common implementation patterns

### 4.1 Handler skeleton  <!-- [AUTO] — `Handlers/CrmAccountUpdatedHandler.cs` -->

```csharp
public sealed class CrmAccountUpdatedHandler(
    IErpApiClient erp,
    IServiceModeClient modeClient,
    ILogger<CrmAccountUpdatedHandler> logger)
    : IEventHandler<CrmAccountUpdated>
{
    public async Task Handle(
        CrmAccountUpdated message,
        IEventHandlerContext context,
        CancellationToken cancellationToken = default)
    {
        await ErrorModeGuard.ThrowIfEnabledAsync(modeClient, context, logger, cancellationToken, message);
        logger.LogInformation("Updating ERP customer from CRM account {AccountId}", message.AccountId);

        await erp.UpsertCustomerAsync(
            message.AccountId,
            new CustomerUpsertPayload(message.ErpCustomerId, message.LegalName, message.TaxId, message.CountryCode),
            cancellationToken);
    }
}
```

Notable points:

- Constructor-injected `HttpClient`-typed client (`IErpApiClient`), demo-mode probe (`IServiceModeClient`), and `ILogger<T>`.
- `ErrorModeGuard.ThrowIfEnabledAsync` runs before an event or command handler does its work — when `Erp.Api` reports error mode ON, it can throw there, and the message is recorded as Failed. Two paths skip it: the PendingHandoff branch of `CrmAccountCreatedHandler`, and the credit check. Which exception it throws follows the failure reason selected in erp-web (`CrmErpDemo.Contracts.Demo.ErpFailureReasons`): the default is `HandlerErrorModeException`; the other simulated reasons throw `TimeoutException`, `ErpPricingThrottledException`, `UnauthorizedAccessException` or `InvalidOperationException` with realistic messages (each recorded as Failed; NimBus then retries the throttled one, but not after an operator's resubmission, §4.3), so the WebApp's Integration Intelligence card has distinct evidence per category. No simulated message quotes the payload. The `application_defect` reason is not simulated: the guard runs `Mapping/CustomerPostingGroup`, which has a deliberate, documented defect, when an account is created or updated. A country missing from its table, such as `FI`, fails with a real `KeyNotFoundException`; other messages go through. The `random` and `mostly_transient` reasons pick one of the reasons per failing message, and the error-mode failure rate (0–1, default 1) decides per delivery whether the guard throws at all, so a resubmit rolls again.
- The handler signature matches the NimBus `IEventHandler<T>` contract: `(T message, IEventHandlerContext context, CancellationToken)`.

`CrmAccountCreatedHandler` is the only handler with a branch: it checks `IHandoffModeClient.GetAsync()` first and, if handoff mode is on, registers a job with `Erp.Api` and calls `context.MarkPendingHandoff(...)` instead of upserting directly. See §5.

### 4.2 Echo-loop prevention  <!-- [AUTO] -->

**Origin-prefixed event names** keep the two directions apart: `Crm*` events come from CRM and `Erp*` events from ERP, except `ErpCreditCheckRequested`, which CRM sends. `ErpEndpoint` consumes none of the events ERP publishes. The provisioner sets `user.From IS NULL` on cross-topic forward rules, so a forwarded copy is not forwarded again.

`Erp.Adapter.Functions` handles the six `Crm*` events, the order process and credit-hold commands, and CRM's `ErpCreditCheckRequested`. It never receives an event ERP published, because the `ErpEndpoint` topic's `ErpEndpoint` subscription is filtered to `user.To = 'ErpEndpoint'`, which excludes ERP's own publishes.

### 4.3 Transient-fault retry  <!-- [AUTO] — one retry rule, in ErpResilience.cs -->

The adapter calls `sub.ConfigureRetryPolicies(...)` in `AddNimBusSubscriber("ErpEndpoint", ...)` with the rules in `ErpResilience.ConfigureRetries`. There is one rule, kept as the sample's retry showcase:

| Matches | Policy | Waits |
|---|---|---|
| `ErpPricingThrottledException` (HTTP 429 from the pricing service; thrown only by the "Rate limited" error-mode reason) | 3 retries, exponential from 2 s, cap 30 s | The exception carries `Retry-After: 5` through `IRetryAfterHint`, so the waits are 5 s, 5 s and 8 s |

- A retry is a NimBus-scheduled message in the same session, which stays blocked meanwhile. Each failed attempt is recorded as **Failed**. When the third retry fails too, an operator resubmits or skips the message.
- No rule matches any other handler exception, including every failure of `erp-api` itself (§4.4): those are recorded as **Failed** on the first attempt, with no retry.
- In the E2E profile the same provider also gets the scripted rule from `E2eExecution.AddE2eRetryRule`. Policies configured on the subscriber replace an `IRetryPolicyProvider` registered in DI, so the rule has to be added here.
- Functions Service Bus extension client retry is configured in `host.json`: exponential, 3 attempts, base 0.8 s, cap 1 m. This applies to Service Bus client operations (lock renewal, completion), **not** to handler invocations.

For a demo this is acceptable; for production, map each failure of the target system to a typed exception and give each kind its own rule. See §8 and `docs/building-adapters.md#resilience`.

### 4.4 Missing-reference-data policy  <!-- [AUTO] -->

| Stance | Used by | Behaviour | Rationale |
|---|---|---|---|
| **Throw** | The handlers that call `erp-api`, except for the two 404s below, via the `EnsureSuccessOrThrowAsync` extension in `ErpApiClient` | A non-2xx response from `erp-api` throws. NimBus records the message as Failed and blocks its session. | Simple, but treats transient (5xx, timeouts) and permanent (4xx) failures alike: both wait for an operator. |
| **Answer** | `ErpCreditCheckRequestedHandler` | A 404 for the customer is the answer `NotFound`. | The caller asked a question. |
| **Skip** | `PlaceCustomerOnCreditHoldHandler` | A 404 for the customer is logged as a warning and the command completes. | The hold can be issued again once the account has synced. |

> **Recommended hardening (see §8):** map the status codes to typed exceptions, give the transient ones (5xx, timeouts) a retry rule, and dead-letter the permanent ones with an `IFailureDispositionClassifier`.

### 4.5 Mapping layer  <!-- [AUTO] -->

The adapter does not own outbound mapping (`Erp.Api/Mapping/*` produces `Erp*` events). For inbound mapping, see [`events.md` §3](./events.md). Handler mapping is direct projection from event fields to `erp-api` request payloads (`CustomerUpsertPayload`, `ContactUpsertPayload`) — no resolvers, no lookups.

### 4.6 Repository / client query discipline  <!-- [AUTO] -->

- All `erp-api` calls use typed `HttpClient` registered via `AddHttpClient<IErpApiClient, ErpApiClient>` with the base URL resolved at startup from Aspire service discovery (`services:erp-api:https:0` / `:http:0`) or `Erp:ApiBaseUrl`.
- Calls use `PutAsJsonAsync` / `PostAsync` and `response.EnsureSuccessOrThrowAsync(...)` (a typed-client extension that includes the operation summary and ERP API name in the thrown exception's message).
- Demo-switch probes (`IServiceModeClient`, `IHandoffModeClient`, `IProcessingDelayClient`) use a 2-second timeout on their own typed `HttpClient` — they are speculative reads and should not extend handler latency materially when ERP is down. A probe that fails counts as "off", and processing continues.
- Every `HttpClient` has the standard resilience handler (`AddServiceDefaults(options => options.UseStandardResilienceHandler = true)`), which retries transient HTTP failures within one delivery. NimBus sees only the failure that is left after those retries.

### 4.7 Pipeline behaviours  <!-- [AUTO] — from `AddNimBus(n => ...)` -->

Registered (in order) via `services.AddNimBus(n => ...)` in `Program.cs`:

1. `LoggingMiddleware`
2. `ValidationMiddleware`
3. `ServiceModeMiddleware` (demo-only — throws `ServiceModeRejectedException` when `Erp.Api` reports service mode ON)
4. `ProcessingDelayMiddleware` (demo-only — holds the message for the time configured in `erp-web` before its handler runs)
5. `E2eMiddleware` (only in the E2E profile)

Consumer span + counters (`nimbus.message.received`, `processed`, `process.duration`) are owned by `ServiceBusAdapter` via `NimBusConsumerInstrumentation` — not a pipeline behavior.

Behaviours run in registration order on inbound dispatch. `ValidationMiddleware` dead-letters a message with an empty event id, and an event request whose event type id is found neither in its properties nor in its body. It does not check the payload; `[Required]` and `[EmailAddress]` on an event are checked by the publisher (`PublisherClient`) before it sends. The rejection `ServiceModeMiddleware` throws dead-letters the message at once: no retry and no session block.

### 4.8 Logging context  <!-- [AUTO] -->

All log records emitted via `Microsoft.Extensions.Logging` (per ADR-006) + OpenTelemetry via `NimBus.ServiceDefaults` and the Functions worker's `UseFunctionsWorkerDefaults()`. `LoggingMiddleware` enriches with `MessageId`, `SessionId`, `EventType`, `HandlerName`, `CorrelationId`. Aspire OTLP exporters route to the dashboard locally; App Insights when wired in deployed environments.

---

## 5. Worked integration — CRM Account mirroring (CRM → ERP, with optional PendingHandoff)

This is the canonical worked example: a `CrmAccountCreated` event from CRM is applied to ERP either synchronously (default) or via the PendingHandoff async path (when handoff mode is ON in `erp-web`).

### 5.1 Functional description  <!-- [HUMAN] -->

A CRM user creates an account in `crm-web`. The `CrmAccountCreated` event lands on the `ErpEndpoint` topic via the cross-topic forwarding subscription. The default outcome is an idempotent upsert into ERP's `Customers` table keyed on `CrmAccountId`, producing the ERP customer id + customer number that ERP later acks back via `ErpCustomerCreated (Origin=Crm)`. When the demo is in handoff mode, the adapter instead registers a `DMF-...` job with `Erp.Api`, returns `Pending+Handoff` to NimBus, and `Erp.Api`'s `HandoffJobBackgroundService` settles the row asynchronously via `IHandoffClient.CompleteAsync` / `FailAsync` after the configured duration.

Success criterion: every `CrmAccountCreated` either reaches `Completed` (synchronous path) or `Pending+Handoff → Completed` (handoff path) without operator intervention. Failures surface in `nimbus-ops` so an operator can resubmit / skip.

### 5.2 Sequence diagram  <!-- [MIXED] — drafted from `Program.cs`, `Functions/ErpEndpointFunction.cs`, `Handlers/CrmAccountCreatedHandler.cs` -->

```mermaid
sequenceDiagram
    autonumber
    actor User as CRM user
    participant CrmApi as crm-api
    participant NB as NimBus (ErpEndpoint topic)
    participant Fn as ErpEndpointFunction
    participant Hnd as CrmAccountCreatedHandler
    participant ErpApi as erp-api
    participant Jobs as HandoffJobBackgroundService

    User->>CrmApi: Create account (Acme GmbH)
    CrmApi->>NB: Publish CrmAccountCreated (session = AccountId)
    NB-->>Fn: Deliver via [ServiceBusTrigger] (session-aware)
    Fn->>Hnd: ISubscriberClient.Handle → handler.Handle

    alt Handoff mode OFF (default)
        Hnd->>ErpApi: GET /api/admin/handoff-mode (off)
        Hnd->>ErpApi: PUT /api/customers/by-crm/{AccountId}
        ErpApi-->>Hnd: 200 OK + ErpCustomerResponse
        Note over ErpApi: outbox row written; dispatcher publishes ErpCustomerCreated later
    else Handoff mode ON
        Hnd->>ErpApi: GET /api/admin/handoff-mode (on, durationSeconds)
        Hnd->>ErpApi: POST /api/internal/handoff-jobs (HandoffJob)
        ErpApi-->>Hnd: 200 OK
        Hnd->>Hnd: context.MarkPendingHandoff(reason, externalJobId, expectedBy)
        Note over Fn,NB: NimBus settles message as Pending+Handoff;<br/>session-mate updates defer
        Note over Jobs: ~DurationSeconds later
        Jobs->>ErpApi: dequeue due job
        alt Failure roll
            Jobs->>NB: IHandoffClient.FailAsync (DMF rejected: ...)
        else Success roll
            Jobs->>ErpApi: PUT /api/customers/by-crm/{AccountId}
            Jobs->>NB: IHandoffClient.CompleteAsync
        end
        Note over NB: Resolver flips audit row to Failed / Completed;<br/>deferred siblings replay
    end
```

*Source: `Erp.Adapter.Functions/Program.cs`, `Functions/ErpEndpointFunction.cs`, `Handlers/CrmAccountCreatedHandler.cs`, `HandoffMode/HandoffJobRegistration.cs`, `Erp.Api/HandoffMode/HandoffJobBackgroundService.cs`.*

### 5.3 Non-functional requirements  <!-- [HUMAN] -->

| Property | Requirement |
|---|---|
| Frequency | Real-time on user action (account create) |
| Message format | JSON event on Service Bus (Newtonsoft.Json) |
| Security | See §2.5 |
| Error handling | Each failed attempt is recorded as Failed. After the initial delivery or an automatic retry, NimBus schedules a retry when a rule matches and retries are left (§4.3). Failures surface in `nimbus-ops` |
| Data volume | {TBD — demo} |
| Performance target | {TBD; handoff path: handler returns in <100 ms; settlement depends on the configured duration slider} |
| Data classification | Demo data only — no real PII |
| Logging retention | Local Aspire dashboard (session lifetime); Resolver retention per storage provider |

> TODO(human): set a meaningful end-to-end target (e.g. "p95 user-action → ERP customer row written < 5 s in sync mode") if the adapter ever moves beyond a demo.

### 5.4 Data entities  <!-- [MIXED] -->

**ERP-side entities** (owned by `Erp.Api`):

- `Customer` — id, customer number, legal name, tax id, country, CRM linkage column (`CrmAccountId`), soft-delete flag.
- `Contact` — id, optional `CustomerId`, name, email, phone, soft-delete flag.

**Event class hierarchy** (in `CrmErpDemo.Contracts/Events`):

```mermaid
classDiagram
    class Event {
        <<NimBus.Core.Events.Event>>
        +GetSessionId(): string
        +Validate(): void
    }
    class CrmAccountCreated {
        +AccountId: Guid
        +LegalName: string
        +TaxId: string?
        +CountryCode: string
        +CreatedAt: DateTimeOffset
    }
    class CrmAccountUpdated {
        +AccountId: Guid
        +ErpCustomerId: Guid?
        +LegalName: string
        +TaxId: string?
        +CountryCode: string
        +UpdatedAt: DateTimeOffset
    }
    class CrmAccountDeleted {
        +AccountId: Guid
        +ErpCustomerId: Guid?
        +DeletedAt: DateTimeOffset
    }
    class CrmContactCreated {
        +ContactId: Guid
        +AccountId: Guid?
        +FirstName: string
        +LastName: string
        +Email: string?
        +Phone: string?
    }
    class CrmContactUpdated {
        +ContactId: Guid
        +AccountId: Guid?
        +FirstName: string
        +LastName: string
        +Email: string?
        +Phone: string?
    }
    class CrmContactDeleted {
        +ContactId: Guid
        +DeletedAt: DateTimeOffset
    }

    Event <|-- CrmAccountCreated
    Event <|-- CrmAccountUpdated
    Event <|-- CrmAccountDeleted
    Event <|-- CrmContactCreated
    Event <|-- CrmContactUpdated
    Event <|-- CrmContactDeleted
```

See [`events.md`](./events.md) for field tables and per-integration mappings.

### 5.5 Error scenarios  <!-- [MIXED] -->

| Scenario | Detection | Behaviour | Operator action |
|---|---|---|---|
| `erp-api` 5xx (transient) | `HttpRequestException` from `EnsureSuccessOrThrowAsync`, after the HTTP client's own retries | Failed; the session is blocked and later messages defer | Resubmit once `erp-api` answers again |
| `erp-api` 4xx (permanent) other than the two 404s in §4.4, for example 422 for a country that is not an ISO code | Same exception type — **not told apart from a transient one (§4.4)** | Failed; the session is blocked | Correct the data in CRM, which publishes a new event, and skip the failed message |
| `erp-api` unreachable (Kestrel down) | `HttpRequestException` (connection refused) | Failed; the session is blocked | Restart `erp-api`, then resubmit |
| No event id, or an event request without an event type id | `ValidationMiddleware`, or an earlier step when the property is missing | Dead-lettered; no session block | Fix the producer |
| Error-mode demo switch ON | `ErrorModeGuard.ThrowIfEnabledAsync` throws the selected reason's exception | Failed on the first attempt; NimBus then retries the "Rate limited" reason up to three times (§4.3) | Flip error mode OFF in `erp-web/Admin`; resubmit |
| Service-mode demo switch ON | `ServiceModeMiddleware` throws `ServiceModeRejectedException` before the handler runs | Dead-lettered at once; no session block | Flip service mode OFF; resubmit |
| Handoff failure | `HandoffJobBackgroundService` calls `IHandoffClient.FailAsync` with canned `DMF rejected: ...` text | Audit row flips to `Failed`; siblings stay deferred until operator action | Skip the failed row in `nimbus-ops`; session unblocks |
| Handoff registration HTTP fails | `HandoffJobRegistration.RegisterAsync` throws | Failed; the session is blocked | Resubmit after fixing `erp-api` |

---

## 6. Other integrations

### 6.1 CRM-originated contact mirroring

- **Trigger.** `Crm.Api` publishes `CrmContactCreated` / `CrmContactUpdated` / `CrmContactDeleted` after a contact mutation in CRM.
- **Events.** Three `CrmContact*` events (created/updated/deleted) — see [`events.md`](./events.md).
- **Direction.** Inbound only (NimBus → ERP).
- **Echo-loop.** Of the contact events, `ErpEndpoint` consumes only CRM's, and the contact routes this adapter calls publish none.
- **Missing-reference policy.** The ERP API resolves the inbound `AccountId` (a *CRM* account id) to its local `Customer.Id` via `Customers.CrmAccountId` before persisting the contact. When no customer matches, it stores the contact without a customer and answers 200, so the handler completes.
- **Deltas from §5.** No handoff branch; pure synchronous upsert / delete. Session key is `ContactId` rather than `AccountId`.

```mermaid
sequenceDiagram
    autonumber
    participant Crm as crm-api / crm-adapter
    participant NB as NimBus (ErpEndpoint topic)
    participant Fn as ErpEndpointFunction
    participant Hnd as CrmContact*Handler
    participant ErpApi as erp-api
    participant Sql as erp DB

    Crm->>NB: Send CrmContact{Created|Updated|Deleted} (session = ContactId)
    NB-->>Fn: Deliver via [ServiceBusTrigger]
    Fn->>Hnd: ISubscriberClient.Handle → handler.Handle
    alt Created / Updated
        Hnd->>ErpApi: PUT /api/contacts/upsert/{ContactId}
        ErpApi->>Sql: UPSERT Contacts (resolve CrmAccountId → Customer.Id)
    else Deleted
        Hnd->>ErpApi: POST /api/contacts/{ContactId}/deleted
        ErpApi->>Sql: UPDATE Contacts SET IsDeleted = 1
    end
    ErpApi-->>Hnd: 200 OK
```

*Source: `Handlers/CrmContactCreatedHandler.cs`, `Handlers/CrmContactUpdatedHandler.cs`, `Handlers/CrmContactDeletedHandler.cs`, `Clients/ErpApiClient.cs`.*

### 6.2 PendingHandoff — async completion

Documented as the alt branch of §5. When `Erp.Api` reports handoff mode ON, the handler registers a `HandoffJob` (see `HandoffMode/IHandoffJobRegistration.cs`) carrying the six `HandoffSettlement` coordinates plus `ExternalJobId`, `DueAt`, and a serialized `PayloadJson`; then calls `context.MarkPendingHandoff(reason, externalJobId, expectedBy)` and returns. NimBus completes the inbound message and writes the audit row as `Pending+Handoff`. Session-mate updates defer behind the in-flight job.

Settlement is **not** part of this adapter — it lives in `Erp.Api/HandoffMode/HandoffJobBackgroundService` and uses `IHandoffClient.CompleteAsync` / `FailAsync` against the same `ErpEndpoint` topic. See the demo's PendingHandoff section in [`../../README.md`](../../README.md#showcase-pendinghandoff-async-erp-imports) for the operator-visible lifecycle.

### 6.3 Deferred-message replay

- **Trigger.** Service Bus delivery on `ErpEndpoint/deferredprocessor` (non-session).
- **Behaviour.** `ErpDeferredProcessorFunction` calls `DeferredMessageDispatcher.ProcessAsync(message, processor, "ErpEndpoint")` and settles the trigger as it says. The dispatcher takes the session id from the message (or, failing that, from its `SessionId` application property) and replays that session's parked messages. If the session blocks again meanwhile, the rest stay parked until the next unblock. When another receiver holds the session, NimBus schedules a new trigger 10 seconds later, up to 30 times; after that the trigger is dead-lettered with the reason `DeferredSessionBusy`.
- **Direction.** Internal to NimBus; no business outcome.

```mermaid
sequenceDiagram
    autonumber
    participant SB as Service Bus (deferredprocessor sub)
    participant Fn as ErpDeferredProcessorFunction
    participant Disp as DeferredMessageDispatcher

    SB-->>Fn: Deliver (trigger message carries SessionId)
    Fn->>Disp: ProcessAsync(message, processor, "ErpEndpoint")
    alt SessionId missing
        Fn->>SB: DeadLetter ("No SessionId")
    else replay finished, or stopped because the session blocked again
        Fn->>SB: Complete
    else session held by another receiver, retries left
        Disp->>SB: Schedule a new trigger in 10 s
        Fn->>SB: Complete
    else session still held after 30 retries
        Fn->>SB: DeadLetter ("DeferredSessionBusy")
    end
```

### 6.4 Order process commands

- **Trigger.** The order process manager (`samples/CrmErpDemo/OrderProcess`, endpoint `OrderProcessEndpoint`) sends one command per step of a sales order: `ReserveOrderStock`, then `IssueOrderInvoice`, and `ReleaseOrderStock` when the invoice was refused.
- **Handling.** Each handler runs the ErrorMode check and makes one call to `Erp.Api`, passing the message's correlation id. `Erp.Api` changes the sales order and stages its answer in the outbox in one transaction; the adapter publishes nothing.
- **Business outcomes.** Too little stock (`ErpStockRejected`) and a refused invoice (`ErpInvoiceRefused`: no active customer, or the customer on credit hold) are answers. The command completes; the process manager decides what follows.
- **Idempotency.** Each route answers a repeated command from the sales order's stored state and publishes nothing, so a redelivery or an operator's resubmit is safe.
- **Ordering.** Session key `OrderId`: the commands of one order are handled in order, and a failed command holds only that order.
- **Failure.** A failed call is recorded as Failed and waits for an operator, as for every other message; the order continues after the resubmit.

*Source: `Handlers/ReserveOrderStockHandler.cs`, `Handlers/IssueOrderInvoiceHandler.cs`, `Handlers/ReleaseOrderStockHandler.cs`, `Clients/ErpApiClient.cs`, `Erp.Api/Endpoints/SalesOrderEndpoints.cs`.*

### 6.5 Credit check and credit hold

- **Credit check (request/reply).** `Crm.Api` publishes `ErpCreditCheckRequested` and waits for the answer. `ErpCreditCheckRequestedHandler` reads the customer with `GET /api/customers/by-crm/{AccountId}` and returns an `ErpCreditCheckResult`: `Active` (approved), `OnHold`, `Deleted` or `NotFound`. The reply goes back on the `CrmEndpoint-reply` subscription. The handler changes nothing.
- **Credit hold (command).** `PlaceCustomerOnCreditHoldHandler` calls `PUT /api/customers/credit-hold/by-crm/{AccountId}`. ERP publishes no event back; the next credit check answers `OnHold`, unless the customer is deleted. When ERP has no customer for the account yet, the command completes with a warning in the log.
- **Ordering.** Session key `AccountId` for both, so they wait behind earlier traffic for the same account. A credit check for an account whose session is blocked times out at the caller.
- **Failure.** A failed command is Failed like any other message. A failed credit check also tries to send an error reply; without one, the caller waits for its timeout.

*Source: `Handlers/ErpCreditCheckRequestedHandler.cs`, `Handlers/PlaceCustomerOnCreditHoldHandler.cs`, `Clients/ErpApiClient.cs`.*

### 6.6 Adapter MCP server

- **Trigger.** An MCP client calls `/api/mcp` (`Functions/AdapterMcpFunction.cs`).
- **Behaviour.** A read-only server built on `NimBus.Adapter.Mcp`. It shows an ERP customer by CRM account id and a sales order by order id, the field mapping of each message type, the outcome of the last call to `erp-api` this instance logged for that record, and whether ERP is reachable.
- **Access.** Only with `AdapterMcp:TenantId` and `AdapterMcp:Audience` configured; otherwise 404. The caller needs an Entra token with the configured read role (`Adapter.Read` by default).

*Source: `AdapterMcp/ErpAdapterMcp.cs`, `AdapterMcp/ErpAdapterSystem.cs`. See [`docs/adapter-mcp.md`](../../../../docs/adapter-mcp.md).*

---

## 7. Non-functional requirements (adapter-level)  <!-- [HUMAN] -->

| Dimension | Target | Source / evidence |
|---|---|---|
| Availability | {TBD — demo} | n/a |
| Throughput — steady state | {TBD} | Bounded by `host.json` `maxConcurrentSessions=32` per replica, about 32 / (handler time + 5 s idle) ≈ 6 single-message sessions a second, and by `erp-api` upstream capacity |
| Throughput — burst | {TBD} | n/a |
| Latency — sync handler (event → ERP row written) | {TBD} | Single HTTP roundtrip to `erp-api` |
| Latency — handoff handler (event → MarkPendingHandoff) | {TBD; expected < 200 ms} | Two HTTP roundtrips (`/api/admin/handoff-mode` + `/api/internal/handoff-jobs`) |
| Latency — handoff settlement | Operator-controlled via `erp-web/Admin` slider (demo) | `HandoffJobBackgroundService` poll interval is ~1 s |
| Retry budget | None, except three retries for `ErpPricingThrottledException`; the HTTP clients retry within one delivery (§4.6) | §4.3 |
| Cold-start | {TBD; Functions cold-start typically < 10 s locally} | Aspire dashboard |

> **Known bottlenecks.** Upstream `erp-api` capacity (each handler is one HTTP roundtrip); for handoff, the `HandoffJobBackgroundService` 1-second poll cadence bounds settlement latency.

> TODO(human): Appendix B-1 collects every `{TBD}` here.

---

## 8. Architectural risks

Design-level risks that affect how the adapter behaves under load, drift, or operational stress.

- **No retry rule for `erp-api` failures.** Apart from the two 404s in §4.4, handlers throw on a non-2xx from `erp-api` (`EnsureSuccessOrThrowAsync`), and no rule or `IFailureDispositionClassifier` tells a passing outage from a permanent refusal. Both end as Failed on the first attempt and block their session until an operator acts. See §4.3 / §4.4.
- **Demo-mode HTTP probes on every message.** `ServiceModeMiddleware` reads its switch for every message that passes validation. `ProcessingDelayMiddleware`, `ErrorModeGuard` and `CrmAccountCreatedHandler` (handoff mode) read theirs when a message reaches them. Each adds an HTTP roundtrip to `erp-api`. Acceptable for the demo (Aspire-local, sub-millisecond), would warrant caching or a flag service for any non-demo deployment.
- **Auth model is demo-only.** Calls to `erp-api` are anonymous locally and carry one shared service key in Azure. Acceptable for the demo, blocker for any other deployment.
- **Handoff registration is not transactional with `MarkPendingHandoff`.** If `HandoffJobRegistration.RegisterAsync` succeeds but the handler then crashes before NimBus blocks the session, the job is registered again on redelivery. `Erp.Api` keeps one job per `EventId` in memory, so the second registration replaces the first; a restart of `erp-api` loses the jobs it holds, and their messages stay pending until an operator settles them.

**Resolved findings** (carried in earlier drafts of this TDD):

- ~~The adapter publishes `Erp*` events.~~ Resolved by the outbox refactor (commit `5574683`): `Erp.Api` publishes ERP's events via its outbox.

---

## 9. Logging and monitoring

### 9.1 Logging

- **Framework.** `Microsoft.Extensions.Logging` (ADR-006) + OpenTelemetry via `NimBus.ServiceDefaults` + `UseFunctionsWorkerDefaults()`.
- **Enrichment.** `MessageId`, `SessionId`, `EventType`, `HandlerName`, `CorrelationId` (via `LoggingMiddleware`).
- **Levels.** Information for successful handles; Warning for ErrorMode / ServiceMode rejection; Error for thrown exceptions; Debug not currently used.
- **Sinks.** Aspire OTLP → Aspire dashboard locally; App Insights when wired in deployed environments.

### 9.2 Metrics  <!-- [MIXED] -->

| Metric | Source | Alert threshold |
|---|---|---|
| Handler duration p95 | App Insights / OTel histogram `nimbus.message.process.duration` (via `NimBusConsumerInstrumentation` in `ServiceBusAdapter`) | {TBD} |
| Service Bus dead-letter count | Azure Monitor on `ErpEndpoint` | > 0 |
| Resolver unresolved count | `nimbus-ops` Resolver dashboard | {TBD} |
| Functions invocation failure rate | App Insights / Functions host telemetry | {TBD} |
| Pending+Handoff age | `nimbus-ops` Resolver — count of `Pending+Handoff` rows older than `ExpectedBy` | > 0 sustained > N min |

### 9.3 Dashboards

- **Aspire dashboard** — available locally during `dotnet run --project samples/CrmErpDemo/CrmErpDemo.AppHost`.
- **`nimbus-ops`** — operator UI from the demo's AppHost; routes to the same Resolver / WebApp the main NimBus repo ships.

> TODO(human): if the adapter ever leaves the demo, replace dashboards with concrete App Insights workbook URLs.

---

## 10. Test basis  <!-- [MIXED] -->

| Level | Framework | Scope | Location |
|---|---|---|---|
| Unit | MSTest | The planted defect, the failure reasons, the retry rule, the MCP server | `tests/CrmErpDemo.AppHost.Tests` (`ErpAdapterDefectTests`, `ErpFailureReasonsTests`, `ErpRetryRuleTests`, `ErpAdapterMcpTests`) |
| End-to-end | Playwright suite | The whole demo via Aspire: happy path, failure recovery, handoffs, credit check and hold, retry rule, order process | `samples/CrmErpDemo/e2e/tests/` |
| Contract | implicit | `ErpEndpoint.Produces<>` / `Consumes<>` ↔ `Erp.Api` publish calls and `AddNimBusSubscriber` wiring | n/a |

> **Gap.** No automated test runs the adapter's own handlers on their own; only the Playwright suite covers what they send to `erp-api`. Handler-level tests against `NimBus.Testing` (in-memory transport) would be a low-cost addition.

---

## 11. Document governance

| Concern | Rule |
|---|---|
| **Authoring** | NimBus team (sample is part of the NimBus repo) |
| **Review cadence** | On every change to `Erp.Adapter.Functions`, `CrmErpDemo.Contracts/Endpoints/ErpEndpoint.cs`, or `CrmErpDemo.Contracts/Events/*` |
| **Change approval** | NimBus tech lead |
| **Source of truth** | This document lives next to the code (`samples/CrmErpDemo/Erp.Adapter.Functions/docs/TDD.md`) |
| **AI-assisted updates** | Generated / updated with the `adapter-docs` skill |

---

## 12. Related documents

**Demo context.**

| Document | Relationship |
|---|---|
| [`../../README.md`](../../README.md) | Demo overview, runbook, repo layout |
| [`../../CrmErpDemo.Contracts/Endpoints/ErpEndpoint.cs`](../../CrmErpDemo.Contracts/Endpoints/ErpEndpoint.cs) | Authoritative event contract |
| [`../../CrmErpDemo.Contracts/Events/`](../../CrmErpDemo.Contracts/Events) | Event class definitions |
| [`../../CrmErpDemo.AppHost/Program.cs`](../../CrmErpDemo.AppHost/Program.cs) | Aspire orchestration (resources, references, wait-fors) |
| [`../../Erp.Api/Program.cs`](../../Erp.Api/Program.cs) | Outbox + dispatcher + `HandoffJobBackgroundService` wiring |
| [`../../Erp.Api/HandoffMode/HandoffJobBackgroundService.cs`](../../Erp.Api/HandoffMode/HandoffJobBackgroundService.cs) | Settlement side of the PendingHandoff flow |
| [`../../Crm.Adapter/docs/TDD.md`](../../Crm.Adapter/docs/TDD.md) | Mirror-image TDD for the CRM side |

**Adapter docs.**

| Document | Relationship |
|---|---|
| [`events.md`](./events.md) | Event schemas and full field-mapping tables referenced by §3 and §5.4 |

**NimBus platform docs (referenced, not maintained here).**

| Document | Relationship |
|---|---|
| [`docs/architecture.md`](../../../../docs/architecture.md) | NimBus platform architecture |
| [`docs/azure-functions-hosting.md`](../../../../docs/azure-functions-hosting.md) | Azure Functions hosting model for NimBus subscribers |
| [`docs/sdk-api-reference.md`](../../../../docs/sdk-api-reference.md) | `AddNimBus*` extension methods, `IEventHandler<T>`, `ISubscriberClient` |
| [`docs/pipeline-middleware.md`](../../../../docs/pipeline-middleware.md) | `IMessagePipelineBehavior` pattern |
| [`docs/deferred-messages.md`](../../../../docs/deferred-messages.md) | Deferred-message processor design |
| [`docs/pending-handoff.md`](../../../../docs/pending-handoff.md) | PendingHandoff feature overview |
| [`docs/adr/001-session-based-ordering.md`](../../../../docs/adr/001-session-based-ordering.md) | Session ordering rationale |
| [`docs/adr/005-transactional-outbox-sql-server.md`](../../../../docs/adr/005-transactional-outbox-sql-server.md) | ERP-side outbox rationale |
| [`docs/adr/008-per-endpoint-cosmos-containers.md`](../../../../docs/adr/008-per-endpoint-cosmos-containers.md) | Resolver storage layout |
| [`docs/adr/012-pending-handoff.md`](../../../../docs/adr/012-pending-handoff.md) | PendingHandoff ADR |

---

## Appendix A — Document history

| Version | Date | Change | Author |
|---|---|---|---|
| 0.1 | 2026-05-22 | Initial draft via `adapter-docs` skill (generate-from-code mode) | Claude / Alvin Kaule |
| 0.2 | 2026-12-17 | Added the order process commands and ERP's answers (§1.3, §1.5, §3, §6.4) | Claude / Alvin Kaule |
| 0.3 | 2026-12-23 | Brought in line with the code: credit check and credit hold, MCP server, notifications, processing delay, sign-in in Azure, what happens to a failed message, deferred-replay retries, tests | Claude / Alvin Kaule |

---

## Appendix B — Open questions for business / operations  <!-- [HUMAN] -->

| # | Section | Question | Owner |
|---|---|---|---|
| B-1 | §1.5, §5.3, §7 | Criticality + operational owner; adapter-level NFR targets (availability, throughput, latency, downtime impact). The demo answers are "n/a"; if the adapter is ever lifted out of the demo, fill these in. | NimBus tech lead |
| B-2 | §3.3 | Expected daily volume of inbound CRM mutations and confirmation that the per-message demo-mode HTTP probes are acceptable. | NimBus tech lead |
| B-3 | §8 (finding 1) | Decision: add retry rules + an `IFailureDispositionClassifier` to differentiate 4xx from 5xx? | NimBus tech lead |
| B-4 | §8 (finding 4) | Should `Erp.Api`'s handoff jobs survive a restart? | NimBus tech lead |
| B-5 | §9.3 | Dashboard URLs once the adapter leaves the local Aspire context. | Operations |
