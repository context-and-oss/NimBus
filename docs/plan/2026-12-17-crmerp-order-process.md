# CrmErpDemo: sales order flow with a process-manager app

## Context

The CRM/ERP demo covers entity sync, request/reply, one command, routing keys and the failure
showcases, but no multi-step business process. `docs/orchestration.md` and ADR-009 describe the
application-level process-manager pattern and still point at a reference service that was never
built (`samples/AspirePubSub/OrchestratorService/`). The demo's own README lists Sales Orders as
its first suggested next domain.

This change adds a sales order flow driven by a new process-manager app, chosen over an
events-only flow because it is the first working example of the documented pattern. Outcome: a
user places an order in crm-web and watches it move through reserve stock → issue invoice, with
two business branches (out of stock; invoice refused, which releases the stock again), every step
a message on one `OrderId` session visible in nimbus-ops.

Constraints found while exploring:

- An endpoint cannot consume an event it produces (`TopologyDescriptor.ForEndpointTopic` excludes
  it), so the coordinator must be its own endpoint.
- Topology comes only from the `Endpoint` classes: no Provisioner change, no emulator config.
- Demo databases have no migrations: a new table needs an idempotent `IF NOT EXISTS … CREATE TABLE`
  block at startup, or existing local and Azure databases never get it.
- Nothing in the demo publishes from a handler or keeps versioned workflow state today.

## Design

New endpoint `OrderProcessEndpoint`, served by a new worker `order-process` with its own `orders`
database (workflow state + NimBus SQL outbox in one transaction). One product and quantity per
order, to keep contracts flat. Every message has `[SessionKey(nameof(OrderId))]`.

| Message | Kind | Producer → consumer |
|---|---|---|
| `CrmOrderPlaced` | Event | Crm → OrderProcess |
| `ReserveOrderStock` | Command | OrderProcess → Erp |
| `ErpStockReserved` / `ErpStockRejected` | Event | Erp → OrderProcess |
| `IssueOrderInvoice` | Command | OrderProcess → Erp |
| `ErpInvoiceIssued` / `ErpInvoiceRefused` | Event | Erp → OrderProcess |
| `ReleaseOrderStock` | Command (compensation) | OrderProcess → Erp |
| `ErpStockReleased` | Event | Erp → OrderProcess |
| `OrderStatusChanged` | Event | OrderProcess → Crm |

Workflow states: `AwaitingStock → AwaitingInvoice → Invoiced`; `AwaitingStock → Rejected`;
`AwaitingInvoice → Releasing → Cancelled`. ERP refuses the invoice when the customer is on credit
hold (ties into the existing credit-hold command) or unknown. The process manager publishes
`OrderStatusChanged` at each transition; CRM only stores what it is told (a read model).

Process-manager rules, as `docs/orchestration.md` prescribes: workflow id = `OrderId` = session id;
deterministic message ids (`{orderId}:reserve-stock:1`); processed inbound `MessageId`s recorded;
`rowversion` check with reload-and-recheck on conflict; `publisher.PublishFromContext(...)` inside
the outbox transaction; a message that the current status does not permit throws (it shows as
Failed in nimbus-ops). Deadlines are **not** built: the outbox cannot schedule messages.

## Changes

Work on branch `feat/crmerp-order-process` in its own git worktree (the main checkout is shared).
First step: copy this plan to `docs/plan/2026-12-17-crmerp-order-process.md`. One PR, one commit
per part below.

### 1. Contracts (`samples/CrmErpDemo/CrmErpDemo.Contracts`)

- `Events/` and `Commands/`: the ten messages above, modelled on `Events/CrmContactCreated.cs` and
  `Commands/PlaceCustomerOnCreditHold.cs` (`[Description]` on the type and every property, a static
  `Example`).
- `Endpoints/OrderProcessEndpoint.cs` (new); add `Produces`/`Consumes` lines to `CrmEndpoint.cs` and
  `ErpEndpoint.cs`; register in `CrmErpPlatformConfiguration.cs`.
