# CRM + ERP Integration Demo

A two-system NimBus demo showing how a CRM and an ERP exchange domain events over Azure Service Bus, each with its own web UI, REST API, database, and adapter — and each adapter using a **different hosting model** (Container/BackgroundService vs. Azure Functions).

## Architecture

```mermaid
graph TB
    user(["<b>End user</b><br/>[Person]"])

    subgraph crmSide["CRM (system A)"]
        crmWeb["<b>crm-web</b><br/>[Container: Vite SPA]"]
        crmApi["<b>crm-api</b><br/>[Container: ASP.NET Core]<br/><i>publishes directly</i>"]
        crmDb[("<b>crm DB</b><br/>[Container: SQL Server]<br/><i>entities</i>")]
        crmAdapter["<b>crm-adapter</b><br/>[Container: .NET Worker]<br/><i>NimBus subscriber,<br/>DeferredProcessor</i>"]
    end

    subgraph erpSide["ERP (system B)"]
        erpWeb["<b>erp-web</b><br/>[Container: Vite SPA]"]
        erpApi["<b>erp-api</b><br/>[Container: ASP.NET Core]<br/><i>publishes via outbox<br/>+ hosts dispatcher</i>"]
        erpDb[("<b>erp DB</b><br/>[Container: SQL Server]<br/><i>entities + nimbus.OutboxMessages</i>")]
        erpAdapter["<b>erp-adapter</b><br/>[Container: Azure Functions isolated]<br/><i>[ServiceBusTrigger] handlers,<br/>deferred-processor function</i>"]
    end

    subgraph orderSide["Order process"]
        orderProcess["<b>order-process</b><br/>[Container: .NET Worker]<br/><i>process manager:<br/>one workflow per order,<br/>publishes via outbox</i>"]
        ordersDb[("<b>orders DB</b><br/>[Container: SQL Server]<br/><i>workflow state + nimbus.OutboxMessages</i>")]
    end

    sb["<b>Azure Service Bus</b><br/>[Software system]<br/><i>topics: crmendpoint, erpendpoint,<br/>orderprocessendpoint</i>"]
    ops["<b>nimbus-ops + Resolver</b><br/>[Software system]<br/><i>operator UI, resubmit / skip,<br/>full audit trail in SQL or Cosmos</i>"]
    dbgate["<b>dbgate</b><br/>[Container: web SQL UI]<br/><i>browses crm + erp DBs</i>"]

    user -->|HTTPS| crmWeb
    user -->|HTTPS| erpWeb
    crmWeb -->|REST| crmApi
    erpWeb -->|REST| erpApi
    crmApi -->|EF Core| crmDb
    erpApi -->|EF Core<br/>same SQL tx| erpDb
    erpApi -.->|hosts dispatcher,<br/>polls outbox 1s| erpDb
    crmApi -->|direct publish| sb
    crmAdapter -->|subscribe<br/>session-aware| sb
    erpAdapter <-->|ServiceBusTrigger<br/>session-aware| sb
    erpApi -->|publish via dispatcher| sb
    orderProcess <-->|subscribe session-aware,<br/>publish via dispatcher| sb
    orderProcess -->|EF Core<br/>same SQL tx| ordersDb
    crmAdapter -->|HTTP upsert /<br/>link-erp| crmApi
    erpAdapter -->|HTTP upsert /<br/>by-crm| erpApi
    sb -->|all events teed to Resolver| ops
    crmDb -.->|browse| dbgate
    erpDb -.->|browse| dbgate

    classDef person    fill:#08427b,stroke:#0b3d91,color:#ffffff
    classDef container fill:#1168bd,stroke:#0b3d91,color:#ffffff
    classDef store     fill:#1168bd,stroke:#0b3d91,color:#ffffff
    classDef external  fill:#8a8a8a,stroke:#545454,color:#ffffff
    classDef boundary  fill:none,stroke:#1168bd,stroke-dasharray:4 4,color:#1168bd

    class user person
    class crmWeb,crmApi,crmAdapter,erpWeb,erpApi,erpAdapter,orderProcess,dbgate container
    class crmDb,erpDb,ordersDb store
    class sb,ops external
    class crmSide,erpSide,orderSide boundary
```

## What this demo showcases

