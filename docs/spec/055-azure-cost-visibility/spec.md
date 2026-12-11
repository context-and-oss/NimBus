# Spec 055 — Azure cost visibility in the WebApp

Status: **proposed — Revision 2** (2026-12-11, incorporating Claude cross-model review). Target: a 5.x minor.
Baseline: master `7a07d966`.
Visual walkthrough: [design.html](design.html).
Scope: an optional Azure Cost Management client and dedicated 6-hour single-flight snapshot service
in the WebApp; Site-Owner-only `/api/v1/admin/cost/*` endpoints; a gated `/Cost` page under Manage;
a tri-state Bicep parameter (`costVisibility`: `''` | `'on'` | `'off'`) and resource-group-scoped
RBAC assignment in `deploy.webapp.bicep` / `roleAssignments.bicep`; matching CLI and pipeline
wiring (`nb infra apply`, `nb setup`, GitHub Actions, Azure Pipelines); and documentation.
Unchanged: all library packages (`NimBus.Core`, `NimBus.MessageStore.Abstractions`, etc.), the
Resolver, the message flow, the message store schemas (no SQL migrations or Cosmos containers),
audit enum types, and the MCP server.

## 1. Summary

Operators and platform owners running NimBus on Azure currently have to leave the WebApp and open
Azure Cost Management in the Azure Portal to see what their NimBus deployment costs—and the portal
cannot relate Azure spend to NimBus message volume.

This spec adds **optional Azure cost visibility** to `NimBus.WebApp`:

- **Opt-in and reversible (off by default).** When not enabled, the WebApp makes no Azure Cost
  Management calls, deployment templates assign no billing role, and the UI hides all cost
  navigation and views. Turning it back off via Bicep / `nb` explicitly disables the setting and
  removes the role assignment.
- **Site Owner only.** Every API route enforces `AccessRole.Owner` on the site scope
  (`IsSiteOwnerAsync()`). Non-owners, endpoint-only Owners, agent API keys, dashboard tokens and
  anonymous callers never see cost data.
- **6-hour server-side cache.** Azure Cost Management throttles on a QPU budget while billing data
  itself lags by 8–24 hours. A dedicated singleton snapshot service caches results for 6 hours with
  single-flight coalescing, bounded stale fallback, and rate-limit-aware backoff.
- **Graceful degradation.** Subscriptions that disable cost visibility (partner-managed CSP, EA
  with cost view disabled), missing RBAC grants, unregistered providers, or temporary throttling
  degrade cleanly to fixed explanatory states without affecting WebApp startup or operations.

## 2. Current state

| Aspect | Today (`7a07d966`) |
|---|---|
| WebApp Azure identity | System-Assigned Managed Identity (`deploy/bicep/templates/webApp.bicep:46-48`) |
| Credential registration | Singleton `TokenCredential` (`DefaultAzureCredential`) registered in `src/NimBus.WebApp/Startup.Observability.cs:31` |
| Existing Azure REST pattern | Typed `HttpClient` + `DelegatingHandler` acquiring Entra bearer tokens via `TokenCredential` (`ApplicationInsightsAuthenticationHandler.cs`) |
| RBAC assignments | Scoped per feature in `deploy/bicep/templates/roleAssignments.bicep` (Service Bus Data Owner, Cosmos Data Contributor/Operator, App Insights Reader, Log Analytics Reader) |
| Site Owner gating | Server: `IsSiteOwnerAsync()` (`_authorizationService.HasRoleAsync(AccessRole.Owner)`) on `/api/v1/admin/*`; UI: `canManageSite` + optional feature check in `src/NimBus.WebApp/ClientApp/src/components/sidebar.tsx:336-360`; non-owners hitting `/Simulate` directly get `NotFoundPage` (`pages/simulate.tsx:29`) |
| Admin rate limiting | Controller-matched in `src/NimBus.WebApp/RateLimiting/RateLimitPoliciesConvention.cs:71-76`, guarded in both directions by `RateLimitEndpointMetadataTests` |
| CSRF protection | Generated controllers under `NimBus.WebApp.ManagementApi` are covered automatically by `CookieAntiforgeryConvention.cs:36` |
| App settings preservation | `deploy/bicep/deploy.webapp.bicep:455` preserves `NimBus__*` keys not owned by `templateManagedKeys`; tri-state opt-in pattern already exists for `monitorAlerts` (`deploy.webapp.bicep:157-162`) |
| Resource tagging in Bicep | `nimbus-deployment` tag is set only on private endpoints, Private DNS zones and Key Vault (it also acts as the rollback-cleanup ownership marker in `PrivateNetworkCleanup.cs:50-58`); not set on Log Analytics, Service Bus, SQL/Cosmos, Functions or App Service Plans |
| Message volume metrics | `IMetricsStore.GetEndpointMetrics(from, to)` aggregates `EventRequest` (`Published`), `ResolutionResponse` (`Handled`), and `ErrorResponse` (`Failed`) rows from the `Messages` table (`SqlServerMetricsStore.cs:41-81`) |
| Outbound VNet routing | WebApp joins a VNet with `outboundVnetRouting.allTraffic = true` in private mode **and** in public mode when a provisioned Azure SQL server is used (`deploy/bicep/deploy.webapp.bicep:113-116`, `templates/webApp.bicep:35-40`) |

