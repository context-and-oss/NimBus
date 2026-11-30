# Adapter MCP server for the CRM adapter (NimBus, samples/CrmErpDemo)

## Context

The ops agent reads a failed message's system only through that endpoint's adapter MCP server, at the
address and with the record bindings set on the endpoint's Ownership tab. In CrmErpDemo only
`erp-adapter` serves one (`/api/mcp`), so failures on **CrmEndpoint** (ERP customer and contact events,
partner leads) get no CRM data: no record, no last call, no mapping, no health. This adds the same
read-only server to `crm-adapter`, at `/mcp`, so an agent working a CrmEndpoint failure can see what CRM
holds. Nothing changes in the ops agent: it reads whatever address NimBus returns, with the same
`Adapter.Read` role on the same Entra adapter registration.

## What CRM serves

| Entity | Key | Bound by (payload path) | Record from |
|---|---|---|---|
| `account` | ERP customer id | `ErpCustomerCreated`, `ErpCustomerUpdated`, `ErpCustomerDeleted`: `$.ErpCustomerId` | new `GET /api/accounts/external/{erpCustomerId}` on crm-api |
| `contact` | contact id | `ErpContactCreated/Updated/Deleted`: `$.ContactId`; `PartnerLeadSubmitted`: `$.LeadId` (the lead becomes the contact with that id) | existing `GET /api/contacts/{id}` |

Records are typed classes in the adapter with NimBus's `[Sensitive]` markers, masked as on the events:
account `TaxId` PartialReveal 4; contact `Email` Hash, `Phone` PartialReveal 3.

Limitation to document: a CRM-originated `ErpCustomerCreated` (the round-trip ack) calls
`POST /api/accounts/{crmAccountId}/link-erp`, keyed by the CRM account id, so that call is not in the
`account` call log keyed by ERP id. The record read still answers (not found = not linked yet).

## Changes

1. **crm-api** `Crm.Api/Endpoints/ErpIntegrationEndpoints.cs`: `GET /api/accounts/external/{erpCustomerId:guid}`
   returns the account whose `ErpCustomerId` matches (deleted ones too, with `IsDeleted`), 404 otherwise.
   Mirrors erp-api's `GET /api/customers/by-crm/{id}` (`Erp.Api/Endpoints/CustomerEndpoints.cs:85`).
2. **Crm.Adapter becomes a web host** (`Crm.Adapter.csproj`: `Microsoft.NET.Sdk.Web`; `Program.cs`:
   `WebApplication.CreateBuilder`, `app.Run()`). Everything else in Program.cs stays as it is.
3. **New `Crm.Adapter/AdapterMcp/`**, mirroring `Erp.Adapter.Functions/AdapterMcp/`:
   - `CrmAdapterSystem : IAdapterSystem` (`src/NimBus.Adapter.Mcp/IAdapterSystem.cs`): entities `account`,
     `contact`; `GetRecordAsync` through new read methods on `ICrmApiClient`; mappings for the seven event
     types the handlers take (`Crm.Adapter/Handlers/*`), with settings (keys, origin rule, upsert routes,
     inbox dedup, circuit breaker); health from crm-api's `/api/admin/error-mode` (reachable unless the
     outage toggle is on; a probe that fails says why, kind only, as `ServiceModeClient.ProbeAsync` does).
   - `CrmAdapterMcp`: `AddServer` only when `AdapterMcp:TenantId` and `:Audience` are set (copy of
     `ErpAdapterMcp.AddServer`), and the key extractors for the call log.
   - `CrmAccountRecord`, `CrmContactRecord` with the `[Sensitive]` markers.
4. **Call log** on the `ICrmApiClient` registration: `.AddAdapterCallLog("account", …)` for
   `/api/accounts/external/{id}[/deleted]` and `.AddAdapterCallLog("contact", …)` for
   `/api/contacts/upsert/{id}` and `/api/contacts/{id}/deleted`. Added **before**
   `CrmOutageSimulationHandler`, so the log sees the outage's synthetic 503s.
5. **Map** `app.MapAdapterMcp("/mcp")` (`AdapterMcpServiceCollectionExtensions.MapAdapterMcp`) only when
   the server is registered; without it `/mcp` is 404, as erp-adapter's.
6. **AppHost** `CrmErpDemo.AppHost/Program.cs`: crm-adapter gets `.WithHttpEndpoint(name: "http")` and
   `.WithExternalHttpEndpoints()`; the `adapter-tenant-id` / `adapter-audience` / `adapter-app-id-uri`
   block (lines ~389-400) applies to both adapters.
7. **Tests** in `tests/CrmErpDemo.AppHost.Tests` (add `Crm.Adapter` reference, alias `CrmAdapter`):
   `CrmAdapterMcpTests` mirroring `ErpAdapterMcpTests` (record by key, not found, non-guid key reaches
   nothing, masking, a mapping for every handled event type with real property paths, health states,
   call-log key extraction incl. the outage 503); the AppHost tests extended to crm-adapter (external,
   no MCP settings without parameters, tenant and audience with them); a crm-api test for the new route.
   Write the tests first and see them fail.
8. **Docs**: README "Showcase: Adapter MCP server" covers both adapters (CRM tools table, Ownership
   settings for **CrmEndpoint**: address `https://<crm-adapter fqdn>/mcp`, the bindings above), and the
   public-apps line (~409) lists crm-adapter. `docs/adapter-mcp.md` names both samples.

## Verification

- `dotnet build src/NimBus.slnx -c Release` and `dotnet test src/NimBus.slnx -c Release --no-build`
  (what CI runs), the new tests red before and green after.
- `npm --prefix website ci && npm --prefix website run build` if a docs page changes.
- Local run (`aspire run` of CrmErpDemo): crm-adapter still consumes CrmEndpoint and partner leads, the
  e2e circuit-breaker timing is unchanged, `/mcp` answers 404 without the parameters.
- If you want it in Azure: a deploy with the adapter parameters, the Ownership settings on CrmEndpoint,
  then a failed `ErpCustomerUpdated` read by the ops agent shows `recordRead` with `found` in the case
  history.