- **Direct publishing from CRM** — `Crm.Api` publishes CRM-originated events directly to Service Bus, keeping the CRM adapter focused on inbound ERP events.
- **Transactional outbox on ERP** — `Erp.Api` stages ERP-originated events in its SQL outbox and hosts the dispatcher, so the ERP side is the single sample that demonstrates the outbox pattern.
- **Domain event mapping** — the adapter maps DB entities to clean contract events (`CrmAccountCreated`, `ErpCustomerCreated`, ...) — published applications don't see DB schemas.
- **Origin-prefixed event names** — every event has exactly one producer (`CrmAccountCreated` is only published by CRM, `ErpCustomerCreated` only by ERP). The single-producer convention matches the platform's main catalog and structurally prevents cross-topic forwarding loops.
- **Receiving adapter calls the target REST API** — typed `HttpClient` per system; handlers are idempotent (upsert keyed on the originator's id).
- **Two hosting models, identical handlers** — same `IEventHandler<T>` works in a worker container (CRM) and in Azure Functions (ERP). Demonstrates that hosting is a deployment concern, not a code concern.
- **Session-based ordering** — `[SessionKey(nameof(AccountId))]` keeps the round-trip `CrmAccountCreated → ErpCustomerCreated → link-erp` ordered for each account.
- **[A retry rule on ERP](#a-failure-nimbus-retries-by-itself-retry-rule-showcase)** — `Erp.Adapter.Functions` retries one kind of failure, a rate-limited call, three times before the message is recorded as Failed; every other failure waits for an operator on its first attempt.
- **Operator surface** — reuses the existing `NimBus.WebApp` + Resolver from the main repo for full audit trail and resubmit/skip.
- **[Simulated traffic](#showcase-simulated-traffic-usage-patterns)** — crm-api and erp-api each play simulated users following a usage pattern (business day, bursts or batch import), set independently from each web app, with no browser needed.
- **Inbox deduplication on CRM** — `Crm.Adapter` opts into platform-level dedup (`UseInbox`, SQL store in the crm DB); redelivery of the same broker `MessageId` is skipped as `DuplicateDetected`, contrasting with ERP's application-level idempotent upserts. Operator resubmit uses a new message identity.
- **[Azure Table Storage inbox on DataPlatform](#showcase-azure-table-storage-inbox-dataplatformendpoint)** — the Functions adapter keeps receipts in its host storage account. The duplicate-delivery scenario checks handler logs, Resolver history and both table rows.
- **Request/reply (synchronous credit check)** — CRM asks ERP for a customer's credit standing via `PublisherClient.Request` and gets a typed answer back over the `CrmEndpoint-reply` session subscription.
- **Routing keys (regional hubs)** — CRM account events carry their country as a routing key, and three hub endpoints served by one adapter each receive only their own countries; an account in a country no hub claims is dead-lettered on the unmatched consumer with a reason naming the key. See [Showcase: Routing keys](#showcase-routing-keys-regional-hubs).
- **Commands (imperative, exactly one consumer)** — `PlaceCustomerOnCreditHold : Command` is fire-and-forget with a single declared consumer (`ErpEndpoint`); platform validation fails provisioning if anyone adds a second consumer (ADR-014).
- **[Order process](#showcase-order-process-a-process-manager)** — an order placed in CRM is driven by a process manager with its own endpoint and database: it sends ERP one command per step (reserve stock, issue invoice), reacts to each answer, releases the stock again when the invoice is refused, and tells CRM how the order stands. Every message of an order is on one `OrderId` session.

## Domains in v1

| Direction       | Event                  | Receiving action                        |
|-----------------|------------------------|-----------------------------------------|
| CRM → ERP       | `CrmAccountCreated`    | `PUT /api/customers/by-crm/{id}`        |
| CRM → ERP       | `CrmAccountUpdated`    | `PUT /api/customers/by-crm/{id}`        |
| ERP → CRM (ack) | `ErpCustomerCreated`   | `POST /api/accounts/{id}/link-erp` (Origin=Crm) or `PUT /api/accounts/external/{erpId}` (Origin=Erp) |
| CRM → ERP       | `CrmContactCreated`    | `PUT /api/contacts/upsert/{id}`         |
| CRM → ERP       | `CrmContactUpdated`    | `PUT /api/contacts/upsert/{id}`         |
| ERP → CRM       | `ErpContactCreated`    | `PUT /api/contacts/upsert/{id}`         |
| ERP → CRM       | `ErpContactUpdated`    | `PUT /api/contacts/upsert/{id}`         |
| CRM → order process | `CrmOrderPlaced`   | Starts the order's workflow             |
| Order process → ERP | `ReserveOrderStock` (command) | `PUT /api/sales-orders/{orderId}/reservation` |
| Order process → ERP | `IssueOrderInvoice` (command) | `PUT /api/sales-orders/{orderId}/invoice` |
| Order process → ERP | `ReleaseOrderStock` (command) | `PUT /api/sales-orders/{orderId}/release` |
| ERP → order process | `ErpStockReserved`, `ErpStockRejected`, `ErpInvoiceIssued`, `ErpInvoiceRefused`, `ErpStockReleased` | Moves the workflow to its next step |
| Order process → CRM | `OrderStatusChanged` | `PUT /api/orders/{id}/status`           |

The account and contact rows are the entity sync; the order rows are the
[order process](#showcase-order-process-a-process-manager).

## Message flows

### Service Bus topology — how events cross between topics

The provisioner (`CrmErpDemo.Provisioner`) creates one topic per endpoint and one **forwarding subscription** per cross-system consumer. Each forwarding rule is filtered on `user.EventTypeId = '<type>' AND user.MessageType = 'EventRequest' AND user.From IS NULL` so the rule fires only on **original publishes**: `MessageType = 'EventRequest'` keeps the endpoint's own responses, retries and resubmissions off the forwarder, and `From IS NULL` keeps already-forwarded copies off it — this is what prevents loops.

The diagram below shows the two topics of the account and contact sync. The order process adds a
third topic, `orderprocessendpoint`, and four forwarders that work the same way:
`CrmOrderPlaced` from `crmendpoint` and ERP's five stock and invoice events from `erpendpoint`
are forwarded to it, and it forwards its three commands to `erpendpoint` and
`OrderStatusChanged` to `crmendpoint`.

For the whole topology on one page, see the [interactive topology page](https://context-and-oss.github.io/NimBus/crmerp-topology.html): every endpoint, forward subscription, session receiver and target, plus the Resolver and deferred-recovery subscriptions, with each box's filters, event types and receiver settings one click away.

```mermaid
graph LR
    crmTopic["<b>crmendpoint</b><br/>[Topic]"]
    erpTopic["<b>erpendpoint</b><br/>[Topic]"]

    subgraph crmSubs["crmendpoint subscriptions"]
        s1["<b>CrmEndpoint</b><br/>(session)<br/><i>filter: user.To = 'CrmEndpoint'</i>"]
        s2["<b>ErpEndpoint</b><br/>(forward)<br/><i>filter: EventTypeId IN<br/>(CrmAccount*, CrmContact*)<br/>AND MessageType = 'EventRequest'<br/>AND From IS NULL</i>"]
        s3["<b>Resolver</b>"]
        s4["<b>Deferred / DeferredProcessor</b>"]
    end

    subgraph erpSubs["erpendpoint subscriptions"]
        t1["<b>ErpEndpoint</b><br/>(session)<br/><i>filter: user.To = 'ErpEndpoint'</i>"]
        t2["<b>CrmEndpoint</b><br/>(forward)<br/><i>filter: EventTypeId IN<br/>(ErpCustomerCreated, ErpContact*)<br/>AND MessageType = 'EventRequest'<br/>AND From IS NULL</i>"]
        t3["<b>Resolver</b>"]
        t4["<b>Deferred / DeferredProcessor</b>"]
    end

    crmTopic --> s1
    crmTopic --> s2
    crmTopic --> s3
    crmTopic --> s4
    erpTopic --> t1
    erpTopic --> t2
    erpTopic --> t3
    erpTopic --> t4

    s2 -.->|forward<br/>SET To=ErpEndpoint| erpTopic
    t2 -.->|forward<br/>SET To=CrmEndpoint| crmTopic

    crmAdapter(["crm-adapter<br/>session receiver"])
    erpAdapter(["erp-adapter Function<br/>session receiver"])

    s1 --> crmAdapter
    t1 --> erpAdapter

    classDef topic    fill:#1168bd,stroke:#0b3d91,color:#ffffff
    classDef sub      fill:#cfe2ff,stroke:#0b3d91,color:#0b3d91
    classDef boundary fill:none,stroke:#1168bd,stroke-dasharray:4 4,color:#1168bd
    classDef consumer fill:#08427b,stroke:#0b3d91,color:#ffffff

    class crmTopic,erpTopic topic
    class s1,s2,s3,s4,t1,t2,t3,t4 sub
    class crmSubs,erpSubs boundary
    class crmAdapter,erpAdapter consumer
```

### Flow 1 — CRM → ERP → CRM round-trip (account creation)

The headline scenario. Demonstrates direct CRM publishing, ERP-side transactional outbox, cross-topic forwarding, the `Origin` discriminator on `ErpCustomerCreated`, and the back-fill of the ERP customer id onto the CRM account row.

```mermaid
sequenceDiagram
    autonumber
    actor User as CRM user
    participant Web as crm-web
    participant CrmApi as crm-api
    participant CrmDb as crm DB
    participant CrmAd as crm-adapter
    participant SB as Service Bus
    participant ErpAd as erp-adapter
    participant ErpApi as erp-api
    participant ErpDb as erp DB

    User->>Web: Create "Acme GmbH"
    Web->>CrmApi: POST /api/accounts
    CrmApi->>CrmDb: INSERT Accounts (Origin = "Crm")
    CrmApi->>SB: Send CrmAccountCreated<br/>topic = crmendpoint, session = AccountId
    CrmApi-->>Web: 201 Created

    Note over SB: ErpEndpoint forward sub matches<br/>(EventTypeId='CrmAccountCreated' AND MessageType='EventRequest'<br/>AND From IS NULL)<br/>action: SET To='ErpEndpoint' → forward to erpendpoint

    SB-->>ErpAd: deliver CrmAccountCreated
    ErpAd->>ErpApi: PUT /api/customers/by-crm/{AccountId}
    ErpApi->>ErpDb: INSERT Customers (Origin = "Crm", CrmAccountId set)
    ErpApi->>ErpDb: INSERT outbox (ErpCustomerCreated, Origin = Crm)
    ErpApi-->>ErpAd: 200 OK

    Note over ErpApi: erp-api hosts the dispatcher
    ErpApi->>SB: Send ErpCustomerCreated (Origin = Crm)<br/>topic = erpendpoint, session = AccountId

    Note over SB: CrmEndpoint forward sub on erpendpoint matches<br/>action: SET To='CrmEndpoint' → forward to crmendpoint

    SB-->>CrmAd: deliver ErpCustomerCreated (Origin = Crm)
    CrmAd->>CrmAd: ErpCustomerCreatedHandler<br/>branch: Origin == Crm → link
    CrmAd->>CrmApi: POST /api/accounts/{AccountId}/link-erp
    CrmApi->>CrmDb: UPDATE Accounts SET ErpCustomerId, ErpCustomerNumber
    CrmApi-->>CrmAd: 200 OK

    Note over Web,CrmApi: next list refresh shows<br/>Origin = "Crm" + "✓ C-..." in ERP sync column
```

### Flow 2 — ERP-originated customer (one-way)

User creates a customer directly in `erp-web`. ERP publishes once; CRM receives it and upserts a fresh account. No round-trip ack is needed because there's no pre-existing CRM record to link.

```mermaid
sequenceDiagram
    autonumber
    actor User as ERP user
    participant Web as erp-web
    participant ErpApi as erp-api
    participant ErpDb as erp DB
    participant SB as Service Bus
    participant CrmAd as crm-adapter
    participant CrmApi as crm-api
    participant CrmDb as crm DB

    User->>Web: Create customer
    Web->>ErpApi: POST /api/customers
    ErpApi->>ErpDb: INSERT Customers (Origin = "Erp", CrmAccountId = null)
    ErpApi->>ErpDb: INSERT outbox (ErpCustomerCreated, Origin = Erp)
    ErpApi-->>Web: 201 Created

    ErpApi->>SB: Send ErpCustomerCreated (Origin = Erp)<br/>topic = erpendpoint
    SB-->>CrmAd: deliver via CrmEndpoint forward sub

    CrmAd->>CrmAd: ErpCustomerCreatedHandler<br/>branch: Origin == Erp → upsert
    CrmAd->>CrmApi: PUT /api/accounts/external/{ErpCustomerId}
    CrmApi->>CrmDb: INSERT Accounts (Origin = "Erp", ErpCustomerId set)
    CrmApi-->>CrmAd: 200 OK
```

### Flow 3 — Bidirectional contacts (no loop)

Either system can originate a contact. Origin-prefixed event types (`CrmContactCreated` vs `ErpContactCreated`) make it structurally impossible for an event to round-trip back to its own publisher — each event has exactly one producer.

```mermaid
sequenceDiagram
    autonumber
    actor U1 as CRM user
    actor U2 as ERP user
    participant CrmApi as crm-api
    participant CrmAd as crm-adapter
    participant SB as Service Bus
    participant ErpAd as erp-adapter
    participant ErpApi as erp-api

    rect rgba(70, 130, 200, 0.2)
        Note over U1,ErpApi: CRM-originated contact
        U1->>CrmApi: POST /api/contacts
        CrmApi->>CrmApi: INSERT (Origin="Crm")
        CrmApi->>SB: publish CrmContactCreated to crmendpoint
        Note over SB: ErpEndpoint forward sub<br/>matches CrmContactCreated → erpendpoint
        SB-->>ErpAd: deliver
        ErpAd->>ErpApi: PUT /api/contacts/upsert/{id}
        ErpApi->>ErpApi: INSERT (Origin="Crm", new row)
    end

    rect rgba(70, 200, 130, 0.2)
        Note over U2,CrmApi: ERP-originated contact
        U2->>ErpApi: POST /api/contacts
        ErpApi->>ErpApi: INSERT (Origin="Erp") + outbox (ErpContactCreated)
        ErpApi->>SB: dispatch ErpContactCreated to erpendpoint
        Note over SB: CrmEndpoint forward sub<br/>matches ErpContactCreated → crmendpoint
        SB-->>CrmAd: deliver
        CrmAd->>CrmApi: PUT /api/contacts/upsert/{id}
        CrmApi->>CrmApi: INSERT (Origin="Erp", new row)
    end
```

### Flow 4 — Failure + resubmit (operator path)

When an ordinary downstream handler call fails, NimBus records **Failed** and **blocks the session** so subsequent events for the same entity wait. Automatic NimBus retries require an explicit retry policy, and the ERP adapter has one rule, for [rate-limited calls](#a-failure-nimbus-retries-by-itself-retry-rule-showcase); broker MaxDeliveryCount applies to unsettled redeliveries. The operator resubmits via `nimbus-ops`, which re-publishes the failed message; the deferred-processor subscription then drains any messages parked behind it.

```mermaid
sequenceDiagram
    autonumber
    actor User as CRM user
    actor Op as Operator
    participant CrmApi as crm-api
    participant CrmAd as crm-adapter
    participant SB as Service Bus
    participant ErpAd as erp-adapter
    participant ErpApi as erp-api
    participant Ops as nimbus-ops

    Note over User,CrmAd: account created and published
    CrmApi->>SB: Send CrmAccountCreated
    SB-->>ErpAd: deliver
    ErpAd->>ErpApi: PUT /api/customers/by-crm/{id}
    ErpApi--xErpAd: connection refused (erp-api stopped)

    Note over SB,ErpAd: Resolver records Failed<br/>session AccountId is now blocked
    ErpAd->>SB: complete failed delivery after recording recovery state

    Op->>Ops: see blocked session in nimbus-ops
    Op->>ErpApi: restart erp-api (Aspire dashboard)
    Op->>Ops: click "Resubmit" on the failed message
    Ops->>SB: re-publish to ErpEndpoint
    SB-->>ErpAd: deliver
    ErpAd->>ErpApi: PUT /api/customers/by-crm/{id} (now succeeds)

    Note over SB: deferred processor replays parked messages<br/>session unblocks and normal flow resumes
```

## Suggested v2 domains

Ranked by demo value:

1. **Products (ERP → CRM catalog sync)** — fan-out to multiple subscribers (CRM + Analytics). Today both APIs read the same five products from `CrmErpDemo.Contracts/Demo/ProductCatalog.cs`.
2. **Inventory levels (ERP → CRM)** — high-frequency updates per SKU; demonstrates per-key ordering without head-of-line blocking.
3. **Order deadlines** — cancel an order that ERP does not answer in time. The [order process](#showcase-order-process-a-process-manager) has none.

Quotes, Price Lists, Payments, Purchase Orders are subsets of the above or distract with payment-gateway plumbing.

## Repo layout

```
samples/CrmErpDemo/
  CrmErpDemo.AppHost/        Aspire host (SQL Server + DbGate + Mailpit + everything below)
  CrmErpDemo.Contracts/      Shared events + endpoints + CrmErpPlatformConfiguration
  CrmErpDemo.Provisioner/    Code-first SB topology (one topic per endpoint class)
  Crm.Api/                   ASP.NET Core minimal API + EF Core SQL Server
  Crm.Adapter/               Worker (BackgroundService) subscriber
  Crm.Web/                   React + Vite + TS + Tailwind SPA
  Erp.Api/                   ASP.NET Core minimal API + EF Core; hosts ERP outbox dispatcher
  Erp.Adapter.Functions/     Azure Functions isolated worker
  Erp.Web/                   React + Vite + TS + Tailwind SPA
  RegionalHub/               Worker run once per regional hub endpoint (routing keys)
  OrderProcess/              Worker: the order process manager, with its own database and outbox
  CrmErpDemo.LoadTest/       Load-test tool (docs/load-testing.md)
```

### The two web apps

**crm-web** is laid out like a model-driven sales app: a site map on the left (Accounts,
Contacts, Orders, Partner leads), a command bar above every list and form, and account forms with a
record header, a Contacts tab and the audit log as a timeline. An order's page lists the steps
of its process and marks how far it has come. **erp-web** is laid out like a
role center: a **Home** page with tiles that count customers, credit holds, pending handoffs and
alerts, customer lists with a details box for the selected row, and customer cards with
collapsible sections. **Sales orders** shows what ERP did with each order, and **Items** the
stock on hand, with a **Restock** button to receive goods. Both borrow the layout patterns only; the names and styling are the demo's own.

Every demo switch (simulated traffic, sloppy data entry, CRM API outage, partner leads, service and error mode,
pending handoff, processing delay, data reset) sits in the **Demo controls** pane on the right
of each app. The pane is open by default; the gear button in the app bar closes and reopens it,
and the browser remembers the choice. A mode that is on also shows as a label in the app bar,
so it stays visible with the pane closed.

The six lists (accounts, contacts and orders in crm-web; customers, contacts and sales orders in erp-web) are paged
by the server, 100 rows a page, with **Previous** and **Next** under the list. The keyword
filter and the erp-web views are applied by the server too, so they search every row, not only
the page in view. A list request takes `?page=` (1-based), an optional `?pageSize=` up to 100,
`?q=` and `?deleted=false`, plus `origin`, `accountId`, `customerId` or `creditHold` where they
apply. It answers with that page as a JSON array and the number of matching rows in the
`X-Total-Count` header. A request without `page` still returns the whole list, which the
end-to-end helpers use to search it.

## Prerequisites

- .NET 10 SDK
- Node.js 22+ (for the SPAs)
- Docker (for the Aspire-managed SQL Server container and Azurite)
- [Aspire CLI](https://aspire.dev/get-started/install-cli/) matching the AppHost's Aspire version (`dotnet tool install -g Aspire.Cli --version 17.0.0`)
- Azure Functions Core Tools v4 (`func`, required for `resolver`, `erp-adapter`, and `dataplatform-adapter`)
- Trusted local HTTPS development certificate (`dotnet dev-certs https --trust`)
- The NimBus Service Bus emulator is enabled by default; no Azure account is required. For a real namespace, set `NIMBUS_SB_EMULATOR=false` and supply `ConnectionStrings:servicebus` in this AppHost's user secrets.
- Azure Cosmos DB connection string only when running with `--StorageProvider cosmos` (default is SQL Server, no Cosmos required)

## Storage provider

NimBus's message store (audit trail, resolver state, blocked sessions, metrics) runs against **SQL Server by default**, in a database named `nimbus` on the same Aspire-managed SQL Server container that already hosts `crm` and `erp`. No Azure connection strings are needed with the default emulator.

Cosmos is an alternative — supply `ConnectionStrings:cosmos` as a user secret and pass `--StorageProvider cosmos` to the AppHost. The AppHost reads the flag near the top of `samples/CrmErpDemo/CrmErpDemo.AppHost/Program.cs`; the same value is bridged to the Resolver and `nimbus-ops` WebApp via `NimBus__StorageProvider` so they call the matching `AddSqlServerMessageStore()` / `AddCosmosDbMessageStore()` registration.

The CRM and ERP business databases are always SQL Server regardless of the message-store choice. Only ERP uses the `nimbus.OutboxMessages` outbox table.

## Running locally — SQL Server (default)

```bash
# From the repository root; requires a running container runtime.
# Aspire installs SPA npm dependencies automatically and defaults to the emulator and SQL Server.
aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
```

Alternatively, run `aspire run` from `samples/CrmErpDemo`. The local
`aspire.config.json` selects this demo instead of the repository's default NimBus
AppHost. Its HTTPS dashboard is at `https://localhost:17080`; use the login link
printed by Aspire, which includes the token for the current run.

The Aspire dashboard opens automatically. The NimBus resources (`nimbus-ops`, `resolver`, `provisioner` and
`nimbus-mailpit`) are grouped under **nimbus**: the AppHost wires them with
[`AddNimBus`](../../docs/building-adapters.md#run-a-local-stack-from-packages), handing the stack its own
projects, and connects every endpoint with `WithReference(nimbus)`. Wait for `provisioner` to complete, then everything else turns green. On first start the SQL Server provider's DbUp migrations create the `nimbus` schema (`Messages`, `UnresolvedEvents`, `MessageAudits`, `EndpointSubscriptions`, `EndpointMetadata`, `Heartbeats`, `BlockedMessages`, `InvalidMessages` + metrics views). DbGate is on the dashboard if you want to browse them.

To be explicit about the provider:

```bash
aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj -- --StorageProvider sqlserver
```

## Running locally — Cosmos DB

```bash
# Add the Cosmos secret; Service Bus still uses the emulator by default
dotnet user-secrets --project samples/CrmErpDemo/CrmErpDemo.AppHost set ConnectionStrings:cosmos "AccountEndpoint=https://...;AccountKey=..."

# Run with the cosmos flag
aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj -- --StorageProvider cosmos
```

In Cosmos mode Aspire skips provisioning the `nimbus` SQL database; the Resolver and WebApp call `AddCosmosDbMessageStore()` instead.

## Load testing

`CrmErpDemo.LoadTest` puts the demo under load at a scheduled rate. It reports the highest rate
sustained, latency percentiles, the first queue to grow, and whether anything was lost, duplicated,
reordered or dead-lettered. It drives one of two paths: the round trip (account creations through
crm-api, ERP and back), or the pipeline, where the tool publishes and handles a message of its own
and so measures NimBus without the demo's APIs and databases. Start the AppHost with
`NIMBUS_LOADTEST=true`, which applies a preset of receiver settings, maps the load-test routes and
adds the pipeline path's two endpoints (without it nothing changes), then run a scenario:

```bash
NIMBUS_LOADTEST=true aspire run --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --scenario smoke
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release -- run --path pipeline --scenario ramp
```

Besides `smoke`, `steady`, `ramp` and `burst` there are stress scenarios: `soak`, `hot-session`,
`slow-consumer`, `payload`, `failure-storm` and `data-volume`.

See [docs/load-testing.md](docs/load-testing.md) for the scenarios, the presets, and how to read a
report, and [docs/load-test-results.md](docs/load-test-results.md) for recorded baselines.

## Deploy to Azure

`aspire deploy` publishes the demo to Azure Container Apps in a resource group of its own. The AppHost's publish mode replaces the local-only pieces. Running it locally is unchanged.

| Local (`aspire run`) | Azure (`aspire deploy`) |
|---|---|
| NimBus Service Bus emulator | Azure Service Bus (Standard), local auth disabled; every app connects with its managed identity |
| SQL Server container + DbGate | Azure SQL (`crm`, `erp`, `nimbus`) on the Basic tier, Entra-only; each app's identity gets `db_owner` |
| Vite dev servers for crm-web / erp-web | `crm-api` and `erp-api` serve the built UIs from `wwwroot` |
| Local-dev auth bypass on nimbus-ops | NimBus Identity sign-in with a bootstrap admin |
| Mailpit catches the Resolver's endpoint alert mail | No Mailpit; endpoint alert mail is off |
| crm-web and erp-web are anonymous | crm-web and erp-web require sign-in with the nimbus-ops accounts; the adapters present a generated service key |
| Provisioner runs before the subscribers | Provisioner is a manually started Container Apps job |
| enrichment-agent signs in through the local-dev bypass | enrichment-agent signs in with an agent API key issued in nimbus-ops |
| Logs, traces and metrics in the Aspire dashboard | Every .NET service except partner-portal and the provisioner exports to one Application Insights resource; nimbus-ops reads an event's log entries from it with its managed identity (Reader on the component) |

Only `crm-api`, `erp-api`, `nimbus-ops`, `erp-adapter` and `crm-adapter` (for their [adapter MCP servers](#showcase-adapter-mcp-servers-an-agent-looks-into-erp-and-crm) at `/api/mcp` and `/mcp`, which accept Entra tokens only) are public. Everything else is internal to the Container Apps environment. The Azure deployment has no Aspire dashboard; logs, traces and metrics are in the Application Insights resource in the same resource group.

CRM and ERP use the nimbus-ops user store, so the same email and password work on all three apps. Users are managed in nimbus-ops, and any signed-in user gets in; there are no roles inside CRM and ERP. Each app is on its own `*.azurecontainerapps.io` host and that domain is a public suffix, so the apps can't share a cookie: you sign in to each once. The health probes (`/health`, `/alive`, `/ready`) and the static UI bundles stay public.

> [!WARNING]
> Every signed-in user can use the whole demo, including `DELETE /api/admin/data`. Use fictional data only, and tear the environment down when you are done.

### Prerequisites

- Everything in [Prerequisites](#prerequisites), plus the [Aspire CLI](https://aspire.dev/get-started/install-cli/), Azure CLI (`az login`) and Docker (the images are built locally and pushed to the environment's registry).
- Owner, or Contributor + Role Based Access Control Administrator, on the subscription. The deploy creates role assignments.
- A region with Container Apps and Azure SQL capacity. `swedencentral` is known to work.

### Deploy

Deploy settings and parameters are environment variables on the `aspire deploy` process. The AppHost's user secrets are not read, because deploy runs in the Production environment. `ops-admin-email` and `ops-admin-password` are the nimbus-ops bootstrap admin. It is created on the first start against an empty user store, so changing them later has no effect.

```bash
Azure__SubscriptionId=<subscription-id> Azure__Location=swedencentral Azure__ResourceGroup=rg-crmerp-demo Parameters__ops_admin_email=admin@example.com Parameters__ops_admin_password='<a strong password>' aspire deploy --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
```

The nimbus-ops footer shows the NimBus version the images were built from: the AppHost stamps them with what `git describe --tags` reports for the checkout, such as `4.13.0` on a release tag or `4.13.0-2-gabc1234` two commits after it. The demo's own catalog assembly (`CrmErpDemo.Contracts`, the footer's "Config" version) is built before the AppHost starts and stays at `0.0.0`. To version it too, or to choose the version yourself, add `NIMBUS_BUILD_VERSION=4.13.0` to the command.

To measure NimBus on Azure Service Bus, deploy a separate load-test deployment instead of using this one: [Load testing on Azure](docs/load-testing.md#load-testing-on-azure).

If your account can see more than one tenant, also set `Azure__TenantId`. The first deploy takes about 20 minutes. `flow-webhook-key` (the shared key for the Resolver's realtime Flow updates), `demo-service-key` (the adapters' key for the CRM and ERP APIs) and `alert-webhook-signing-key` (the key each [alert webhook](#endpoint-alert-webhook-alerts-tab--your-receiver) secret is derived from) are generated and kept in the deployment state. Redeploying the same command updates the apps in place.

Then create the Service Bus topology by starting the provisioner job once. Run it again after a deploy that changes the event catalog:

```bash
az containerapp job start -g rg-crmerp-demo -n provisioner
```

```bash
az containerapp job execution list -g rg-crmerp-demo -n provisioner --query "[0].properties.status" -o tsv
```

Until the job has run, the subscribers log "messaging entity could not be found" errors. They keep retrying, and the demo starts working once the job reports `Succeeded`.

List the public URLs with:

```bash
az containerapp list -g rg-crmerp-demo --query "[?properties.configuration.ingress.external].properties.configuration.ingress.fqdn" -o tsv
```

### Turn on the operator MCP endpoint

nimbus-ops serves the operator MCP endpoint at `/mcp` only when the deploy names the Entra MCP app registration ([set-up](../../docs/mcp-server.md)). Add it to the same command:

```bash
Parameters__ops_mcp_tenant_id=<tenant id> Parameters__ops_mcp_client_id=<client id of the MCP registration> aspire deploy …
```

Agents then sign in with Entra, or with an MCP agent API key once an Owner turns keys on under **Settings → MCP access**. The values are kept in the deployment state. Without them, `/mcp` is not mapped and **Settings → MCP access** shows *Not set up*.

### Give the enrichment agent its key

nimbus-ops requires sign-in in Azure, so the enrichment agent needs an agent API key. The key can only be issued once nimbus-ops is running, so the first deploy has none. Until it does, the agent logs 401s and the Agent Zone holds new CRM contacts as Pending.

1. Sign in to nimbus-ops as the bootstrap admin. Open **Settings → Agent keys** and issue a key for agent id `enrichment-agent`. Copy it: it is shown once.
2. Redeploy with the key added to the same command, as `Parameters__enrichment_agent_key='<the key>'`. Pass it on every later deploy too, or the agent loses it. To use Claude for classification, also add `Parameters__anthropic_api_key`; without it the agent uses its deterministic classifier.
3. The held contacts are enriched within a minute. In **Settings → Agent keys** the key now shows when it was last used.

### Smoke test

1. Open the `crm-api` URL from the deploy output. It redirects to the sign-in page. Sign in with the bootstrap admin; crm-web opens and shows your initials and **Sign out** in its app bar. Create an account.
2. Open the `erp-api` URL (erp-web) and sign in the same way. The customer appears, and crm-web shows its ERP customer number. The adapters reached both APIs with the service key.
3. Open the `nimbus-ops` URL and sign in with the bootstrap admin. The account's events are Completed under **Endpoints**, and **Flow** animates new traffic.
4. A PartnerPortal lead arrives in crm-web's contacts about every 45 seconds.
5. A new contact is enriched by the agent. Its hand-off on **AgentZoneEndpoint** is Completed, and the audit names `enrichment-agent`.

### Turn it off and on

Every app runs one always-on replica, so the apps bill compute around the clock even when nobody uses the demo. To stop that without tearing anything down, deactivate the apps' revisions:

```powershell
samples/CrmErpDemo/scripts/demo-power.ps1 off      # every app to 0 replicas
samples/CrmErpDemo/scripts/demo-power.ps1 on       # back on, except enrichment-agent
samples/CrmErpDemo/scripts/demo-power.ps1 status   # active state, replicas and public URLs
```

SQL, Service Bus, the registry and the data stay as they are, so the fixed monthly cost below remains. While the apps are off, their URLs don't answer. `on` leaves enrichment-agent off unless you pass `-IncludeEnrichmentAgent`, because without its [key](#give-the-enrichment-agent-its-key) it only logs 401s. Add `-WhatIf` to preview, or `-ResourceGroup` for a group other than `rg-crmerp-demo`. A redeploy activates every app again.

### Tear down

```bash
aspire destroy --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj
```

`aspire destroy` deletes the whole resource group. While it runs, the environment costs roughly the Service Bus Standard base charge (about $10 a month), a Basic container registry (about $5 a month) and Container Apps consumption for the always-on apps. The three Azure SQL databases are on the fixed-price Basic tier (5 DTU, 2 GB each). That is about $5 a month per database, or $15 for the three, whether or not anyone uses the demo. Prices vary by region; see [Azure SQL Database pricing](https://azure.microsoft.com/pricing/details/azure-sql-database/single/).

The databases don't use the serverless free offer, which is Aspire's default for Azure SQL. The Resolver, the nimbus-ops heartbeat sweep and erp-api's outbox dispatcher, which polls every second, query SQL all the time, so a serverless database never auto-pauses. A deployment on the free offer used up the monthly allowance (100,000 vCore-seconds per database) in about three days. Then Azure paused all three databases until the next month: nimbus-ops sign-in failed, and the CRM and ERP APIs stopped working. If the `nimbus` database gets close to the 2 GB limit, scale it to Standard S0 (250 GB, about $15 a month).

## End-to-end happy path

1. Open **crm-web** from the Aspire dashboard.
2. Create an account "Acme GmbH" (DE).
3. In the Aspire logs you should see, in order:
   - `crm-api` writes the account and publishes `CrmAccountCreated` directly to Service Bus
   - `erp-adapter` Function fires on `ErpEndpoint`
   - `erp-api` receives `PUT /api/customers/by-crm/{id}` and writes the customer + outbox row
   - `erp-api`'s outbox dispatcher publishes `ErpCustomerCreated`
   - `crm-adapter` handler `POST`s `/api/accounts/{id}/link-erp` to populate `ErpCustomerId`
4. Open **erp-web** → the new customer is visible.
5. Refresh **crm-web** → the account row now shows the ERP customer number (`✓ C-...`).
6. Open **nimbus-ops** → the audit trail (Resolver) shows both events on the same `AccountId` session.
7. Open **dbgate** (web SQL UI) → connect "Aspire SQL Server" auto-loads → inspect `erp.[nimbus].[OutboxMessages]` to see ERP outbox rows being written and dispatched.

## Failure path (to demonstrate resubmit)

1. In the Aspire dashboard, **stop `erp-api`**.
2. Create another account in **crm-web**.
3. The `erp-adapter` Function fires and the HTTP call to `erp-api` fails. The adapter's one retry rule covers only a rate-limited call, so NimBus records the message as **Failed** without retrying it and **blocks the session**.
4. **nimbus-ops** shows the blocked session.
5. Restart `erp-api` from the Aspire dashboard.
6. From **nimbus-ops**, resubmit the failed message → flow completes; the link-erp callback updates the account.

For the full classification of error types in an adapter (transient redelivery, retry, immediate dead-letter, validation rejection) and how each path is recorded by the Resolver, see [`docs/error-handling.md`](../../docs/error-handling.md).

## Showcase: Simulated traffic (usage patterns)

crm-api and erp-api can each play simulated users, so the demo has traffic without anyone
clicking: create, edit and delete accounts and contacts on CRM, customers and contacts on ERP.
In the everyday mix a CRM user now and then places an order for one to five units, and an ERP
user receives 25 units of the item that is lowest, so stock runs down and is filled up again.
The users call the API's own routes over loopback (`CrmErpDemo.Contracts/Demo/Traffic/`), so every
action publishes its event exactly as one made in the web app does: CRM directly, ERP through the
outbox. Each simulated call is also a request in the Aspire dashboard or, in Azure, in Application
Insights. The traffic runs in the API, not the browser, so it keeps going when the browser closes;
it is held in memory, so an API restart stops it.

The **Simulated traffic** section of each app's **Demo controls** pane starts and stops it and
picks the pattern. The two apps are set independently, so CRM can run a business day while ERP
runs nightly imports.

| Pattern | Shape | Settings |
|---|---|---|
| **Business day** | A working day compressed into a short cycle: quiet night (5% of the peak), morning ramp, peak by 10:00, lunch dip to 50%, afternoon at 90%, evening ramp down | Peak rate, how long one day lasts (2–60 min) |
| **Bursts** | A background rate, then the peak rate for a while at the start of every cycle | Peak rate, burst every 1–15 min, burst length, rate between bursts (0–50% of the peak) |
| **Batch import** | A batch of creates at the peak rate at the start of every cycle, then nothing | Peak rate, records per import, import every 1–30 min |

The panel draws the pattern over one cycle with a marker at now, and shows the current phase
(such as `10:24 Morning peak` or `Importing 23/50`), the rate, and how many actions the
simulated users did or had rejected. The peak rate goes from 10 to 300 actions a minute; every
action is a real round-trip and SQL write, so the Azure demo's Basic databases set the ceiling.
crm-web keeps **Sloppy data entry** (see [Failures that come from the data](#failures-that-come-from-the-data)).
`GET` and `PUT /api/admin/traffic` on each API do the same as the panel.

### Manual smoke flow

1. In **crm-web**, set *Business day*, peak 120/min, one day lasts 2 min, and **Start traffic**.
2. In **erp-web**, set *Batch import*, 20 records, every 2 min, and **Start traffic**.
3. Watch the phases change in both panels: CRM runs through its day every two minutes, and ERP
   imports 20 customers and contacts, then waits.
4. Open **nimbus-ops** → Monitor or Flow: `CrmAccount*`/`CrmContact*` traffic rises and falls with
   the day, and `ErpCustomerCreated`/`ErpContactCreated` arrive in batches.
5. Close both browsers and open them again: the traffic is still running.

## Showcase: PendingHandoff (async ERP imports)

NimBus's PendingHandoff feature ([ADR-012](../../docs/adr/012-pending-handoff.md)) lets a subscriber handler signal "work is in flight on an external system" via `ctx.MarkPendingHandoff(reason, externalJobId, expectedBy)` and return normally — the inbound message is settled, the session blocks for siblings, the audit row reads `Pending` + `PendingSubStatus = "Handoff"`, and settlement happens later via `IHandoffClient.CompleteAsync` / `FailAsync` without re-invoking the user handler. This demo wires the feature onto the ERP adapter's `CrmAccountCreated` handler so the lifecycle (Pending badge, deferred siblings, completion replay, failure + operator Skip) is visible end-to-end in the AppHost.

The control surface is the **Pending handoff** section of erp-web's **Demo controls** pane: a switch plus duration and failure-rate sliders, and the in-flight jobs counting down. `Erp.Api/HandoffMode/HandoffJobBackgroundService` simulates the external import, draining expired jobs once a second and rolling against the configured failure rate; on success it applies the upsert and calls `IHandoffClient.CompleteAsync`, on failure it calls `IHandoffClient.FailAsync` with one of a small set of canned `DMF rejected: ...` errors.

### Manual smoke flow

1. AppHost up → open **erp-web** → Demo controls → flip **Pending-handoff mode** ON, set ~30 s, 0% failure.
2. Open **crm-web** → create account "Acme".
3. Open **nimbus-ops** (the operator UI) → navigate to `ErpEndpoint` → see the `CrmAccountCreated` row marked **Pending** with the **Awaiting external** badge. Click it → the detail page shows `HandoffReason`, `ExternalJobId`, `ExpectedBy`.
4. Back in **crm-web** → update "Acme" twice in quick succession.
5. **nimbus-ops** → both updates show **Deferred** (queued behind the in-flight create on the same session).
6. Wait. After ~30 s the create row flips to **Completed**, the deferred updates replay in FIFO order (also Completed), and the ERP customer in **erp-web** reflects the latest update.
7. In erp-web's Demo controls, set the failure rate to 100%. Create another account.
8. **nimbus-ops** → after ~30 s the row is **Failed** with `ErrorContent.ErrorText` matching one of the canned `DMF rejected: ...` strings verbatim. Click **Skip** → audit row flips to **Skipped**, session unblocks.

### Automated coverage

The lifecycle is exercised end-to-end by the Playwright suite in [`e2e/`](e2e/):

- [`e2e/tests/04-pending-handoff-success.spec.ts`](e2e/tests/04-pending-handoff-success.spec.ts) — create handoff + 2 sibling updates → create reaches `Pending+Handoff`, updates Defer, all complete on settlement.
- [`e2e/tests/05-pending-handoff-failure.spec.ts`](e2e/tests/05-pending-handoff-failure.spec.ts) — handoff fails with a `DMF rejected:` error → operator Skip flips the row to `Skipped`.

## Showcase: Notification alerts (failure → webhook → operator alert)

NimBus's [notifications extension](../../docs/notifications.md) (`NimBus.Extensions.Notifications`)
turns message-lifecycle events into outbound alerts over production channels (Webhook, Teams,
Email) with per-channel severity routing, rate limiting and dedup. This demo wires the **Webhook**
channel onto the ERP adapter so failures are surfaced as live operator alerts — no Teams/SendGrid
account required.

The loop is fully local:

```
erp-web (Error mode / Service mode toggle)
   └─▶ erp-adapter handler fails  →  NimBus lifecycle: Failed / DeadLettered / SessionBlocked
        └─▶ WebhookChannel POSTs a JSON alert  →  erp-api  /api/webhooks/notifications
             └─▶ AlertsState (last 50, in-memory)
                  └─▶ erp-web Home / Alerts "Notification alerts" part polls /api/admin/alerts every 3s
```

- **Emit** — `Erp.Adapter.Functions/Program.cs` registers `AddNimBusNotifications(...)` with a single
  `AddWebhook` channel (`MinSeverity = Warning`, so `Error` + `Critical` pass and `Information`
  noise is skipped) and a JSON `Template`. The webhook URL reuses the same `erp-api` base address
  the adapter already calls.
- **Receive** — `Erp.Api/Endpoints/AlertsEndpoints.cs` exposes `POST /api/webhooks/notifications`
  (the sink), `GET /api/admin/alerts`, and `DELETE /api/admin/alerts`, backed by the in-memory
  `Erp.Api/AlertsState.cs` (mirrors the other demo state singletons; non-persistent).
- **Display** — `Erp.Web/src/components/admin/alerts-panel.tsx` renders the alerts newest-first
  with a severity dot, on erp-web's **Home** page (latest five, plus a count tile) and its
  **Alerts** page (all of them).

> The receiver is unauthenticated by design — it's a local demo sink, and the `WebhookChannel`
> sends no auth header. Don't copy this receiver verbatim into production.

### Manual smoke flow

1. AppHost up → open **erp-web**.
2. Open **crm-web** → create an account (e.g. "Acme GmbH") to start CRM → ERP traffic.
3. In **erp-web**, flip **Error mode** ON in the Demo controls pane: every inbound ERP handler now throws.
   The dropdown under it picks *which* failure is simulated (see [Failure reasons](#failure-reasons-integration-intelligence-showcase)).
4. Within a few seconds the **Notification alerts** part on erp-web's Home page shows an **Error** alert
   ("Message failed: …"). Handler failures are not retried: the message is recorded as Failed and
   its session blocks, so the next message on that session (for example an edit to the same
   account) raises a **Critical** **session blocked** alert.
   Flipping **Service mode** ON instead rejects inbound messages in middleware, which dead-letters
   them immediately: each produces an **Error** alert and a **Critical** **dead-lettered** alert.
5. Turn the modes OFF to stop new alerts; click **Clear** to empty the list.

### Endpoint alert mail (Alerts tab → Mailpit)

The Resolver also mails the people who subscribe on an endpoint's **Alerts** tab in nimbus-ops
([how it works](../../docs/notifications.md#endpoint-alerts-alerts-tab)). Locally it sends to the
**nimbus-mailpit** container, which catches every message, so any address works.

1. In **nimbus-ops**, open **Endpoints → ErpEndpoint → Alerts** and subscribe an address
   (type *Mail*, frequency *Hourly*).
2. Flip **Error mode** ON in **erp-web** and create an account in **crm-web**.
3. Open **nimbus-mailpit** from the Aspire dashboard: one mail arrives, `[NimBus] ErpEndpoint: … failed`,
   with links back to the event and the endpoint. Further failures within the hour send nothing.

The Azure deployment has no Mailpit and leaves alert mail off.

### Endpoint alert webhook (Alerts tab → your receiver)

The same subscription dialog takes a webhook URL
([how it works](../../docs/notifications.md#webhook-alerts)). A local run switches alert webhooks
on with a development-only signing key and lets the Resolver call an `http` receiver on your
machine.

1. Start something that listens for a POST, for example on `http://localhost:8099/hook`.
2. In **nimbus-ops**, open the endpoint list, choose **Configure alerts…** on ErpEndpoint and
   subscribe that URL (type *Webhook*, frequency *Every 5 minutes*). Copy the signing secret the
   dialog shows; it is shown once.
3. Flip **Error mode** ON in **erp-web** and create an account in **crm-web**. The receiver gets
   one signed POST with the endpoint, event and session ids. Further failures within the five
   minutes send nothing.

The Azure deployment turns alert webhooks on with its generated `alert-webhook-signing-key` and calls only public `https` receivers.

A receiver that authenticates NimBus by its Entra token instead of the signing secret needs two more deploy parameters, both kept in the deployment state once given: `Parameters__alert_webhook_token_url_prefix` (an `https` URL; requests at or below it carry the token) and `Parameters__alert_webhook_token_audience` (the receiver's application ID URI, such as `api://<client id>`). The Resolver and nimbus-ops then send their managed identities' tokens to that receiver, and each identity needs whatever app role the receiver asks for. Alert subscriptions created over MCP must use a URL under that prefix. See [Alert webhook configuration](../../docs/notifications.md).

### Failure reasons (Integration Intelligence showcase)

Error mode throws a *selectable* failure so the NimBus WebApp's
[Integration Intelligence](../../docs/integration-intelligence.md) card has something realistic to
classify. Except for the generic default, each reason's message carries the cues a real failure of that
kind would: status codes, identifiers, the downstream system, and what would have to change. The ERP
adapter also stores the exception's stack trace, which the WebApp shows under **Technical details**. An
agent gets the trace with the failure evidence only when it asks for it (`includeStackTrace`) and a site Owner has turned on
**Settings → Failure intelligence → Agents may see stack traces**, which is off by default.

No written message quotes a field of the message it fails. Whoever classifies a failure, a person
or an agent, compares the error with the payload and stops trusting the evidence when the two
disagree. The failures that depend on the data are therefore real ones: the application defect
below, and the [bad country](#failures-that-come-from-the-data) ERP rejects.

| Dropdown entry | Throws | NimBus outcome | Designed to classify as |
|---|---|---|---|
| Generic handler exception (default) | `HandlerErrorModeException` | Failed | `unknown` — the control case with no usable evidence |
| Downstream timeout (transient) | `TimeoutException` 503 + connection reset | Failed | `transient_dependency` |
| Rate limited (retried automatically) | `ErpPricingThrottledException` 429 with `Retry-After: 5` | Retried three times, then Failed | `transient_dependency` |
| Expired credentials (auth/config) | `UnauthorizedAccessException` 401, expired secret | Failed | `authentication_configuration` |
| Customer closed (business rule) | `InvalidOperationException` rule ERP-CUST-017 | Failed | `business_rule` |
| Missing posting group (application defect) | `KeyNotFoundException` from a real defect in the adapter, for accounts in FI or any country its table lacks; other messages go through | Failed | `application_defect` |
| Mostly transient (realistic mix) | The downstream timeout for about 7 in 10 failing messages, one of the other entries for the rest | Failed | Varies with the failure drawn |
| Random (any failure type) | One of the entries above, picked per failing message | Failed | Varies with the failure drawn |

The **Failure rate** slider under the dropdown sets the share of messages that fail (default 100%).
Each delivery rolls on its own, so at 30% most messages reach ERP, about a third fail, and a
resubmit rolls again. Together with **Random** this gives a mixed failure picture: some sessions
blocked, the rest flowing, and failed messages with different error types to classify.

**Mostly transient** is the mix to pick when something recovers failures unattended, such as an
operations agent working through the NimBus MCP server: with a failure rate below 100% most
failures are ones a resubmit gets past, and the rest still need a person. **Random** spreads evenly
over six reasons, of which a retry helps only two.

### A failure NimBus retries by itself (retry rule showcase)

Every reason but one is recorded as Failed on its first attempt and waits for someone to resubmit
it. **Rate limited (retried automatically)** is the exception: the ERP adapter has a
[retry rule](../../docs/building-adapters.md#retry-and-permanent-failures) for it.

- **Fail** — the reason throws `ErpPricingThrottledException`
  (`CrmErpDemo.Contracts/Demo/ErpPricingThrottledException.cs`): HTTP 429 from the pricing service
  with `Retry-After: 5`. The exception implements `IRetryAfterHint`, which hands that wait to NimBus.
- **Retry** — `Erp.Adapter.Functions/ErpResilience.cs` holds the rule, matched on the exception's
  type: three retries, exponential from 2 seconds. Each wait is the longer of the rule's delay and
  the `Retry-After`, so the retries come 5, 5 and 8 seconds apart. `Program.cs` passes the rule to
  `ConfigureRetryPolicies`.
- **Outcome** — a retry is a scheduled message in the same session, so later events for the same
  account wait behind it in order. Each failed attempt adds an error response to the event's
  history, and the event shows as Failed until a retry gets through.
  If a retry gets through, the event completes and the session drains without anyone touching it.
  If all three fail, the event stays Failed and is recovered like any other: resubmit or skip.

The **Downstream timeout** reason deliberately has no rule. Its failures stay in Failed so there is
something for an operator, or an operations agent, to diagnose as transient and resubmit.

#### Manual smoke flow

1. In **erp-web**, flip **Error mode** ON, pick **Rate limited (retried automatically)** and set
   the **Failure rate** to about 50%.
2. Create a few accounts in **crm-web**.
3. In **nimbus-ops**, open ErpEndpoint. About half the accounts completed on the first attempt.
   Most of the rest complete within twenty seconds: open one and its history shows an error
   response for each failed attempt, five seconds apart, and then the completion. About one in
   sixteen fails all four attempts and stays Failed.
4. Set the failure rate to 100% and create one more account: after three retries it stays Failed.
   Turn error mode OFF and resubmit it.

#### Automated coverage

- [`e2e/tests/21-retry-rule.spec.ts`](e2e/tests/21-retry-rule.spec.ts) — at a 100% failure rate
  the event fails exactly four times (the first attempt and three retries), stays Failed, and
  completes after a resubmit.
- `tests/CrmErpDemo.AppHost.Tests/ErpRetryRuleTests.cs` — the rule matches the rate-limited
  failure and no other error-mode reason.

### Failures that come from the data

Two failures are not simulated. Their error text quotes the value the message carried, so the
evidence and the payload agree.

**A country ERP does not accept.** ERP takes a customer from CRM only with an ISO 3166-1 alpha-2
country (`Erp.Api/Validation/CountryCodes.cs`); CRM does not check. Type `UK` as an account's
country in crm-web, or switch **Sloppy data entry** on under *Simulated traffic* so about one in
five simulated accounts gets it. CRM saves and publishes the account as typed, ERP answers 422, and
the message fails on ErpEndpoint with `CountryCode 'UK' is not an ISO 3166-1 alpha-2 country code`.
Error mode stays off for this. The way out is the one a real integration has: correct the country
on the account in crm-web, which publishes a new `CrmAccountUpdated`, and skip the failed message.
`UK` is in no regional hub, so the [unrouted hub](#showcase-routing-keys-regional-hubs) also
dead-letters the same account, as it does for any country no hub claims.

**A defect in the adapter.** With the **Missing posting group (application defect)** reason
selected, the ERP adapter runs `Erp.Adapter.Functions/Mapping/CustomerPostingGroup.cs` on each
account event. Its country table has no entry for Finland, so an account in `FI` fails with a
`KeyNotFoundException` that names the country, and accounts in the countries it does list go
through. The defect is deliberate and marked as such in the file; nothing calls it while another
reason is selected or error mode is off.

An agent files an adapter defect against the failing endpoint's repository, and names the source system
of the endpoint that sent the message in a data-quality report. The demo records neither. In the NimBus
WebApp, set the repository on **Endpoints → ErpEndpoint → Ownership** and the source system on
**Endpoints → CrmEndpoint → Ownership**. Point the repository at one you own, never at the NimBus
repository, where an agent with issue rights would file demo issues. For an agent that proposes fixes, a
repository that holds only the adapter is recommended: its code under `src` and its tests under `tests`,
building and testing from the repository's root, and restoring cleanly in Release. A fork of the NimBus
repository is not that: the adapter is a small part of it.

The catalog lives in `CrmErpDemo.Contracts/Demo/ErpFailureReasons.cs` and is shared by `Erp.Api`
(stores and validates the selection, `GET/PUT /api/admin/error-mode` with `reason` and
`failureRate` from 0 to 1, `GET /api/admin/error-mode/reasons`), `Erp.Adapter.Functions`
(`ErrorModeGuard` rolls against the rate and throws the matching exception from every handler, or runs the defect) and
the erp-web dropdown, so the three cannot drift.

The AppHost turns on failure classification and the operator MCP endpoint at
`https://localhost:18443/mcp`. NimBus calls no model: an agent connected to `/mcp` reads each
failure's evidence and records its classification (see the
[MCP server guide](../../docs/mcp-server.md)). To run the showcase:

1. Pick a reason, flip error mode ON, and create or edit a CRM account or contact. Use a
   different account per reason: a Failed message blocks its session.
2. Connect an agent, for example `claude mcp add --transport http nimbus https://localhost:18443/mcp`
   (no sign-in under Aspire), and run the `handle-failures` prompt.
3. Open the failed message in the NimBus WebApp: the intelligence card shows the agent's category,
   guidance, fault origin and rationale, and the **Failed** page groups the failures by cause.

Switch reasons and repeat to compare categories and guidance. `PUT /api/admin/error-mode` still
accepts a bare `{ "enabled": true }`, which keeps the current reason and rate, so the e2e suite and
the demo film keep the generic failure on every message.
The [failure agent sample](../FailureAgent/README.md) runs the same prompt unattended.

## Showcase: Circuit breaker (outage → pause → probe → recover)

NimBus's [endpoint circuit breaker](../../docs/circuit-breaker.md) pauses a subscriber's
receivers when retry-eligible failures indicate a distressed downstream dependency — messages
wait untouched on the subscription instead of burning retry budgets into the dead-letter queue.
This demo wires it onto **crm-adapter** (the SDK-hosted worker; Functions hosts cannot pause)
with demo-tuned thresholds so the whole loop runs inside a minute.

The loop is fully local:

```
crm-web ("CRM API outage" toggle)
   └─▶ crm-adapter's HTTP client returns synthetic 503s  →  every CrmEndpoint handler fails
        └─▶ failure rate ≥ 50% over 5+ outcomes  →  circuit OPENS  →  both receivers pause
             └─▶ 20s break  →  HALF-OPEN probes at 1 session  →  2 successes  →  CLOSED
                  └─▶ CircuitStateReporter POSTs each transition  →  crm-api  /api/webhooks/circuit-state
                       └─▶ crm-web Demo controls "Circuit breaker" section polls /api/admin/circuit-state every 3s
```

- **Fail** — `Crm.Api/ErrorModeState.cs` + `/api/admin/error-mode` (mirrors the ERP toggles);
  `Crm.Adapter/Clients/CrmOutageSimulationHandler.cs` injects the 503s *below* the handlers, so
  failures take the authentic `CrmApiClient` path and count toward the breaker. The 503 reads as a
  real gateway outage, never names the switch and carries no `Retry-After` (the HTTP client would
  wait it out and fail with its own timeout) (`CrmErpDemo.Contracts/Demo/CrmOutageResponse.cs`),
  so the failure evidence classifies as a transient fault of the target that a retry can get past.
- **Break** — `Crm.Adapter/Program.cs` opts in with `WithCircuitBreaker(...)`, thresholds from the
  `Crm:CircuitBreaker` appsettings section (5 outcomes / 50% / 60s window / 20s break / 2 probes).
  One breaker pauses both receivers — CrmEndpoint *and* the PartnerInbound ingress.
- **Display** — `Crm.Adapter/Observability/CircuitStateReporter.cs` (a default-implemented
  `IMessageLifecycleObserver`) pushes transitions to `Crm.Api/CircuitStateStore.cs`;
  `Crm.Web/src/components/admin/circuit-breaker-panel.tsx` shows Closed / Open / Half-open live,
  and crm-web's app bar shows **Circuit open** / **Circuit half-open** while the circuit isn't closed.
  The `nimbus.circuit_breaker.state` gauge also lands in the Aspire dashboard's Metrics tab.

### Manual smoke flow

1. AppHost up → open **crm-web** → the Circuit breaker section of Demo controls reads **Circuit closed**.
2. Start **Simulated traffic** (or create accounts by hand) to drive CRM → ERP → CRM traffic.
3. Flip **CRM API outage: ON**. Handlers fail; within ~15–30 s the panel flips to **Open** —
   crm-adapter's log shows "Pausing NimBus receiver …", and **nimbus-ops** shows the few failed
   sessions from before the pause (no flood: the receiver stopped consuming).
4. Flip the outage **OFF**. After the 20 s break the panel shows **Half-open** (probing at one
   session), then **Closed**; traffic completes normally again in nimbus-ops.

### Automated coverage

- [`e2e/tests/11-circuit-breaker-recovery.spec.ts`](e2e/tests/11-circuit-breaker-recovery.spec.ts) —
  outage on → 6 failing sessions open the circuit (asserted via `/api/admin/circuit-state`) →
  outage off → probe traffic closes it → a fresh event completes on CrmEndpoint.

## Showcase: CloudEvents partner interop (external system, zero NimBus)

NimBus's [CloudEvents 1.0 interoperability](../../docs/cloudevents.md) ([ADR-013](../../docs/adr/013-cloudevents-interoperability.md)) is demonstrated in both directions by **PartnerPortal** — a simulated external third-party system that deliberately references only `Azure.Messaging.ServiceBus` (zero NimBus packages). A visual guide with sequence diagrams and wire-format examples is in [docs/partner-interop.md](docs/partner-interop.md):

```
PartnerPortal (no NimBus)
   │  INBOUND: raw CloudEvents (binary mode, ce-* application properties,
   │           type = com.partnerportal.crm.PartnerLeadSubmitted, SessionId = LeadId)
   ▼
PartnerInbound topic ─ CrmEndpoint subscription (session-required, catch-all)
   ▼
crm-adapter (AutoDetect subscriber, second receiver)
   └─▶ PartnerLeadSubmittedHandler → Crm.Api upsert → contact appears in crm-web
       with a violet "Partner" origin badge

erp-api publisher + UseCloudEvents(Binary, source urn:crmerpdemo:erp)
   ▼  (envelope survives the SQL outbox — Message.CloudEvent is serialized into Payload)
ErpEndpoint topic ─ PartnerPortalCapture subscription
   (rule: user.MessageType = 'EventRequest' AND user.From IS NULL)
   ▼
   OUTBOUND: PartnerPortal logs the raw cloudEvents:* properties + domain JSON
```

Key mechanics on display:

- **Inbound routing without NimBus properties** — the partner stamps no `user.*` routing
  properties; `MessageContext` synthesizes `To`/`EventTypeId`/`From`/`EventId` from the
  CloudEvent at consume time. The default type mapping takes the last dot-segment of the
  CloudEvents `type` (`com.partnerportal.crm.PartnerLeadSubmitted` → `PartnerLeadSubmitted`),
  so no subscriber configuration is needed.
- **Alternate prefix** — the partner uses `ce-*` properties (not NimBus's own `cloudEvents:*`)
  to prove the reader's `AcceptedPrefixes` handle non-Microsoft producers.
- **Allow-list on the ingress receiver** — the partner decides what it puts on `PartnerInbound`,
  and the second receiver shares crm-adapter's whole pipeline. It is therefore registered with
  `ExternalIngress = new ExternalIngressOptions().Allow<PartnerLeadSubmitted>()`: a CloudEvent of
  any other type (say `x.ErpCustomerDeleted`, which would otherwise run the ERP delete handler),
  a native operator command, or a message carrying retry or deferral state is dead-lettered with
  the reason `ExternalIngressRejected` before any handler runs. See
  [AddNimBusReceiver](../../docs/sdk-api-reference.md#receivers-on-a-topic-other-than-the-endpoints-own).
- **AutoDetect** — crm-adapter and dataplatform-adapter handle native and CloudEvents traffic
  on the same subscription; native messages are processed byte-identically.
- **Outbox survival** — ERP events flow business-transactionally through
  `nimbus.OutboxMessages` and are still emitted as CloudEvents by the dispatcher.
- **AsyncAPI** — `ErpEndpoint` implements `ICloudEventsAware`, so the nimbus-ops Topology
  AsyncAPI export carries the `x-cloudevents` channel extension + `CloudEventsMessageHeaders`
  schema for the `erpendpoint` channel.

> Resolver caveat: the Resolver ingests forwarded CloudEvents copies natively, so the
> *Pending* audit row of a CloudEvents message shows an empty payload view; the
> Completed/Failed rows carry the full content plus the CloudEvent identity
> (`CloudEventId/Source/Type/Subject`) in the store.

### Manual smoke flow

1. AppHost up → **partner-portal** logs a published lead every 45 s
   (`PARTNER_LEAD_INTERVAL_SECONDS` to change; the **Partner leads** switch in crm-web turns
   the leads off, see [below](#turning-the-partner-leads-off)).
2. **crm-adapter** logs `PartnerLeadSubmittedHandler` with the CloudEvent id/source/type;
   open **crm-web** → Contacts → the lead appears with a violet **Partner** badge.
3. Open **erp-web** → create a customer (or create an account in **crm-web** and let the
   round-trip produce `ErpCustomerCreated`) → **partner-portal** logs the raw
   `cloudEvents:*` properties and domain JSON of the ERP event.
4. Dead-letter demo: set `PARTNER_SEND_INVALID=true` on partner-portal and restart it →
   it sends one CloudEvent missing `ce-source`; crm-adapter rejects it with
   `InvalidCloudEventException` and the message lands in the
   `PartnerInbound/CrmEndpoint` dead-letter queue.

### Turning the partner leads off

A lead every 45 seconds adds up in a demo that runs for days. The **Partner leads** switch in
**crm-web**'s Demo controls pane (below the circuit breaker) turns the recurring `PartnerLeadSubmitted` leads
off and on while the demo runs. crm-api holds the flag and partner-portal asks for it before
each lead, so a flip takes effect within a few seconds. partner-portal keeps logging the ERP
CloudEvents it receives, and `PARTNER_SEND_INVALID=true` still sends its one message.

The flag lives in crm-api's memory, so a crm-api restart returns it to the startup setting:
on, unless `PARTNER_PUBLISH_LEADS=false`. If partner-portal cannot reach crm-api it keeps the
last answer it got, starting from its own `PARTNER_PUBLISH_LEADS`.

- **Locally:** set `PARTNER_PUBLISH_LEADS=false` in the AppHost's environment before starting
  it. The AppHost passes it to crm-api and partner-portal.
- **Azure:** set `PARTNER_PUBLISH_LEADS=false` on the `aspire deploy` process. On a demo that
  is already running, set it on both apps:
  `az containerapp update -g rg-crmerp-demo -n crm-api --set-env-vars PARTNER_PUBLISH_LEADS=false`
  and the same for `partner-portal`. A later `aspire deploy` without the variable starts the
  leads on again.

## Showcase: Inbox deduplication (CrmEndpoint)

NimBus fan-out forwards copies of one published message — with the same broker
`MessageId` — so broker redelivery can hand a subscriber the same
message twice. `Crm.Adapter` opts into the platform-level inbox so a second delivery
of an already-processed `MessageId` is skipped instead of re-invoking the handler:

```csharp
builder.Services.AddNimBusSqlServerInbox(crmDbConnectionString);   // [nimbus].[InboxMessages] in the crm DB

sub.UseInbox(options =>
{
    options.DeduplicationStore = InboxStore.SqlServer;
    options.RetentionPeriod = TimeSpan.FromDays(2);
    options.CleanupInterval = TimeSpan.FromMinutes(15);
});
```

The demo deliberately contrasts two idempotency strategies: the CRM side uses
**platform-level** dedup (handlers never see the duplicate), while the ERP side keeps
**application-level** idempotency (upserts keyed on `CrmAccountId` — duplicates run but
converge). The crm business DB doubling as the dedup store mirrors the erp DB hosting
the outbox table: `[crm].[nimbus].[InboxMessages]` vs `[erp].[nimbus].[OutboxMessages]`,
both browsable in DbGate.

### Manual smoke flow

1. AppHost up → create a customer in **erp-web** → wait until the account appears in **crm-web**.
2. Open **nimbus-ops** → CrmEndpoint → find the Completed `ErpCustomerCreated` event → **Resubmit** it.
3. Operator resubmit allocates a new `MessageId`, invokes the handler, and completes.
   The idempotent business upsert leaves the CRM audit unchanged. The automated
   inbox test below republishes the original broker identity separately and asserts
   `DuplicateDetected`, no second handler invocation, and no new business audit row.
4. DbGate → crm DB → `SELECT * FROM nimbus.InboxMessages` shows one row per processed message.

### Automated coverage

`tests/NimBus.EndToEnd.Tests/InboxEndToEndTests.cs` (core) and `e2e/tests/08-inbox-dedup.spec.ts` (demo).

## Showcase: Azure Table Storage inbox (DataPlatformEndpoint)

The DataPlatform Functions adapter uses its host storage account for the `DataPlatformInbox` table. The worker creates the table before accepting deliveries. Locally, Aspire supplies the Azurite connection string. On Azure, it supplies the primary Table service URI and grants the Functions identity Storage Table Data Contributor on its host account.

Start the [local E2E profile](e2e/README.md#run-against-an-isolated-local-demo). From `samples/CrmErpDemo/e2e`, run:

```shell
npm run test:live -- 08-dataplatform-inbox
```

The scenario sends an `ErpCustomerCreated` delivery directly to `DataPlatformEndpoint`, waits for the successful response, then sends it again with the same broker `MessageId`. Use the printed message ID to follow the delivery:

| Where to look | What to expect |
| --- | --- |
| Aspire dashboard, `dataplatform-adapter` structured logs | One “DataPlatform received ErpCustomerCreated” line for the test customer. |
| NimBus event history, `DataPlatformEndpoint` | One `ResolutionResponse` and one `SkipResponse` with reason `DuplicateDetected`. The event stays completed. |
| Azurite, `DataPlatformInbox` | One receipt (`R…`) and one creation-time index entry (`E…-R…`) in the endpoint’s partition. The Playwright report attachment includes the exact keys. |

The same inbox covers the adapter’s enriched-contact handler. Its retention and crash behavior follow the [consumer inbox](../../docs/inbox-pattern.md#azure-table-storage-for-lightweight-adapters).

## Showcase: Request/reply (synchronous ERP credit check)

The account page in **crm-web** has a **Run ERP credit check** button — a synchronous
question ("can this customer buy on credit *right now*?") that doesn't fit fire-and-forget
pub/sub. `Crm.Api` uses the request/reply pattern:

```mermaid
sequenceDiagram
    participant W as crm-web
    participant CA as Crm.Api (requester)
    participant SB as Service Bus
    participant EF as Erp.Adapter.Functions (responder)
    participant EA as Erp.Api

    W->>CA: POST /api/accounts/{id}/credit-check
    CA->>SB: ErpCreditCheckRequested (ReplyTo=CrmEndpoint)
    SB->>EF: routed by event type to ErpEndpoint
    EF->>EA: GET /api/customers/by-crm/{id}
    EA-->>EF: customer (CreditHold, IsDeleted)
    EF->>SB: reply -> CrmEndpoint-reply (session = ReplyToSessionId)
    SB-->>CA: ErpCreditCheckResult
    CA-->>W: Approved / OnHold / NotFound (or 504 on timeout)
```

The request is a normal audited NimBus event; the **reply** is a raw session message on
the auto-provisioned `CrmEndpoint-reply` subscription — no audit row, 5-minute TTL.
A responder-side exception comes back as `RequestReplyException` (fail-fast) instead of
a timeout. Note the request shares the account's `[SessionKey]`, so a blocked session
for that account surfaces as a visible timeout.

### Manual smoke flow

1. Create an account in **crm-web**, wait for the ERP sync, open the account → **Run ERP credit check** → green **Approved** badge with the ERP customer number, typically well under a second.
2. Timeout path: open **erp-web** → Admin → enable **maintenance mode** → run the check again → the request is rejected on the ERP side and the button reports the 10 s timeout. Disable maintenance mode afterwards.

### Automated coverage

`tests/NimBus.SDK.Tests/RequestJsonHandlerTests.cs` + `PublisherClientRequestTests.cs`,
`tests/NimBus.EndToEnd.Tests/RequestReplyEndToEndTests.cs` (core) and
`e2e/tests/09-request-reply-credit-check.spec.ts` (demo).

## Showcase: Commands (imperative, exactly one consumer)

The demo's domain events are past-tense notifications ("this happened") with any number of
observers. **Place credit hold in ERP** on the crm-web account page sends a
command — an imperative instruction with exactly one recipient:

```csharp
[SessionKey(nameof(AccountId))]
public class PlaceCustomerOnCreditHold : Command   // <- not Event
{
    public Guid AccountId { get; set; }
    public string? Reason { get; set; }
    ...
}
```

Commands travel exactly like events (same topics, session ordering, Resolver audit); the
difference is contractual: `PlatformValidation.EnsureCommandConsumers` runs at provisioning
time (real provisioner *and* emulator config generation) and fails if a `Command`-derived
type has zero or multiple declared consumers. Add
`Consumes<PlaceCustomerOnCreditHold>()` to a second endpoint and the AppHost refuses to
start — see `tests/CrmErpDemo.AppHost.Tests/CommandCatalogTests.cs`. Rationale: ADR-014.

The handler sets `CreditHold` on the ERP customer and publishes **no** event back — the
hold becomes visible through the ERP UI (amber **Credit hold** badge) and through the next
credit check returning **On hold**, which is also how the two showcases prove each other.

### Manual smoke flow

1. Create an account in **crm-web**, wait for ERP sync, run a credit check → **Approved**.
2. **Place credit hold in ERP** → confirm. **erp-web** → Customers shows the amber **Credit hold** badge (audit trail records the `CreditHold` field change).
3. Run the credit check again → amber **On hold**, `Approved=false`.

### Automated coverage

`tests/NimBus.Core.Tests/PlatformValidationTests.cs` + `tests/CrmErpDemo.AppHost.Tests/CommandCatalogTests.cs` (core/catalog) and `e2e/tests/10-credit-hold-command.spec.ts` (demo).

## Showcase: Order process (a process manager)

The account and contact flows are choreography: each system reacts to the other's events and
nobody owns the whole. An order has steps that depend on each other, and one of them has to be
undone when a later one fails. So the demo gives the order an owner: **order-process**, a worker
that keeps one workflow per order and tells ERP what to do next. It follows the pattern in
[docs/orchestration.md](../../docs/orchestration.md) and is the working example that guide points to.

```mermaid
sequenceDiagram
    autonumber
    participant CRM as crm-api
    participant PM as order-process
    participant ERP as erp-adapter + erp-api

    CRM->>PM: CrmOrderPlaced
    PM->>ERP: ReserveOrderStock (command)
    alt stock on hand
        ERP->>PM: ErpStockReserved
        PM->>CRM: OrderStatusChanged (Reserved)
        PM->>ERP: IssueOrderInvoice (command)
        alt customer can be invoiced
            ERP->>PM: ErpInvoiceIssued
            PM->>CRM: OrderStatusChanged (Invoiced)
        else on credit hold, or no customer
            ERP->>PM: ErpInvoiceRefused
            PM->>CRM: OrderStatusChanged (Cancelling)
            PM->>ERP: ReleaseOrderStock (command)
            ERP->>PM: ErpStockReleased
            PM->>CRM: OrderStatusChanged (Cancelled)
        end
    else too little stock
        ERP->>PM: ErpStockRejected
        PM->>CRM: OrderStatusChanged (Rejected)
    end
```

What makes it a process manager, and where to read it:

- **Its own endpoint.** An endpoint cannot consume an event it produces, so ERP's answers have to
  arrive somewhere other than ERP. `OrderProcessEndpoint` consumes `CrmOrderPlaced` and ERP's
  five outcomes, and produces the three commands and `OrderStatusChanged`. CRM and ERP never
  react to each other's order messages.
- **The order id is the workflow id and the session id.** Every message carries
  `[SessionKey(nameof(OrderId))]`, so each endpoint handles one order's messages in order, and
  nimbus-ops shows the whole order as one session on each of the three endpoints.
- **A refusal is an answer, not a failure.** Too little stock and a refused invoice come back as
  events, and the workflow acts on them. A step that fails technically (ERP unreachable, error
  mode on) is recorded as Failed and waits for an operator; the resubmitted message continues
  the same order.
- **State and messages commit together.** One SQL transaction in the `orders` database saves the
  workflow row, records the inbound `MessageId` as processed and stages the outgoing messages in
  the NimBus outbox (`OrderProcess/Workflow/OrderProcessManager.cs`). A crash between the three
  cannot happen.
- **A redelivery changes nothing.** A `MessageId` that is already recorded returns before any
  work. Outgoing ids are derived from the order and the step (`{orderId}:reserve-stock:1`), never
  from a clock or a random number, so a retried transition sends the same ids again.
- **Two writers cannot both win.** The workflow row has a SQL Server `rowversion`. A save that
  finds it changed rolls back, reads the row again and applies the message to the new state.
- **A message out of place is an error.** `ErpInvoiceIssued` for an order that is not waiting for
  an invoice throws, so it shows as Failed instead of being dropped
  (`OrderProcess/Workflow/OrderWorkflow.cs`, where every transition is a pure method).
- **The answer finds its way back.** Each message the process manager sends is published on the
  conversation the order started, including after an operator's resubmit, so the order's
  messages stay together in nimbus-ops.
- **CRM only stores what it is told.** The order's status in CRM is a read model: `crm-adapter`
  writes each `OrderStatusChanged` to it and publishes nothing.

On the ERP side each command is one adapter call (`PUT /api/sales-orders/{orderId}/reservation`,
`/invoice`, `/release`) that changes the sales order and stages the answer in ERP's outbox in
one transaction, and is safe to repeat: a second `ReserveOrderStock` for an order ERP already
has returns the stored outcome and publishes nothing. Stock is taken with a single conditional
update, so two orders cannot both take the last units. The order names the ERP customer CRM
knows the account as, because an account that began in ERP is known there by its customer id
only.

An order is one product and one quantity, from five fixed products that both APIs read from
`CrmErpDemo.Contracts/Demo/ProductCatalog.cs`. The process manager has no deadlines: an order
whose answer never comes waits.
**Reset demo data** clears the orders in CRM and ERP and puts the stock back; it leaves the
finished workflows in the `orders` database, which nothing reads again.

### Manual smoke flow

1. In **crm-web**, create an account and wait until it shows its ERP customer number.
2. **Orders → New order**: pick the account, *CHAIR-01*, quantity 2, **Place order**. The order's
   page ticks off *Reserve stock* and *Issue invoice* within a few seconds and shows the invoice
   number. **erp-web → Sales orders** has the order as **Invoiced**, and **Items** has two
   chairs fewer.
3. Order 500 of *BOARD-05*: the order ends as **Rejected** with the reason
   *Only 40 of BOARD-05 on hand, 500 requested*, and no stock is taken.
4. On the account page, **Place credit hold in ERP**. Order 3 of *LAMP-03*: the order goes
   *Reserved → Cancelling → Cancelled* with the reason *Customer … is on credit hold*, and
   **Items** shows the lamps back on hand.
5. In **erp-web**, turn **Error mode** on and place another order in crm-web. It stays
   **Placed**. In **nimbus-ops**, `ReserveOrderStock` is Failed on `ErpEndpoint`. Turn error
   mode off and **Resubmit** it: the order runs to **Invoiced**.
6. In **nimbus-ops**, open the order's session (its id is the order id) on
   `OrderProcessEndpoint`: `CrmOrderPlaced`, then ERP's answers, in order.

### Automated coverage

- `tests/CrmErpDemo.AppHost.Tests/OrderProcessTests.cs`: every transition and its outgoing
  message ids, a repeated `MessageId`, a message the status does not allow, a `rowversion`
  conflict, and the conversation an order's messages are published on.
- `tests/CrmErpDemo.AppHost.Tests/CommandCatalogTests.cs`: each order command has `ErpEndpoint`
  as its only consumer, and each order event one producer and one consumer.
- `e2e/tests/22-order-process.spec.ts`: invoiced on one session; an account that began in ERP;
  out of stock; credit hold with the stock released; a failed step resubmitted to completion.

## Showcase: Routing keys (regional hubs)

By default an event goes to every endpoint that consumes its type. A
[routing key](../../docs/routing-keys.md) (preview) routes by data as well: one
source, several targets of the same kind, each receiving only its own share.

Here the key is the account's country. `CrmAccountCreated` and `CrmAccountUpdated` name it, and
three hub endpoints declare which countries they take:

```csharp
[SessionKey(nameof(AccountId))]
[RoutingKey(nameof(CountryCode))]
public class CrmAccountCreated : Event { ... }

public sealed class NordicHubEndpoint : RegionalHubEndpoint
{
    public NordicHubEndpoint() : base("Nordic hub", "DK", "SE", "NO", "FI") { }
}
```

| Endpoint | Aspire resource | Receives |
|---|---|---|
| `NordicHubEndpoint` | `hub-nordic` | Accounts in DK, SE, NO, FI |
| `DachHubEndpoint` | `hub-dach` | Accounts in DE, AT, CH |
| `UnroutedHubEndpoint` | `hub-unrouted` | Every other country, and accounts with none |
| `ErpEndpoint` | `erp-adapter` | Every account, as before: it declares no keys |

The filter runs on Service Bus. The provisioner writes one forward rule per consumer on the
`CrmEndpoint` topic, and a hub's rule adds `user.RoutingKey IN ('DK', 'FI', 'NO', 'SE')`, so
the Nordic hub never receives a German account.

- **One adapter, three endpoints.** `RegionalHub/` is one worker project. The AppHost starts it
  three times and tells each instance which endpoint it serves (`RegionalHub__Endpoint`). Each
  hub has its own subscription, sessions and failures.
- **The receive check.** A regional hub calls `EnforceRoutingKeys(...)`: before a handler runs,
  the country in the payload must be one the hub claims. A message that fails is dead-lettered
  and does not block its session.
- **The unmatched consumer.** Service Bus silently drops a message no rule matches, so platform
  validation refuses a keyed event type without an unmatched consumer. `UnroutedHubEndpoint`
  is that consumer and uses the built-in `AddUnmatchedHandler<T>()`, which dead-letters each
  message with a reason naming the key. An account in a country without a hub becomes
  something an operator sees, not a message that disappeared.

**crm-web** shows the routing under the **Country code** field while you type, from
`GET /api/regional-hubs`, which reads the hub list from the same endpoint declarations.
**Generate fake data** and simulated CRM traffic only produce hub countries, so the unrouted
dead-letter happens when you ask for it.

### Manual smoke flow

1. In **crm-web**, create an account with country `DK`. In **nimbus-ops**, **Endpoints →
   NordicHubEndpoint** shows `CrmAccountCreated` Completed; **DachHubEndpoint** shows nothing,
   and **ErpEndpoint** shows it too. The `hub-nordic` log reads "Nordic hub received new account".
2. Create one with `DE`: it reaches **DachHubEndpoint** only.
3. Change the first account's country to `AT` and save: `CrmAccountUpdated` reaches the DACH
   hub, because the key travels with each message.
4. Create one with `FR`. The form says no hub claims it. **UnroutedHubEndpoint** shows the
   message dead-lettered: `No endpoint consumes CrmAccountCreated with routing key 'FR'`.
   Resubmitting returns it to the same endpoint; **Skip** it. The ERP round-trip for that
   account is unaffected.
5. **Event Types → CrmAccountCreated** shows each consumer's keys, `unmatched` on the unrouted
   hub, and "routed by CountryCode" on the event type.

### Automated coverage

`tests/CrmErpDemo.AppHost.Tests/RegionalHubRoutingTests.cs` (the catalog passes routing-key
validation, each hub's keys, and the forward rules the provisioner writes on the `CrmEndpoint`
topic) and `tests/NimBus.ServiceBusEmulator.Tests/RoutingKeyForwardingTests.cs` (core: the
rules send each key to exactly one consumer on the in-process broker).

## Showcase: Adapter MCP servers (an agent looks into ERP and CRM)

Both adapters serve a read-only MCP server with [NimBus.Adapter.Mcp](../../docs/adapter-mcp.md):
`erp-adapter` at `/api/mcp`, `crm-adapter` at `/mcp`. An operations agent working on
a failed message connects to the adapter of the message's endpoint directly, with its own Entra
token, and asks what that system holds. NimBus forwards nothing.

### ERP

| Tool | What the ERP adapter answers |
|---|---|
| `adapter_get_record` | Entity `customer`, keyed by the CRM account id: the ERP customer created from that account (`GET /api/customers/by-crm/{id}`), with `taxId` masked as on the CRM events (at most its last four characters show). Entity `salesOrder`, keyed by the order id: ERP's side of the order (`GET /api/sales-orders/{id}`) |
| `adapter_get_mapping` | For each event type the adapter handles (`CrmAccount*`, `CrmContact*`, `ErpCreditCheckRequested`, `PlaceCustomerOnCreditHold`, `ReserveOrderStock`, `IssueOrderInvoice`, `ReleaseOrderStock`), which payload field goes to which ERP field, and the rules the adapter runs with |
| `adapter_get_last_call` | The last call to erp-api this adapter instance logged for that customer or sales order: its outcome, with the status and reason phrase when erp-api answered. The log is in memory and per instance |
| `adapter_get_health` | Unreachable while ERP is in service mode or erp-api does not answer, with the reason; the commit the adapter was built from |

It is served by an HTTP trigger (`Functions/AdapterMcpFunction.cs`) that hands the request's
`HttpContext` to `AdapterMcpHandler`; the wiring is in `AdapterMcp/ErpAdapterMcp.cs`.

### CRM

| Tool | What the CRM adapter answers |
|---|---|
| `adapter_get_record` | Entity `account`, keyed by the ERP customer id: the CRM account linked to that customer, deleted or not (`GET /api/accounts/external/{id}`), with `taxId` masked as on the ERP events (last four characters). Entity `contact`, keyed by the contact id: the CRM contact (`GET /api/contacts/{id}`), with `email` hashed and `phone` showing its last three characters |
| `adapter_get_mapping` | For each event type the adapter handles (`ErpCustomer*`, `ErpContact*`, `PartnerLeadSubmitted`), which payload field goes to which CRM field, and the rules it runs with: the upserts, the inbox, the circuit breaker, the outage simulation |
| `adapter_get_last_call` | What crm-api answered to this adapter instance's most recent call for that account or contact, the outage simulation's 503s included. A CRM-originated `ErpCustomerCreated` links the account by its CRM id (`link-erp`), so that call is not in the `account` log |
| `adapter_get_health` | Unreachable while the CRM outage simulation is on or crm-api does not answer, with the reason; the commit the adapter was built from |

`crm-adapter` is a web host for this, with its subscribers running as before; the wiring is in
`AdapterMcp/CrmAdapterMcp.cs`.

### Turning it on

The server accepts only tokens for the deployment's Entra adapter registration carrying the
`Adapter.Read` app role (set-up in [docs/adapter-mcp.md](../../docs/adapter-mcp.md#sign-in)). Pass
the registration to `aspire deploy`:

```bash
Parameters__adapter_tenant_id=<tenant id> Parameters__adapter_audience=<client id of the adapter registration> aspire deploy …
```

Both adapters use the same registration. Add `Parameters__adapter_app_id_uri` only when the
registration's App ID URI is not `api://<client id>`. Pass them on every later deploy too. Without
them, as in a local run, neither adapter serves an MCP server: `/api/mcp` and `/mcp` answer 404.

### Telling NimBus where it is

On **ErpEndpoint → Ownership** in nimbus-ops, an Owner sets:

- **Adapter MCP address:** `https://<erp-adapter fqdn>/api/mcp` (list the public URLs as in
  [Deploy](#deploy)).
- **Record binding:** event type `CrmAccountCreated`, payload path `$.AccountId`, entity
  `customer`. NimBus stores event payloads as Newtonsoft.Json writes them, with the C# property
  names, so the path is PascalCase: `$.AccountId`, not `$.accountId`. The same path binds
  `CrmAccountUpdated`, `CrmAccountDeleted`, `ErpCreditCheckRequested` and
  `PlaceCustomerOnCreditHold`, and `CrmContactCreated` and `CrmContactUpdated` (whose `AccountId` is
  the contact's account) if you want those too.

An agent reading a failed `CrmAccountCreated` through `nimbus_get_failure_evidence` then sees the
binding, takes the account id from the payload, and calls `adapter_get_record` with entity
`customer` and that key.

On **CrmEndpoint → Ownership**:

- **Adapter MCP address:** `https://<crm-adapter fqdn>/mcp`.
- **Record bindings:**
  - `ErpCustomerCreated`, `ErpCustomerUpdated` and `ErpCustomerDeleted`: payload path
    `$.ErpCustomerId`, entity `account`.
  - `ErpContactCreated`, `ErpContactUpdated` and `ErpContactDeleted`: payload path `$.ContactId`,
    entity `contact`.
  - `PartnerLeadSubmitted`: payload path `$.LeadId`, entity `contact`. The lead becomes the contact
    with that id.

### Automated coverage

`tests/CrmErpDemo.AppHost.Tests/ErpAdapterMcpTests.cs` (the ERP view, the call-log key, the
trigger driven by the official MCP client), `CrmAdapterMcpTests.cs` (the same for CRM, and the call
log outside the outage simulation), `AccountByErpCustomerTests.cs` (crm-api's read by ERP customer
id, against SQL Server) and `AdapterMcpAppHostTests.cs` (each adapter's public endpoint and the
optional parameters).

## Demo video

[`docs/demo-video-script.md`](docs/demo-video-script.md) is the shot-by-shot script
for the ~8-minute product film built on this sample — "the life of one customer
account" — following a single account through the happy path, a failure and
operator resubmit, a slow external handoff, request/reply plus a command, and the
CloudEvents partner.

[`e2e/demo/`](e2e/demo/) records it: a Playwright harness that drives the live
AppHost and writes one `.webm` per act to `e2e/demo-footage/`, plus an ElevenLabs
voice-over that is synthesized up front, paced into the shots as they record, and
mixed onto the footage with ffmpeg afterwards.

```bash
cd e2e
npm run demo:voice   # synthesize the narration (ELEVENLABS_API_KEY in .env.local)
npm run demo         # record the five acts against a live AppHost
npm run demo:mux     # mix voice onto footage, write subtitles
npm run demo:film    # join the acts into one mp4
```

Unlike the regression specs it produces footage rather than a pass/fail signal,
but every caption is gated on an assertion that the claimed state is really on
screen — see [`e2e/demo/README.md`](e2e/demo/README.md).

## Out of scope (v1)

No authn/authz, no multi-tenant, no production deployment scripts, no non-Azure transports, no realistic tax/currency/shipping math, no automated browser tests, no UI i18n, no multi-line orders, no product or inventory sync, no order deadlines.

## Files to look at

| Concern                                 | File                                                                                       |
|-----------------------------------------|--------------------------------------------------------------------------------------------|
| Domain event contracts                  | `CrmErpDemo.Contracts/Events/*.cs`                                                         |
| Topology (endpoints, consumes/produces) | `CrmErpDemo.Contracts/Endpoints/*.cs` + `CrmErpPlatformConfiguration.cs`                   |
| CRM business event detection            | `Crm.Api/Endpoints/AccountEndpoints.cs` (publish after `SaveChangesAsync`)                 |
| ERP atomic entity + outbox commit       | `Erp.Api/OutboxScope.cs` (shares EF's `SqlConnection`/`SqlTransaction` with `SqlServerOutbox` via `SqlServerOutboxAmbientTransaction`) |
| CRM subscriber handlers                 | `Crm.Adapter/Handlers/*.cs`                                                                |
| ERP Function adapter                    | `Erp.Adapter.Functions/Functions/ErpEndpointFunction.cs` + deferred function                |
| ERP subscriber handlers                 | `Erp.Adapter.Functions/Handlers/*.cs`                                                       |
| ERP retry rule                          | `Erp.Adapter.Functions/ErpResilience.cs` (wired by `ConfigureRetryPolicies` in `Program.cs`) |
| Aspire wiring                           | `CrmErpDemo.AppHost/Program.cs`                                                            |
| CloudEvents partner (external, no NimBus) | `PartnerPortal/Program.cs`                                                               |
| CloudEvents inbound handler             | `Crm.Adapter/Handlers/PartnerLeadSubmittedHandler.cs`                                      |
| Inbox dedup wiring                      | `Crm.Adapter/Program.cs` (`AddNimBusSqlServerInbox` + `UseInbox`)                          |
| Request/reply requester + command sender | `Crm.Api/Endpoints/ErpIntegrationEndpoints.cs`                                            |
| Request/reply responder                 | `Erp.Adapter.Functions/Handlers/ErpCreditCheckRequestedHandler.cs`                          |
| Command contract + handler              | `CrmErpDemo.Contracts/Commands/PlaceCustomerOnCreditHold.cs` + `Erp.Adapter.Functions/Handlers/PlaceCustomerOnCreditHoldHandler.cs` |
| Command catalog enforcement             | `tests/CrmErpDemo.AppHost.Tests/CommandCatalogTests.cs`                                     |
| Order process: endpoint and contracts   | `CrmErpDemo.Contracts/Endpoints/OrderProcessEndpoint.cs` + `Events/CrmOrderPlaced.cs`, `Commands/ReserveOrderStock.cs` |
| Order process: transitions              | `OrderProcess/Workflow/OrderWorkflow.cs`                                                    |
| Order process: one transaction for state, processed id and outbox | `OrderProcess/Workflow/OrderProcessManager.cs` + `SqlOrderWorkflowStore.cs` |
| Order process: ERP's side of each command | `Erp.Api/Endpoints/SalesOrderEndpoints.cs`                                                |