## 3. Goals

1. A **Site Owner** of an opted-in deployment can view pre-tax month-to-date cost, best-effort
   forecasted month-end cost, trailing 30-day spend, daily spend trend by component category, and
   per-service / per-resource breakdown in the WebApp.
2. When sufficient settled message volume is available, the view pairs settled Azure spend with
   settled NimBus message volume over the same complete UTC days to show **estimated pre-tax cost
   per 1M handled messages**.
3. The feature is **strictly optional and reversible** (off by default): local development, Aspire
   AppHost, non-Azure hosts, and non-opted-in Azure deployments incur zero ARM calls, zero new RBAC
   roles, and zero UI clutter.
4. Access is strictly restricted to **Site Owners** (`AccessRole.Owner` on the site scope) on the
   server, never relying solely on UI hiding.
5. Upstream calls to Azure Cost Management are protected by a **6-hour TTL** dedicated snapshot
   service with single-flight coalescing, bounded stale fallback, and QPU/429 backoff.
6. Zero storage-provider or library-package changes: no SQL migrations, Cosmos containers,
   `IMessageTrackingStore` members, or new `MessageAuditType` values.

## 4. Non-goals

- Real-time or per-message cost attribution. Azure billing data is inherently delayed (8–24 hours)
  and aggregated at the resource/meter level.
- Creating or modifying Azure Budgets, Alerts, or Exports from NimBus.
- Multi-subscription, cross-resource-group, or tag-filtered cost aggregation in Phase 1 (e.g.,
  external SQL servers, shared Log Analytics workspaces in other resource groups, or adapter apps
  in separate resource groups). Shared-RG tag filtering is deferred to Phase 2 alongside uniform
  resource tagging.
- Sovereign Azure cloud endpoints (nothing else in `src/` targets sovereign ARM hosts).
- Exposing cost data over the MCP server, to dashboard tokens, to agent API keys, or to non-Owner
  roles.
- Replacing Azure Cost Management in the Azure Portal for enterprise chargeback or invoice
  reconciliation.

## 5. Design

### 5.1 Configuration

All settings live under `NimBus:AzureCost`:

| Key | Type | Default | Description |
|---|---|---|---|
| `NimBus:AzureCost:Enabled` | `bool` | `false` | Master switch. When `false`, `GET /status` returns `enabled: false`, `GET /summary` returns `status: "disabled"`, the sidebar omits **Cost**, and no ARM call is ever made. |
| `NimBus:AzureCost:SubscriptionId` | `string` | `""` | Azure subscription GUID to query. Required when enabled. |
| `NimBus:AzureCost:ResourceGroupName` | `string` | `""` | Resource group name to query. Required when enabled. |
| `NimBus:AzureCost:CostType` | `string` | `"ActualCost"` | `ActualCost` or `AmortizedCost` (for EA/MCA reservations and savings plans). |
| `NimBus:AzureCost:CacheTtlHours` | `int` | `6` | Cache lifetime for successful snapshots, in hours. Clamped to `1..24`; defaults to `6`. |

The ARM host is fixed to `https://management.azure.com` (not configurable, avoiding an open token
destination for a managed identity that also holds Cosmos DB Operator).

**Validation:**
- `SubscriptionId` must parse with `Guid.TryParseExact(..., "D", ...)`.
- `ResourceGroupName` must match Azure's naming rule (`^[-\w\._\(\)]+$`, 1–90 chars, no trailing
  period) and is URL-escaped with `Uri.EscapeDataString` when building the scope path.
- `CostType` must be `"ActualCost"` or `"AmortizedCost"` (invalid values fall back to
  `"ActualCost"` with a startup warning).
- If `Enabled` is `true` but `SubscriptionId` or `ResourceGroupName` is missing/invalid, the WebApp
  still starts cleanly and returns `status: "not_configured"` on `/api/v1/admin/cost/summary`
  (logging one warning at startup).

### 5.2 Azure Cost Management integration

The WebApp uses a dedicated typed `HttpClient` (`IAzureCostClient` / `AzureCostClient`) with an
`ArmAuthenticationHandler` delegating handler that acquires Entra bearer tokens for
`https://management.azure.com/.default` from the existing singleton `TokenCredential`.

#### Scope URL

```text
https://management.azure.com/subscriptions/{subscriptionId}/resourceGroups/{escapedRgName}/providers/Microsoft.CostManagement
```

