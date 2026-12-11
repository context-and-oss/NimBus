# Plan — Spec 055: Azure Cost Visibility in the WebApp

Originating spec: [docs/spec/055-azure-cost-visibility/spec.md](../spec/055-azure-cost-visibility/spec.md) (Revision 2).
Visual design: [docs/spec/055-azure-cost-visibility/design.html](../spec/055-azure-cost-visibility/design.html).
Branch: `feat/azure-cost-visibility` (single PR covering Phase 1).

## Workstreams

### 1. Backend — Azure Cost Management Client & Snapshot Service (`src/NimBus.WebApp`)
- Create `Services/AzureCost/`:
  - `AzureCostOptions.cs`: binds `NimBus:AzureCost` (`Enabled`, `SubscriptionId`, `ResourceGroupName`, `CostType`, `CacheTtlHours`), with strict validation (GUID format, Azure RG regex `^[-\w\._\(\)]+$` without trailing period, `CostType` normalization, `CacheTtlHours` clamped `1..24`).
  - `ArmAuthenticationHandler.cs`: `DelegatingHandler` acquiring Entra tokens for `https://management.azure.com/.default` from the existing singleton `TokenCredential` (mirrors `ApplicationInsightsAuthenticationHandler`).
  - `IAzureCostClient.cs` & `AzureCostClient.cs`: typed `HttpClient` pinned to `https://management.azure.com` (15s per-call timeout). Runs Query 1 (`Daily × ServiceName`, `PreTaxCost`, 30–31 UTC days), Query 2 (`None × ResourceId + ServiceName`, trailing 30 days), and Query 3 (best-effort `Daily` forecast, skipped on the last UTC day of the month). Follows `nextLink` (re-POSTing the same body, strictly HTTPS + `management.azure.com`, max 5 pages, setting `truncated = true` if more pages remain). Maps ARM `error.code` + HTTP status (`401 RBACAccessDenied`/`403`, `AccountCostDisabled`/CSP, `MissingSubscriptionRegistration`, `429` with `x-ms-ratelimit-microsoft.costmanagement-*-retry-after` and `Retry-After`, transient `5xx`/timeouts, mixed currency). Maps Azure `ServiceName` to stable category IDs (`service_bus`, `database`, `compute`, `observability`, `networking_security`, `storage`, `other`).
  - `IAzureCostSnapshotService.cs` & `AzureCostSnapshotService.cs`: dedicated singleton with injectable `TimeProvider`, single-flight fetch detached from caller `RequestAborted` (45s internal timeout CTS), variable TTL/backoff (`CacheTtlHours` for `ok`, `15m` for `forbidden`, `60m` for `cost_disabled`/`provider_not_registered`, `5–60m` for `throttled`, `5m` for transient `error`), bounded `48h` stale fallback on transient/`429` failures, and atomic `15m` manual-refresh cooldown respecting any longer active backoff. Computes `costPerMillionMessages` over the 28-day settled UTC window (`[utcToday - 30d, utcToday - 2d)`) using `IMetricsStore.GetEndpointMetrics` (`Handled` summed as `long`, suppressed below `50,000` or when SQL retention `< 30` days).
  - `AzureCostServiceCollectionExtensions.cs`: registers options, `TimeProvider.System` (via `TryAddSingleton`), typed `IAzureCostClient` + `ArmAuthenticationHandler`, and `IAzureCostSnapshotService`. Wired in `Startup.Observability.cs`.
- OpenAPI & Controller wiring:
  - Add `/api/v1/admin/cost/status`, `/api/v1/admin/cost/summary`, and `/api/v1/admin/cost/refresh` under tag `Cost` in `src/NimBus.WebApp/api-spec.yaml` (NSwag regenerates `Controllers/ApiContract.g.cs` and `ClientApp/src/api-client/index.ts`).
  - Implement `Controllers/ApiContract/CostImplementation.cs` (`ICostApiController`) enforcing `IsSiteOwnerAsync()` (`AccessRole.Owner`) on all three actions and returning `409 Conflict` with `nextRefreshAllowedAtUtc` on cooldown.
  - Add `[ApiVersionAliases]` for `CostApiController` in `Controllers/ApiVersionAliases.cs`.
  - Add `[AutoValidateAntiforgeryToken]` in `Controllers/CostApiController.Antiforgery.cs`.
  - Register `typeof(CostApiController)` under `RateLimitPolicyNames.Admin` in `RateLimiting/RateLimitPoliciesConvention.cs`.
  - Register `ICostApiController` in `Startup.Web.cs`.