- `Demo/ProductCatalog.cs`: five fixed SKUs (name, unit price, opening stock) shared by both APIs.

### 2. ERP (`Erp.Api`, `Erp.Adapter.Functions`)

- Entities `Item` (stock on hand) and `SalesOrder` (keyed by the CRM `OrderId`), an invoice-number
  sequence like `CustomerNumberSequenceUpgradeSql`; DDL in the idempotent block of `Program.cs`;
  covering list index in `ErpDbContext.ListIndexUpgradeSql`; `ResolveEntity` switch; data reset list
  in `Endpoints/AdminEndpoints.cs`.
- `Endpoints/SalesOrderEndpoints.cs`: adapter-facing `PUT /api/sales-orders/by-crm/{orderId}/reservation`,
  `/invoice`, `/release`, each inside `OutboxScope.RunAsync` and idempotent (a repeat finds the
  order already in the target state and publishes nothing). Stock is taken with one conditional
  `UPDATE … WHERE OnHand >= @quantity`. Plus `GET /api/sales-orders` (paged via `PagedList`),
  `GET /api/items`, `POST /api/items/{sku}/restock`.
- Adapter: three handlers calling `ErrorModeGuard.ThrowIfEnabledAsync` first, new `IErpApiClient`
  methods, entries in `AdapterMcp/ErpAdapterSystem.cs` and the call-log key extractor in
  `ErpAdapterMcp.cs`.

### 3. Process manager (`samples/CrmErpDemo/OrderProcess`, new) and AppHost

- Worker project modelled on `RegionalHub` (subscriber, receiver, deferred processor), plus the
  outbox registration from `Erp.Api/Program.cs:49-73` on topic `OrderProcessEndpoint`.
- `Workflow/OrderWorkflow.cs` (state, pure transition methods, `MessageIdFor`),
  `Workflow/OrderWorkflowStore.cs` (`ExecuteTransitionAsync`: the `OutboxScope` pattern + processed
  check + `rowversion` save with retry), `OrderProcessDbContext.cs`, six handlers.