#### Bounded query strategy (avoids throttling & high-cardinality pagination)

Azure Cost Management enforces tight per-entity (`x-ms-ratelimit-remaining-microsoft.costmanagement-entity-requests`)
and per-clienttype (`x-ms-ratelimit-remaining-microsoft.costmanagement-clienttype-requests`) rate
limits. Requests without a `ClientType` HTTP header fall into a tiny shared default bucket (~1–2
requests) and throttle immediately on back-to-back calls. Therefore, every ARM request sets
`ClientType: NimBus-WebApp`, and a refresh runs **one combined usage query** plus **one best-effort
forecast query**:

1. **Query 1 — Combined daily usage & resource/service breakdown (required):**
   - `POST {scope}/query?api-version=2023-11-01` (with `ClientType: NimBus-WebApp`)
   - `type`: `ActualCost` or `AmortizedCost`
   - `timeframe`: `Custom`, from `min(firstDayOfCurrentUtcMonth, utcToday - 29 days)` `00:00:00Z`
     through `utcToday` `23:59:59Z` (always 30–31 UTC days).
   - `dataset.granularity`: `Daily`
   - `dataset.aggregation`: `{ "totalCost": { "name": "PreTaxCost", "function": "Sum" } }`
   - `dataset.grouping`: `[ { "type": "Dimension", "name": "ResourceId" }, { "type": "Dimension", "name": "ServiceName" } ]`
   - Expected cardinality: ~10–30 resources × 30–31 days (~300–900 rows, well within Azure's
     5,000-row single page). Produces daily stacked series, trailing 30-day total, month-to-date
     total, settled-days total (§5.4), per-service rollups, and trailing-30-day per-resource rollups
     in a single HTTP call, halving `Microsoft.CostManagement/query` entity quota consumption.
   - If `nextLink` is returned on any query, re-POST the **same JSON request body** to `nextLink`,
     enforcing `Uri.Scheme == "https"` and `Uri.Host == "management.azure.com"`, up to a hard cap
     of 5 pages. If `nextLink` remains after page 5, set `truncated: true` on the snapshot rather
     than silently presenting incomplete totals.

2. **Query 2 — Month-end forecast (best-effort):**
   - `POST {scope}/forecast?api-version=2023-11-01`
   - Skipped on the last UTC day of the month (when no remaining forecast days exist; month-end
     forecast equals `monthToDate`).
   - `timeframe`: `Custom`, from `firstDayOfCurrentUtcMonth 00:00:00Z` to
     `lastDayOfCurrentUtcMonth 23:59:59Z`, `granularity`: `Daily`, `includeActualCost: true`,
     `includeFreshPartialCost: false`; sum the returned daily rows.
   - Any non-2xx failure or empty forecast logs at Debug/Information and leaves
     `forecastMonthEnd: null` without failing the snapshot.

- **Timeouts:** 15 seconds per individual ARM HTTP call; overall refresh timeout of 45 seconds
  (bound to an internal `CancellationTokenSource`, never the triggering caller's `RequestAborted`,
  so a single user closing their tab does not cancel a shared single-flight refresh).
- **Currency handling:** All figures are **pre-tax estimates** in the currency reported by Azure
  (note: CSP subscriptions with cost visibility enabled report Azure retail prices rather than
  partner-invoiced amounts). Single currency per resource group is assumed; if rows ever contain
  more than one currency code, fail the parse cleanly with `status: "error"` rather than summing
  mismatched currencies.
- **No data yet:** An empty result set (`rows: []`) is a valid `status: "ok"` snapshot with
  `hasData: false`, zero totals, and `currency: null`.

#### Service-to-category mapping

API contracts use stable lowercase category IDs; the UI maps IDs to display labels and colors:

| Category ID | UI label | Matched Azure `ServiceName` values |
|---|---|---|
| `service_bus` | Service Bus | `Service Bus` |
| `database` | Database | `Azure Cosmos DB`, `SQL Database` |
| `compute` | Compute | `Azure App Service`, `Functions`, `Azure Container Apps`, `Container Instances`, `Azure Kubernetes Service` |
| `observability` | Observability | `Log Analytics`, `Azure Monitor`, `Application Insights` |
| `networking_security` | Networking & Security | `Key Vault`, `Virtual Network`, `Private Link`, `Azure DNS`, `Bandwidth` |
| `storage` | Storage | `Storage`, `Container Registry` |
| `other` | Other | Everything else |

### 5.3 Dedicated 6-hour snapshot service, backoff, and stale fallback

`IStoreResultCache` (`StoreResultCache.cs`) is deliberately **not** used because it fixes TTL
before the outcome is known, evicts failures instead of caching backoff states, uses `MemoryCache`'s
internal clock rather than `TimeProvider`, and queues concurrent `RefreshAsync` calls.

