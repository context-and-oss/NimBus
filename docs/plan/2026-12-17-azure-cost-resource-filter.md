# Plan — Azure Cost Resource Filter

Branch: `feat/azure-cost-resource-filter`
Related spec: [docs/spec/055-azure-cost-visibility/spec.md](../spec/055-azure-cost-visibility/spec.md)

## Problem

Azure Cost visibility queries spend at the resource group scope. When NimBus shares a resource group with unrelated workloads (such as Azure Synapse Analytics in `rg-dataplatform-test`), those resources inflate month-to-date totals, 30-day totals, daily spend charts, service breakdowns, and cost per 1M handled messages.

## Design Decisions

1. **Shared persistence in the NimBus store:** Site Owners configure the resource filter interactively on `/Cost`, and the selection is persisted via `IEndpointMetadataStore` (Cosmos DB settings container, SQL Server table `0038_AzureCostSettings.sql`, and `InMemoryMessageStore`) so all Site Owners share the same NimBus-scoped view.
2. **Exclude-list model:** All resources in the resource group are included by default. Site Owners uncheck unrelated resources to add their ARM resource IDs to `ExcludedResourceIds`. Newly added NimBus resources appear automatically.
3. **Exact filtered recalculation without extra ARM calls:** `AzureCostClient` already queries `Daily × [ResourceId, ServiceName]` in a single ARM call. Retaining those daily per-resource entries in the cached snapshot allows `AzureCostSnapshotService` to recompute `MonthToDate`, `Last30DaysTotal`, `DailySeries`, `ByService`, `ByResource` (with `MonthToDate`, `Last30Days`, and `Excluded`), and `CostPerMillionMessages` (28-day settled window) exactly on every filter read or update — with zero additional ARM requests and without touching the 15-minute refresh cooldown.
4. **Forecast when filtered:** When `ExcludedResourceIds` is non-empty, `ForecastMonthEnd` is returned as `null` and the UI displays `—` with `"Unavailable when filtered"` rather than making extra ARM `/forecast` requests.

## Workstreams

### 1. Storage Contracts & Providers
- `src/NimBus.MessageStore.Abstractions/States/AzureCostSettings.cs`: singleton record (`Id = "AzureCostSettings"`, `List<string> ExcludedResourceIds`).
- `src/NimBus.MessageStore.Abstractions/IEndpointMetadataStore.cs`: add `GetAzureCostSettings()` and `SetAzureCostSettings(AzureCostSettings settings)`.
- `src/NimBus.MessageStore.SqlServer/`:
  - Add `Schema/0038_AzureCostSettings.sql` (`AzureCostSettings` table mirroring `0022_AuditSettings.sql`).
  - Implement `GetAzureCostSettings` / `SetAzureCostSettings` in `SqlServerEndpointMetadataStore` and forward in `SqlServerMessageStore`.
- `src/NimBus.MessageStore.CosmosDb/`:
  - Implement `GetAzureCostSettings` / `SetAzureCostSettings` in `CosmosDbEndpointMetadataStore` (existing settings container) and forward in `CosmosDbClient`.
- `src/NimBus.Testing/Conformance/`:
  - Implement in `InMemoryMessageStore`.
  - Add round-trip & replacement tests to `EndpointMetadataStoreConformanceTests`.
- Update any test fakes implementing `IEndpointMetadataStore` directly.

### 2. Backend Cost Projection & Filter API (`src/NimBus.WebApp`)
- `Services/AzureCost/AzureCostModels.cs`:
  - Add `AzureCostUsageEntry(DateOnly Date, string ResourceId, string ServiceName, decimal Amount)`.
  - Add `MonthToDate` and `Excluded` to `AzureCostResourceItem`.
  - Add `UsageEntries` (and `UtcToday`) to `AzureCostFetchResult` (defaulted for backwards compatibility in tests).
  - Add `ExcludedResourceIds` to `AzureCostSnapshot`.
- `Services/AzureCost/AzureCostClient.cs`:
  - Retain per-(Date, ResourceId, ServiceName) aggregated usage entries in `AzureCostFetchResult` alongside the unfiltered summary fields.
