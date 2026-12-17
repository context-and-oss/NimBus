# ADR-026: Azure Cost Visibility in the WebApp, Read Live from Cost Management

## Status
Accepted (2026-12)

## Context

Operators who wanted to know what a NimBus deployment costs had to leave the WebApp for Azure Cost
Management in the portal, which cannot relate spend to NimBus message volume. Billing data lags 8
to 24 hours, Cost Management throttles hard (requests without a `ClientType` header share a tiny
default bucket), and some subscriptions cannot return cost data at all.

## Decision

- **Opt-in, Site Owner only.** Cost visibility is off by default. When it is on (`nb`'s
  `--cost-visibility on`, Bicep `costVisibility`), the WebApp's managed identity gets Cost Management
  Reader on the deployment's resource group, and the `/Cost` page under Manage and the
  `/api/v1/admin/cost/*` routes are open only to site Owners. Turning it off disables the setting
  and deletes the role assignment. When off, the WebApp makes no Cost Management calls.
- **Read live from Cost Management, cache in memory.** `AzureCostClient` queries the resource group
  scope with one combined daily usage query (by resource and service) plus a best-effort forecast,
  with `ClientType: NimBus-WebApp`. `AzureCostSnapshotService` is a singleton that caches the result
  for 6 hours by default (clamped 1–24), coalesces concurrent fetches, backs off by outcome (429,
  forbidden, policy block, transient error), serves a stale snapshot for up to 48 hours, and limits
  a manual refresh to one per 15 minutes.
- **Fixed ARM host.** Bearer tokens are requested for `https://management.azure.com/.default`, and a
  paging `nextLink` is followed only when it is HTTPS on `management.azure.com`, so the credential is
  never sent to another host.
- **Cost per 1M handled messages** is computed over settled UTC days only (today and yesterday
  are left out because their cost is still incomplete), from the same daily rows.
- **Resource filter as an exclude list.** A site Owner can exclude resources that share the resource
  group but are not NimBus. The selection is stored in the message store
  (`IEndpointMetadataStore.GetAzureCostSettings` / `SetAzureCostSettings`), so all Owners share one
  view. It is an exclude list so that newly added NimBus resources show up without a change. The
  filter re-projects the cached daily per-resource rows: it costs no extra ARM call and does not
  touch the refresh cooldown. The forecast is dropped (shown as unavailable) while a filter is set,
  rather than issuing a forecast query per filter.

## Alternatives considered

1. **A cost section on `/Metrics`.** Rejected: `/Metrics` is open to every site Reader, and its short
   custom windows and event-type filters do not fit daily billing data that lags a day.
2. **Reuse `IStoreResultCache`.** Rejected: it fixes the TTL before the outcome is known, evicts
   failures instead of caching a backoff, uses `MemoryCache`'s own clock rather than `TimeProvider`,
   and queues concurrent refreshes, so it cannot express variable backoff or a bounded stale
   fallback.
3. **Persist snapshots in SQL Server or Cosmos DB.** Rejected: it needs schema, a store member on
   every provider and conformance tests for data that is already durable in Azure.
4. **Estimate cost from the Azure Retail Prices API.** Rejected: it needs a price model for every
   SKU, tier and consumption meter, and misses EA and MCA discounts.
5. **Filter by resource tags.** Rejected: NimBus tags only a few resources, and Azure tag filters are
   not retroactive, so existing spend would be missing.

## Consequences

- In a shared resource group, site Owners see the ID and pre-tax cost of every resource in it, even
  without Azure RBAC on that group. A dedicated resource group avoids this.
- Partner-managed CSP subscriptions with cost visibility disabled and EA subscriptions with account
  cost disabled return no data; CSP subscriptions that allow it show retail, not invoiced, prices.
- Resources outside the resource group (an external SQL server, a shared Log Analytics workspace,
  adapters elsewhere) are not counted.
- Each WebApp instance has its own cache, so scaled-out instances can differ until they refresh.
- A WebApp with all outbound traffic routed through a VNet needs outbound HTTPS to the
  `AzureResourceManager` service tag.