Instead, a dedicated singleton **`AzureCostSnapshotService`** (taking `TimeProvider`) owns the
state machine under a single lock / in-flight `Task`:

- **Single-flight:** Concurrent `GetSummaryAsync` callers share the one in-flight upstream fetch.
  The fetch uses its own timeout `CancellationTokenSource` so one caller disconnecting does not
  abort the shared fetch.
- **Variable TTL by outcome:**

| Outcome | ARM trigger (matched by `error.code`, then HTTP status) | Cache / backoff duration |
|---|---|---|
| `ok` | HTTP `200` (including empty rows with `hasData: false`) | `CacheTtlHours` (default **6 hours**) |
| `forbidden` | `401` (`RBACAccessDenied`, `AuthenticationFailed`) or `403` (`AuthorizationFailed`) | **15 minutes** |
| `cost_disabled` | `400` / `401` / `403` / `422` with `AccountCostDisabled`, CSP / unsupported-offer codes | **60 minutes** |
| `provider_not_registered` | `409` / `400` `MissingSubscriptionRegistration` | **60 minutes** |
| `throttled` | `429` — read `x-ms-ratelimit-microsoft.costmanagement-entity-retry-after`, `...-tenant-retry-after`, `...-clienttype-retry-after`, `...-client-retry-after`, and standard `Retry-After` (take the max) | Parsed header clamped to **5–60 minutes** (default 15m if absent) |
| `error` | Transient `5xx`, timeout, network failure, parse/currency mismatch | **5 minutes** |

- **Bounded stale fallback:** The service retains the last `ok` snapshot alongside its error/backoff
  state. When a refresh fails with `throttled` or `error` and the last `ok` snapshot is **less than
  48 hours old**, the service continues returning that `ok` snapshot with `stale: true` and a fixed
  `staleReason` code (`"throttled"` or `"refresh_failed"`). Once older than 48 hours, or on a
  permission/policy failure (`forbidden`, `cost_disabled`, `provider_not_registered`), the service
  returns the non-ok state instead of stale figures.
- **Manual refresh (`POST /api/v1/admin/cost/refresh`):**
  - Enforces a fixed **15-minute cooldown** measured from the last upstream attempt, checked
    atomically under the service lock so simultaneous clicks never queue a second upstream call.
  - **Respects active backoff:** if an active `429` backoff window expires *later* than the
    15-minute cooldown, `nextRefreshAllowedAtUtc` is the later of the two and manual refresh is
    refused until then.
  - When refused due to cooldown/backoff, returns **`409 Conflict`** (with `nextRefreshAllowedAtUtc`
    in the response) rather than `429`, so clients can distinguish refresh cooldown from the
    ASP.NET Core Admin rate limiter's `429`.
- **Multi-instance deployments:** Each WebApp instance maintains its own in-memory snapshot. In a
  scaled-out deployment, instances may show figures fetched up to 6 hours apart, and a manual
  refresh updates the instance that handles the request. This trade-off avoids any store schema
  changes and is stated in the UI freshness caption.

### 5.4 Cost per 1M handled messages

To provide NimBus-specific insight beyond the Azure Portal, the summary computes
`costPerMillionMessages` over **complete settled UTC days only**, avoiding the 24–48h Azure billing
lag bias where the most recent 1–2 days have full message counts but incomplete cost:

- **Settled window:** `[utcToday - 30 days 00:00:00Z, utcToday - 2 days 00:00:00Z)` (28 complete
  settled UTC days, derived from the same Query 1 daily rows — no extra ARM call).
- **Numerator:** sum of daily pre-tax cost across those 28 complete days.
- **Denominator:** sum of `ResolutionResponse` (`Handled`) counts from
  `IMetricsStore.GetEndpointMetrics(settledFromUtc, settledToUtc)` summed as **`long`** (avoiding
  `int` overflow from `EndpointEventTypeCount.Count`). This counts completed endpoint deliveries
  matching the "Handled" figure on `/Metrics`.
- **Suppression guards (returns `costPerMillionMessages: null` with a `unitCostUnavailableReason`):**
  - `below_volume_floor`: settled handled count `< 50,000` (prevents fixed baseline infrastructure
    costs on idle/dev deployments from showing misleading "$400,000 / 1M" figures).
  - `retention_shorter_than_window`: when SQL retention (`NimBus:Retention`) is configured to fewer
    than 30 days, because deleted history would silently undercount the denominator.
  - `metrics_unavailable`: if reading `IMetricsStore` fails (never fails the cost endpoint itself).

### 5.5 API contract

Added to `src/NimBus.WebApp/api-spec.yaml` under OpenAPI tag **`Cost`** (generating
`CostApiController` / `ICostApiController` in `Controllers/ApiContract.g.cs` and client methods in
`ClientApp/src/api-client/index.ts`):