- `Services/AzureCost/IAzureCostSnapshotService.cs` & `AzureCostSnapshotService.cs`:
  - Inject optional `IEndpointMetadataStore?` (wired by DI in WebApp).
  - Cache the raw fetched cost data (usage entries, unfiltered forecast, handled message metrics, snapshot timestamps) for the existing 6-hour TTL, and read `AzureCostSettings` with a short (30s) TTL cache (invalidated immediately on save) so scaled-out instances converge quickly without extra ARM calls.
  - Project filtered `AzureCostSnapshot` deterministically:
    - Exclude matching resource IDs (case-insensitive) from `MonthToDate`, `Last30DaysTotal`, `SettledWindowCost`, `DailySeries`, `ByService`, and `CostPerMillionMessages`.
    - Return `ForecastMonthEnd = null` when `ExcludedResourceIds` is non-empty.
    - Include all discovered resources in `ByResource` with `MonthToDate`, `Last30Days`, and `Excluded = true|false`, sorted with included resources first (by 30d spend desc), then excluded resources (by 30d spend desc).
    - Keep `HasData = true` even if every resource is excluded so the UI distinguishes "filtered everything out" from "no billing data yet".
  - Add `SetExcludedResourcesAsync(IReadOnlyCollection<string> excludedResourceIds, CancellationToken cancellationToken)`: validates & normalizes input (max 500 entries, max 1024 chars each, no control characters), persists to `IEndpointMetadataStore`, updates the filter cache, logs via `[LoggerMessage]`, and returns the freshly projected `AzureCostSnapshot`.
- OpenAPI & Controller:
  - Update `src/NimBus.WebApp/api-spec.yaml`:
    - Add `monthToDate` and `excluded` to `AzureCostResourceItem`.
    - Add `excludedResourceIds` to `AzureCostSummary`.
    - Add `AzureCostFilterUpdate` schema (`excludedResourceIds: string[]`).
    - Add `PUT /api/v1/admin/cost/filter` (`put-admin-cost-filter`, tag `Cost`, Site Owner only, CSRF-protected via `[AutoValidateAntiforgeryToken]`, Admin rate-limit policy).
  - Update `Controllers/ApiContract/CostImplementation.cs` to map the new fields and implement `PutAdminCostFilterAsync` (enforcing `IsSiteOwnerAsync()` and returning `400 BadRequest` on invalid payloads).
  - Rebuild WebApp (with SPA/NSwag enabled) to regenerate `Controllers/ApiContract.g.cs` and `ClientApp/src/api-client/index.ts`.

### 3. Frontend UI (`src/NimBus.WebApp/ClientApp`)
- Update `src/pages/cost.tsx`:
  - Add a **Filter resources** button in the header bar (showing active exclusion count when filtered) that opens a `SidePanel` resource picker:
    - Search input (filters by resource name, ARM type, or Azure service).
    - Quick-toggle service chips (one click to exclude/include all resources for a service such as `Azure Synapse Analytics`).
    - Checklist of all RG resources showing name, ARM type, service color dot, and 30d spend, plus a section for any saved excluded IDs with no recent 30d spend (so they aren't silently lost).
    - Footer with `"X of Y included"`, **Select all**, **Cancel**, and **Save filter**.
  - Show a compact active-filter banner above the KPI row when resources are excluded (listing excluded count, **"Edit filter"** and **"Show all resources"** buttons; also clearly handling the "all resources excluded" case).
  - Update **Forecasted month-end** tile delta to `"Unavailable when filtered"` when filtered, and **Last 30 days** delta to `"Filtered · X of Y resources"`.
  - In **By resource** table: add an inline include/exclude checkbox column, **Month-to-date** column, and muted styling + `"Excluded"` badge for excluded resources (with `—` share).

### 4. Tests, Docs & Verification
- Backend tests:
  - `EndpointMetadataStoreConformanceTests` (Cosmos/SQL/InMemory).
  - `AzureCostClientTests`: verify daily per-resource usage entries and resource MTD totals.
  - `AzureCostSnapshotServiceTests`: verify excluding resources recalculates MTD, 30d, daily chart, byService, byResource, unit cost; clears forecast; makes zero extra ARM calls; persists & reads filter across calls; handles all-excluded and stale-excluded IDs; validates invalid input.
  - `CostApiTests`: verify `PUT /api/v1/admin/cost/filter` enforces Site Owner, validates input, and returns projected summary.
  - Verify `RateLimitEndpointMetadataTests` (add `PUT api/v1/admin/cost/filter` to must-be-limited list if appropriate) and `SqlServerSchemaScriptNamingTests`.
- Frontend tests:
  - `pages/cost.test.tsx`: test opening Filter resources side panel, searching, toggling by service & individual resource, saving via `putAdminCostFilter`, inline checkbox toggle in By resource table, active filter banner + "Show all resources", and "Unavailable when filtered" forecast caption.
- Docs:
  - Update `docs/webapp-rest-api.md` to document `PUT /api/v1/admin/cost/filter`.
- Verification:
  - `dotnet build src/NimBus.slnx -c Release`
  - `dotnet test src/NimBus.slnx -c Release --no-build`
  - `npm --prefix src/NimBus.WebApp/ClientApp run test:ci`
  - `npm --prefix src/NimBus.WebApp/ClientApp run build`
  - `npm --prefix website run build`