### 2. Frontend — `/Cost` Page, Sidebar & Command Palette (`src/NimBus.WebApp/ClientApp`)
- Add `hooks/use-cost-status.ts` (fetches `GET /api/v1/admin/cost/status` once on mount when `canManageSite` is true; no polling).
- Wire **Cost** under Manage in `components/sidebar.tsx` (visible only when `canManageSite && status.enabled`).
- Register lazy `/Cost` route in `app.tsx`, breadcrumb in `components/topbar.tsx`, and optional Site-Owner entry in `components/command-palette/manage-results.ts` / `use-palette-search.ts`.
- Create `pages/cost.tsx` (plus focused subcomponents if helpful):
  - Non-owners and disabled deployments render `NotFoundPage` (matching `pages/simulate.tsx`).
  - Displays header with scope badge, pre-tax/lag/per-instance cache caption, Refresh button (with cooldown countdown), conditional stale/truncated banners, 4 KPI `StatTile`s, 30-day Recharts stacked bar chart by component category, service/resource toggle breakdown table, and clean non-ok states (`forbidden`, `cost_disabled`, `provider_not_registered`, `not_configured`, `throttled`, `error`, `hasData: false`).

### 3. Deployment — Bicep, `nb` CLI & Pipelines
- `deploy/bicep/templates/roleAssignments.bicep`: add `grantCostManagementReader` (`bool = false`) assigning built-in **Cost Management Reader** (`72fafb9e-0641-4937-9268-a91bfd8191a3`) scoped to `resourceGroup()`.
- `deploy/bicep/deploy.webapp.bicep`: add tri-state `costVisibility` (`''` | `'on'` | `'off'`); `'on'` owns `NimBus__AzureCost__Enabled='true'`, `SubscriptionId`, `ResourceGroupName` and grants RBAC; `'off'` owns `NimBus__AzureCost__Enabled='false'`; `''` preserves out-of-band settings. Update `deploy/bicep/parameters/deploy.webapp.example.bicepparam`.
- `src/NimBus.CommandLine/`:
  - Add `--cost-visibility <on|off>` option (`CostVisibilitySelection.cs`) on `nb infra apply` and `nb setup`.
  - Pass `costVisibility=on|off` to `deploy.webapp.bicep` in `InfrastructureDeployer.cs`.
  - On `--cost-visibility off`, delete the WebApp managed identity's `Cost Management Reader` role assignment on the resource group.
- `pipelines/azure-pipelines-deploy.yml` and `.github/workflows/deploy.yml`: pass through optional `costVisibility` / `cost-visibility` input.

### 4. Documentation & Tests
- Update `docs/azure-requirements.md`, `docs/deployment.md`, `docs/cli.md`, `docs/private-networking.md`, and `docs/webapp-rest-api.md`.
- Add backend tests in `tests/NimBus.WebApp.Tests/AzureCost/`:
  - `AzureCostOptionsTests.cs`
  - `AzureCostClientTests.cs` (bounded queries, pagination + truncation + off-host rejection, forecast + last-day-of-month, error.code mapping, QPU retry-after headers, currency mismatch, empty rows)
  - `AzureCostSnapshotServiceTests.cs` (6h TTL with fake `TimeProvider`, single-flight + detached cancellation, 48h stale fallback, negative/backoff caching, 15m cooldown + active 429 backoff respect, 28d settled unit cost + 50k floor + retention suppression + `long` sum)
  - `CostApiTests.cs` (Site Owner vs Reader/Contributor/Endpoint Owner/Agent key/Dashboard token/Anonymous, CSRF, `409` cooldown)
- Verify `RateLimitEndpointMetadataTests` and `ApiVersionAliasTests` pass.
- Add frontend Vitest suites: `pages/cost.test.tsx` and `components/sidebar.cost.test.tsx`.
- Add CLI tests in `tests/NimBus.CommandLine.Tests/` for `--cost-visibility` parsing, Bicep argument passing, and `off` role cleanup.

### 5. Verification & PR
- `dotnet build src/NimBus.slnx -c Release` and `dotnet test src/NimBus.slnx -c Release --no-build`
- `npm --prefix src/NimBus.WebApp/ClientApp run test:ci` and `npm --prefix src/NimBus.WebApp/ClientApp run build`
- `npm --prefix website run build` (verify docs links/sidebar)
- `az bicep build` on modified Bicep templates (if `az` / `bicep` available)
- Capture screenshots of `/Cost` states (happy path, resource toggle, stale/error states) using neutral demo data into scratch directory, inspect visually, and attach/reference in PR description.
- Commit cleanly with Conventional Commits, push `feat/azure-cost-visibility`, and open a GitHub PR targeting `master`.