| Method & path | Auth & middleware | Purpose |
|---|---|---|
| `GET /api/v1/admin/cost/status` | Site Owner (`403` otherwise), Admin rate-limit policy | Returns `{ enabled, configured, cacheTtlHours, resourceGroupName }` without triggering an ARM call. Called once on mount by the sidebar for Site Owners. |
| `GET /api/v1/admin/cost/summary` | Site Owner (`403` otherwise), Admin rate-limit policy | Returns `AzureCostSummary` from the 6-hour snapshot service (triggering a single-flight fetch on cache miss). |
| `POST /api/v1/admin/cost/refresh` | Site Owner (`403` otherwise), Admin rate-limit policy, CSRF-protected (`CookieAntiforgeryConvention`) | Forces an upstream refresh if outside cooldown and any active backoff; returns updated `AzureCostSummary` (`200`) or `409 Conflict` with `{ nextRefreshAllowedAtUtc }`. |

**Rate-limit & security wiring:**
- Register `typeof(CostApiController)` in `RateLimitPoliciesConvention.cs:71-76` under
  `RateLimitPolicyNames.Admin` and update `RateLimitEndpointMetadataTests`.
- Every handler starts with `if (!await IsSiteOwnerAsync()) return new ForbidResult();`.
- Agent API keys (capped below Owner in `EndpointAuthorizationService.cs:196`) and dashboard tokens
  (Monitor feed only) cannot access any `/api/v1/admin/cost/*` route.
- `message` and `staleReason` are **fixed server-defined strings/codes per state** — raw ARM error
  bodies (which often include principal object IDs, tenant IDs, and scope paths) are never returned
  to clients or logged above Debug.
- **Auditing:** Cost endpoints are read-only operational telemetry; no new `MessageAuditType` is
  added (keeping `NimBus.MessageStore.Abstractions` untouched). Authorization denials are logged
  via standard ASP.NET Core / structured logging.

#### `AzureCostSummary` shape

```jsonc
{
  "status": "ok",                      // ok | disabled | not_configured | forbidden | cost_disabled | provider_not_registered | throttled | error
  "message": null,                     // fixed sanitized message for non-ok states
  "hasData": true,                     // false when Azure returns 0 usage rows
  "truncated": false,                  // true if pagination hit the 5-page cap
  "currency": "USD",                   // null when hasData is false
  "costType": "ActualCost",            // ActualCost | AmortizedCost
  "scope": {
    "subscriptionId": "00000000-0000-0000-0000-000000000000",
    "resourceGroupName": "rg-nimbus-prod"
  },
  "fetchedAtUtc": "2026-12-11T08:00:00Z",
  "expiresAtUtc": "2026-12-11T14:00:00Z",
  "nextRefreshAllowedAtUtc": "2026-12-11T08:15:00Z",
  "stale": false,
  "staleReason": null,                 // throttled | refresh_failed | null
  "monthToDate": 142.35,
  "forecastMonthEnd": 398.10,          // null if unavailable
  "last30DaysTotal": 384.90,
  "settledWindowDays": 28,
  "handledMessagesSettledWindow": 12480000,
  "costPerMillionMessages": 28.42,     // null when suppressed
  "unitCostUnavailableReason": null,   // below_volume_floor | retention_shorter_than_window | metrics_unavailable | null
  "dailySeries": [
    {
      "date": "2026-12-10",
      "total": 12.84,
      "byCategory": {
        "service_bus": 4.10,
        "database": 3.55,
        "compute": 2.80,
        "observability": 1.90,
        "networking_security": 0.49
      }
    }
  ],
  "byService": [
    { "serviceName": "Service Bus", "category": "service_bus", "monthToDate": 45.20, "last30Days": 123.00 }
  ],
  "byResource": [
    {
      "resourceId": "/subscriptions/.../providers/Microsoft.ServiceBus/namespaces/sb-nimbus-prod",
      "resourceName": "sb-nimbus-prod",
      "resourceType": "Microsoft.ServiceBus/namespaces",
      "serviceName": "Service Bus",
      "category": "service_bus",
      "last30Days": 123.00
    }
  ]
}
```

### 5.6 WebApp UI

- **Navigation & routing:**
  - Add a **Cost** item under **Manage** in `src/NimBus.WebApp/ClientApp/src/components/sidebar.tsx`
    at route `/Cost`, register the lazy route in `src/NimBus.WebApp/ClientApp/src/app.tsx`, and add
    the entry to the command palette (gated on the same condition).
  - Fetch `GET /api/v1/admin/cost/status` **once** on mount when `canManageSite` is `true` (no
    polling, unlike `/Simulate`). Show the **Cost** link only when `canManageSite && status.enabled`.
  - Non-owners or disabled deployments navigating directly to `/Cost` render `NotFoundPage`
    (matching `pages/simulate.tsx:29`), exposing nothing about whether the feature exists.