- Schema: `CreateTablesAsync` gated on table existence, as `Crm.Api/Program.cs:94-155` does
  (`EnsureCreated` is a no-op on Aspire's pre-created database).
- `CrmErpDemo.AppHost/Program.cs`: `orders` database in both branches (Basic SKU in Azure),
  `order-process` via `ConnectToNimBus(...)`, one replica in Azure, the 10 s outbox polling
  override, the App Insights list. Add the project to `src/NimBus.slnx`.

### 4. CRM (`Crm.Api`, `Crm.Adapter`)

- `Order` entity + DDL block, covering index, audit switch, data reset.
- `Endpoints/OrderEndpoints.cs`: `GET /api/orders` (paged), `GET /{id}`, `POST /` (saves, then
  publishes `CrmOrderPlaced` directly, as accounts do), adapter-facing `PUT /{id}/status` (no
  publish), `GET /api/products`.
- Adapter: `OrderStatusChangedHandler`, `ICrmApiClient.SetOrderStatusAsync`, entries in
  `AdapterMcp/CrmAdapterSystem.cs` and the key extractor in `CrmAdapterMcp.cs`.

### 5. Web apps (`Crm.Web`, `Erp.Web`)

- crm-web: Orders list (3 s poll, status chip), New order form (account, product, quantity), order
  view; route + site-map entry; types and calls in `src/api.ts`.
- erp-web: Sales orders list and Items list with a Restock button; routes + nav entries.
- A new icon goes into both copies of `components/shell/icons.tsx`, which must stay identical.
  Existing routes and the button names the demo film relies on stay unchanged.

### 6. Simulated traffic

- `TrafficActionKind.OrderPlace` (crm-api) and `ItemRestock` (erp-api) with small weights in the
  Everyday mix only. Replace the catch-all `_ =>` arm in `CrmTrafficActions`/`ErpTrafficActions`
  with explicit arms that throw on an unknown kind (today a new kind would silently delete a
  contact).

### 7. Tests (written first, RED then GREEN)

In `tests/CrmErpDemo.AppHost.Tests` (add a reference to `OrderProcess`):

- Workflow transitions: each inbound message → new status + outgoing message ids; a repeated
  `MessageId` emits nothing; a message the status does not permit throws; a version conflict
  reloads and rechecks.
- Extend the existing data-driven tests: `ErpAdapterMcpTests`, `CrmAdapterMcpTests`,
  `ListSortIndexTests`, `TrafficActionsTests`, `TrafficGeneratorTests`, `CommandCatalogTests` (each
  new command has exactly `ErpEndpoint` as consumer). Fix any forwarder-set assertion in
  `RegionalHubRoutingTests` that the new CRM-topic forwarder changes.
- e2e `samples/CrmErpDemo/e2e/tests/22-order-process.spec.ts` (API-level, like the others): order
  invoiced; out of stock → Rejected; customer on credit hold → Cancelled and stock restored; error
  mode fails `ReserveOrderStock`, resubmit completes the order. New helper methods in
  `helpers/crm-api-client.ts` and `erp-api-client.ts`; add the row to `e2e/README.md`.

### 8. Docs (all hand-maintained)

- `samples/CrmErpDemo/README.md`: showcase bullet, Domains table, a new "Showcase: Order process"
  section (diagram, manual smoke flow, automated coverage), both Mermaid diagrams, repo layout, web
  apps paragraph, files table; remove Sales Orders from "Suggested v2 domains" and "Out of scope".
- `docs/reference-implementation.md`, `site/reference-implementation.html` and
  `docs/images/crmerp-reference-architecture.svg` (kept in step with each other): component, flow,
  event-routes rows, the `orders` database.
- `site/crmerp-topology.html`: the new topic and its forwarders, and the hard-coded rule counts.
- `docs/orchestration.md` and `docs/adr/009-…md`: replace the "planned" sample reference with a
  link to `samples/CrmErpDemo/OrderProcess`, and say it has no deadlines.
- `Crm.Adapter/docs` and `Erp.Adapter.Functions/docs` (`TDD.md`, `events.md`): add the new consumed
  and published messages. Their existing gaps stay as they are.

## Check before relying on it

- What `PublishFromContext` sets for session id and correlation (`tests/NimBus.SDK.Tests/WorkflowPublishingTests.cs`).
- That the `OrderProcess` subscriber reads ERP's binary CloudEvents the way `Crm.Adapter` does.
- That `PartnerPortal`, whose capture subscription receives every ERP event, ignores unknown types.
- Whether `LoadTestProfile` needs an entry for the new worker.

## Verification

1. `dotnet build src/NimBus.slnx -c Release`, then `dotnet test src/NimBus.slnx -c Release --no-build`
   (includes `CrmErpDemo.AppHost.Tests`, which must pass before the first push).
2. `npm run build` in `Crm.Web` and `Erp.Web`.
3. Run the stack (`aspire start --apphost samples/CrmErpDemo/CrmErpDemo.AppHost --isolated`) and
   walk the three outcomes in the browser: invoiced, out of stock, credit hold. Confirm in nimbus-ops
   that one `OrderId` session shows the messages in order on each endpoint, and that a failed
   `ReserveOrderStock` resubmits to completion. Screenshot crm-web Orders with neutral demo data for
   the PR.
4. e2e: `npm run typecheck`, the new spec, then one full `npm run test:live`.
5. `npm --prefix website ci`, `npm --prefix website run build`, `npm --prefix website test`.

## Not done

- No Azure deploy. The new container app and database need a full `aspire deploy` (hand-set
  environment variables are lost on one) and a provisioner job run; that stays yours to start.
- No deadlines or timeouts in the process manager, no multi-line orders, no product sync events.
- The demo film and `e2e/test-coverage.html` are not re-recorded.
- With 10 s outbox polling in Azure, an order takes up to about 50 s end to end there; locally a
  few seconds.