- **Page layout (`/Cost`):**
  1. **Header bar:** Resource group scope pill (`rg-nimbus-prod`), caption (*"Pre-tax estimates ·
     Azure billing lags 8–24h · Updated 2h ago · Cached 6h per instance"*), and a **Refresh**
     button (disabled with countdown tooltip until `nextRefreshAllowedAtUtc`).
  2. **Conditional banners:**
     - `stale === true`: warning banner explaining the last refresh failed/was throttled and
       showing the age of the displayed snapshot.
     - `truncated === true`: warning banner noting that results hit the pagination cap and totals
       may be incomplete.
  3. **KPI `StatRow` (`StatTile`):**
     - **Month-to-date (pre-tax)**
     - **Forecasted month-end** (`—` when unavailable)
     - **Last 30 days**
     - **Cost / 1M handled messages** (28d settled window; shows message count sub-caption, or `—`
       with tooltip explaining the suppression reason)
  4. **Daily spend chart:** Stacked Recharts `BarChart` over the trailing 30 days by category
     (`service_bus`, `database`, `compute`, `observability`, `networking_security`, `storage`,
     `other`).
  5. **Breakdown table:** Segmented toggle between **By service** (MTD + 30d + % share) and
     **By resource** (resource name, ARM type, 30d + % share), sorted descending by 30-day spend.
  6. **Non-OK states:** Dedicated clear cards for `forbidden` (with `nb infra apply --cost-visibility on`
     / `az role assignment create` hint), `cost_disabled` (CSP / EA billing policy explanation),
     `provider_not_registered`, `not_configured`, and retryable `throttled` / `error`.

### 5.7 Bicep, CLI & CI/CD deployment

#### Tri-state opt-in (reversible)

Follow the `monitorAlerts` pattern in `deploy/bicep/deploy.webapp.bicep:157-162`:

- `deploy/bicep/deploy.webapp.bicep`:
  ```bicep
  @allowed([
    ''
    'on'
    'off'
  ])
  param costVisibility string = ''
  ```
  - `''` (default): makes no change—new deployments stay off (`NimBus:AzureCost:Enabled` defaults
    to `false`), and existing out-of-band `NimBus__AzureCost__*` settings survive via
    `deploy.webapp.bicep:455`.
  - `'on'`: adds `NimBus__AzureCost__Enabled = 'true'`, `NimBus__AzureCost__SubscriptionId = subscription().subscriptionId`,
    and `NimBus__AzureCost__ResourceGroupName = resourceGroup().name` to `templateManagedKeys`, and
    passes `grantCostManagementReader: true` to `roleAssignments.bicep`.
  - `'off'`: adds `NimBus__AzureCost__Enabled = 'false'` to `templateManagedKeys` (overriding any
    previously preserved `true`) and passes `grantCostManagementReader: false`.

- `deploy/bicep/templates/roleAssignments.bicep`:
  - Add `param grantCostManagementReader bool = false`.
  - Assign **Cost Management Reader** (`72fafb9e-0641-4937-9268-a91bfd8191a3`) scoped to
    `resourceGroup()` when `true`.

- **`nb` CLI & deployment pipelines:**
  - `nb infra apply --cost-visibility <on|off>` (omitted passes `''`): forwards `costVisibility` to
    `deploy.webapp.bicep`. When `--cost-visibility off` is passed, `InfrastructureDeployer` also
    deletes the deterministic `Cost Management Reader` role assignment for the WebApp's managed
    identity on the resource group (since incremental Bicep deployments do not delete omitted role
    assignments).
  - `nb setup` (`src/NimBus.CommandLine/Commands/SetupCommand.cs`): expose the same optional flag.
  - `pipelines/azure-pipelines-deploy.yml` and `.github/workflows/deploy.yml`: pass through the
    optional `costVisibility` parameter (default `''`).

## 6. Outbound networking & VNet egress

The WebApp joins an outbound VNet subnet with `outboundVnetRouting.allTraffic = true`
(`deploy/bicep/templates/webApp.bicep:35-40`) in **both** `networkMode == 'private'` and in public
mode when a provisioned Azure SQL server is used (`deploy/bicep/deploy.webapp.bicep:113-116`).
When cost visibility is enabled in either topology, the firewall must permit outbound HTTPS (443)
to the `AzureResourceManager` service tag (`management.azure.com`), matching
`docs/private-networking.md:78-82`. Deployments using Cosmos DB control-plane administration
already require this rule.

## 7. Alternatives considered

| Alternative | Disposition |
|---|---|
| Show cost as a section on `/Metrics` | Rejected. `/Metrics` is open to all Site Readers and driven by short/custom windows and event-type filters that do not match 24h-lagged daily billing data. A dedicated Site-Owner `/Cost` route under Manage matches `/Simulate` cleanly. |
| Reuse `IStoreResultCache` | Rejected (see §5.3). Fixed-before-outcome TTL, failure eviction, non-injectable clock, and queued refreshes cannot express variable backoff or bounded stale fallback. |
| Persist cost snapshots in SQL / Cosmos | Rejected for Phase 1. Avoids schema migrations, storage interface additions across three providers, decorator forwarding, and conformance tests for data that is already durable in Azure. |
| Pull Azure Retail Prices API and estimate from SKUs | Rejected. Requires maintaining pricing calculators for every SKU, tier, RU consumption and ingestion rate, and misses EA/MCA discounts. |
| Include `TagFilter*` in Phase 1 | Rejected. `nimbus-deployment` tags today exist only on private endpoints, DNS zones and Key Vault (where they act as rollback-cleanup markers), and Azure tag filters are not retroactive. Deferred to Phase 2 alongside uniform tagging. |

## 8. Tests

No test makes a real ARM call; `AzureCostClient` uses an injected `HttpClient` with a stub
`HttpMessageHandler`, and `AzureCostSnapshotService` uses a fake `TimeProvider`.

**Backend (`tests/NimBus.WebApp.Tests`):**
- **Authorization & rate limiting:** Non-owner (Site Reader, Site Contributor, Endpoint Owner,
  anonymous, agent API key, dashboard token) gets `403`/`401` on all three routes; Site Owner
  succeeds. `RateLimitEndpointMetadataTests` verifies `CostApiController` carries
  `RateLimitPolicyNames.Admin`.
- **Opt-in & validation:** `Enabled = false` makes zero HTTP calls and returns `disabled`. Bad
  GUID or invalid RG name returns `not_configured` without issuing HTTP calls.
- **6-hour cache, `TimeProvider` & single-flight:** Calls within 6h hit ARM once; concurrent calls
  share one in-flight fetch; cancelling the first caller's token does not cancel the shared fetch;
  advancing `TimeProvider` past 6h triggers a fresh fetch.
- **Cooldown & 429 backoff:** `POST /refresh` returns `409` with `nextRefreshAllowedAtUtc` during
  the 15-minute cooldown; simultaneous refresh clicks trigger at most one upstream call; an active
  429 backoff longer than 15 minutes is respected by `POST /refresh`.
- **Error mapping & stale fallback:** `401 RBACAccessDenied` and `403` → `forbidden` (15m);
  `AccountCostDisabled` / CSP codes → `cost_disabled` (60m); `MissingSubscriptionRegistration` →
  `provider_not_registered` (60m); `429` parses `x-ms-ratelimit-microsoft.costmanagement-*-retry-after`
  and `Retry-After`; transient `5xx`/timeout serves stale snapshot (< 48h) with `stale: true` and
  returns `error` once > 48h; forecast failure leaves `forecastMonthEnd: null`; last day of month
  skips forecast; mixed currencies return `error`; >5 `nextLink` pages sets `truncated: true`;
  off-host `nextLink` is rejected.
- **Parsing & unit cost:** Daily × service and resource queries roll up accurately; settled 28-day
  window excludes last 2 UTC days; `long` summation avoids overflow; `< 50,000` handled messages
  or short SQL retention suppresses `costPerMillionMessages` with the expected reason.

**Frontend (`src/NimBus.WebApp/ClientApp` Vitest):**
- Sidebar fetches `/cost/status` once for Site Owners (never for non-owners), hides **Cost** when
  disabled or non-owner, shows **Cost** when Site Owner + enabled.
- `/Cost` renders `NotFoundPage` for non-owners and disabled deployments; renders KPI tiles, daily
  stacked chart, service/resource toggle, freshness caption, cooldown state, stale/truncated banners,
  and all non-ok states.

**Bicep & CLI (`tests/NimBus.CommandLine.Tests`):**
- `nb infra apply --cost-visibility on|off` and `nb setup` pass the tri-state parameter; `off`
  triggers role assignment cleanup; omitted passes `''`.
- `az bicep build` passes for `deploy.webapp.bicep` and `roleAssignments.bicep`.

## 9. Phases

| Phase | Content | Exit |
|---|---|---|
| 1 | Config & validation; `AzureCostClient` + `ArmAuthenticationHandler`; `AzureCostSnapshotService` (6h TTL, `TimeProvider`, single-flight, stale fallback, backoff); `/api/v1/admin/cost/*` + Admin rate-limit wiring; `/Cost` page + sidebar/command-palette gating; tri-state Bicep `costVisibility` + RG-scoped `Cost Management Reader` + CLI/pipeline wiring; tests & docs | Opted-in deployment shows pre-tax MTD, forecast, 30d trend, service/resource breakdown, and cost/1M handled messages to Site Owners only; non-owners get 403/NotFound; `--cost-visibility off` disables the feature and deletes the role assignment |
| 2 (optional) | Uniform `nimbus-deployment` tagging across `deploy.core.bicep` / `deploy.webapp.bicep` (carefully preserving `PrivateNetworkCleanup.cs` resource-type scoping) + `TagFilter*` (using Cost Management `In` operator) + optional Azure Budget overlay | Shared-RG deployments can filter cost strictly to NimBus resources (for usage accrued after tagging) |

## 10. Documentation

- `docs/azure-requirements.md`: document the optional RG-scoped `Cost Management Reader` role
  (noting that the built-in role also includes `Microsoft.Support/*`).
- `docs/deployment.md` and `docs/cli.md`: document `costVisibility` (`on`/`off`),
  `--cost-visibility`, `NimBus:AzureCost:*`, and the shared-RG privilege boundary.
- `docs/private-networking.md`: note `AzureResourceManager` service-tag egress when cost
  visibility is enabled in VNet-integrated deployments.
- `docs/webapp-rest-api.md`: document `/api/v1/admin/cost/*` endpoints and Site Owner requirement.

## 11. Residual risks

1. **Privilege bridge in shared resource groups:** Site Owner is a NimBus role, not an Azure RBAC
   role. Enabling cost visibility exposes the resource IDs and pre-tax costs of **every** resource
   in the queried resource group to NimBus Site Owners who may hold no Azure RBAC on that group.
   Dedicated resource groups avoid this; shared resource groups should opt in only when that
   visibility is acceptable.
2. **CSP and EA billing policies:** Partner-managed CSP subscriptions with cost visibility disabled
   and EA subscriptions with `AccountCostDisabled` cannot return cost data; CSP subscriptions with
   visibility enabled return retail prices rather than partner-invoiced amounts.
3. **External/shared resources excluded:** External SQL servers, shared Log Analytics workspaces in
   other resource groups, and adapter apps in other resource groups are outside the RG scope.
4. **Billing lag & per-instance cache:** Azure charges may adjust up to 72 hours after month close.
   Scaled-out WebApp instances hold independent 6-hour caches and may differ temporarily.

## 12. Decisions proposed

For the repo owner to confirm or change before implementation:

1. **UI location:** Dedicated Site-Owner `/Cost` page under **Manage** in the sidebar (gated like
   `/Simulate`, fetched once on mount), rather than a section inside `/Metrics`.
2. **Default & reversibility:** Opt-in, tri-state Bicep `costVisibility` (`''` / `'on'` / `'off'`),
   with `nb` deleting the role assignment on `'off'`.
3. **Cache & refresh:** Dedicated singleton snapshot service with 6h default TTL (clamped 1–24h),
   48h bounded stale fallback, and fixed 15-minute manual refresh cooldown that respects active 429
   backoff (`409 Conflict` when in cooldown).
4. **Unit cost denominator:** `Handled` deliveries (`ResolutionResponse` count, summed as `long`)
   over the 28-day settled UTC window (excluding the last 2 days), suppressed below 50,000 messages
   or when SQL retention is `< 30` days. Alternative: `Published` (`EventRequest` count).
5. **Phase 2 tagging:** Defer uniform tagging and `TagFilter*` to Phase 2 so Phase 1 stays focused
   and avoids misleading empty/partial tag results on existing deployments.

## 13. Facts to verify before implementation

1. **Cost Management Query API (`api-version=2023-11-01`) live verification:** confirm column names
   and order for `PreTaxCost` + `UsageDate` (`YYYYMMDD`) + `Currency`, default page size (1,000 vs
   5,000), and whether a separate MTD `ResourceId` query is needed alongside the 30-day `ResourceId`
   query.
2. **Forecast API live verification:** confirm `Daily` granularity shape on a low-spend/new RG and
   exact behaviour on the last UTC day of a billing month.
3. **Error & throttle headers live verification:** confirm exact `error.code` values for missing
   RBAC (`RBACAccessDenied` / `AuthorizationFailed`), CSP/EA disabled (`AccountCostDisabled`), and
   `x-ms-ratelimit-microsoft.costmanagement-*-retry-after` header names.

## 14. Review trail

- **2026-12-11 (Rev 1):** Initial draft from conversation (Site Owner only, optional, 6-hour TTL).
- **2026-12-11 (Rev 2):** Addressed Claude cross-model review: replaced `IStoreResultCache` with a
  dedicated `TimeProvider`-backed snapshot service (B1); made opt-in reversible via tri-state
  `costVisibility` + CLI role cleanup (B2); split into bounded queries with `truncated` handling;
  aligned `PreTaxCost`, QPU/error-code mapping, 28-day settled window with 50k floor, `Cost` API
  tag + Admin rate-limit wiring, dropped `ArmBaseUrl` and Phase 1 `TagFilter*`, documented
  shared-RG privilege bridge and VNet egress in public+SQL mode.
