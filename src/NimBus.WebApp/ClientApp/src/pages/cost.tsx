import { useCallback, useEffect, useMemo, useState } from "react";
import {
  Bar,
  BarChart,
  CartesianGrid,
  ResponsiveContainer,
  Tooltip,
  XAxis,
  YAxis,
} from "recharts";
import moment from "moment";
import * as api from "api-client";
import Page from "components/page";
import NotFoundPage from "components/not-found-page";
import Loading from "components/loading/loading";
import { Badge } from "components/ui/badge";
import { Button } from "components/ui/button";
import { Checkbox } from "components/ui/checkbox";
import { EmptyState } from "components/ui/empty-state";
import { Input } from "components/ui/input";
import { SidePanel } from "components/ui/side-panel";
import { StatRow, StatTile } from "components/ui/stat-tile";
import { useAccess } from "hooks/use-access";
import { useCostStatus } from "hooks/use-cost-status";
import { cn } from "lib/utils";

const NOT_FOUND = "The page you are looking for does not exist.";

interface CategoryMeta {
  id: string;
  label: string;
  color: string;
}

const CATEGORIES: readonly CategoryMeta[] = [
  { id: "service_bus", label: "Service Bus", color: "#3A6FB0" },
  { id: "database", label: "Database", color: "#E8743C" },
  { id: "compute", label: "Compute", color: "#2E8F5E" },
  { id: "observability", label: "Observability", color: "#6B4FA0" },
  { id: "networking_security", label: "Networking & Security", color: "#C98A1B" },
  { id: "storage", label: "Storage", color: "#1D7E84" },
  { id: "other", label: "Other", color: "#8A8473" },
];

const CATEGORY_MAP = new Map<string, CategoryMeta>(
  CATEGORIES.map((c) => [c.id, c]),
);

function categoryInfo(id: string | undefined): CategoryMeta {
  return CATEGORY_MAP.get(id ?? "") ?? CATEGORIES[CATEGORIES.length - 1];
}

function normalizeResourceKey(id: string | undefined): string {
  return (id ?? "").trim().toLowerCase();
}

function parseResourceName(resourceId: string): string {
  const segments = resourceId.split("/").filter(Boolean);
  return segments.length > 0 ? segments[segments.length - 1] : resourceId;
}

function formatCurrency(
  amount: number | undefined,
  currency: string | undefined,
): string {
  if (amount == null || Number.isNaN(amount)) return "—";
  if (currency) {
    try {
      return new Intl.NumberFormat(undefined, {
        style: "currency",
        currency,
        minimumFractionDigits: 2,
        maximumFractionDigits: 2,
      }).format(amount);
    } catch {
      return `${currency} ${amount.toFixed(2)}`;
    }
  }
  return amount.toFixed(2);
}

function formatDayLabel(isoDate: string | undefined): string {
  if (!isoDate) return "";
  const parts = isoDate.split("-");
  if (parts.length === 3) return `${parts[2]}/${parts[1]}`;
  return isoDate;
}

function formatMessageCount(count: number | undefined): string {
  if (count == null) return "0";
  if (count >= 1_000_000) return `${(count / 1_000_000).toFixed(2)}M`;
  if (count >= 1_000) return `${(count / 1_000).toFixed(1)}k`;
  return count.toLocaleString();
}

function unitCostCaption(summary: api.AzureCostSummary): string {
  const days = summary.settledWindowDays ?? 28;
  switch (summary.unitCostUnavailableReason) {
    case "below_volume_floor":
      return `${formatMessageCount(summary.handledMessagesSettledWindow)} handled (${days}d settled) · hidden below 50k`;
    case "retention_shorter_than_window":
      return "Message history retention is under 30 days";
    case "metrics_unavailable":
      return "Handled message volume unavailable";
    default:
      return `${formatMessageCount(summary.handledMessagesSettledWindow)} handled · ${days}d settled window`;
  }
}

function extractConflictRetryAt(err: unknown): moment.Moment | undefined {
  if (!api.SwaggerException.isSwaggerException(err) || err.status !== 409) {
    return undefined;
  }
  const result = err.result as api.IAzureCostRefreshConflict | undefined;
  if (result?.nextRefreshAllowedAtUtc) {
    return moment(result.nextRefreshAllowedAtUtc);
  }
  if (err.response) {
    try {
      const parsed = JSON.parse(err.response) as {
        nextRefreshAllowedAtUtc?: string;
      };
      if (parsed.nextRefreshAllowedAtUtc) {
        return moment(parsed.nextRefreshAllowedAtUtc);
      }
    } catch {
      // Ignore malformed error body.
    }
  }
  return undefined;
}

/**
 * Manage → Cost: optional pre-tax Azure Cost Management overview for this
 * NimBus resource group. Site Owners only, and only while enabled; everyone
 * else gets the not-found page (matching Simulate).
 */
export default function Cost() {
  const { access } = useAccess();
  if (!access) return <Loading />;
  if (!access.canManageAccessControl) {
    return <NotFoundPage errMsg={NOT_FOUND} />;
  }
  return <CostGate />;
}

function CostGate() {
  const { status, loaded } = useCostStatus(true);
  if (!loaded) return <Loading />;
  if (!status?.enabled) return <NotFoundPage errMsg={NOT_FOUND} />;
  return <CostDashboard featureStatus={status} />;
}

function CostDashboard({
  featureStatus,
}: {
  featureStatus: api.AzureCostFeatureStatus;
}) {
  const client = useMemo(() => new api.Client(api.CookieAuth()), []);
  const [summary, setSummary] = useState<api.AzureCostSummary | null>(null);
  const [loading, setLoading] = useState(true);
  const [refreshing, setRefreshing] = useState(false);
  const [savingFilter, setSavingFilter] = useState(false);
  const [filterPanelOpen, setFilterPanelOpen] = useState(false);
  const [filterPanelError, setFilterPanelError] = useState<string | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [cooldownUntil, setCooldownUntil] = useState<moment.Moment | null>(null);
  const [nowTick, setNowTick] = useState(() => Date.now());
  const [breakdownMode, setBreakdownMode] = useState<"service" | "resource">(
    "service",
  );

  const loadSummary = useCallback(async () => {
    setLoading(true);
    setLoadError(null);
    try {
      const data = await client.getAdminCostSummary();
      setSummary(data);
      setCooldownUntil(
        data.nextRefreshAllowedAtUtc
          ? moment(data.nextRefreshAllowedAtUtc)
          : null,
      );
    } catch {
      setLoadError("Could not load Azure cost summary.");
    } finally {
      setLoading(false);
    }
  }, [client]);

  useEffect(() => {
    loadSummary();
  }, [loadSummary]);

  // Keep cooldown countdown fresh while a cooldown is active.
  useEffect(() => {
    if (!cooldownUntil || cooldownUntil.valueOf() <= Date.now()) return;
    const id = window.setInterval(() => setNowTick(Date.now()), 30_000);
    return () => window.clearInterval(id);
  }, [cooldownUntil]);

  const cooldownMinutesLeft = useMemo(() => {
    if (!cooldownUntil) return 0;
    const diffMs = cooldownUntil.valueOf() - nowTick;
    return diffMs > 0 ? Math.ceil(diffMs / 60_000) : 0;
  }, [cooldownUntil, nowTick]);

  const handleRefresh = useCallback(async () => {
    setRefreshing(true);
    setLoadError(null);
    try {
      const data = await client.postAdminCostRefresh();
      setSummary(data);
      setCooldownUntil(
        data.nextRefreshAllowedAtUtc
          ? moment(data.nextRefreshAllowedAtUtc)
          : null,
      );
      setNowTick(Date.now());
    } catch (err) {
      const retryAt = extractConflictRetryAt(err);
      if (retryAt) {
        setCooldownUntil(retryAt);
        setNowTick(Date.now());
      } else {
        setLoadError("Refresh failed. Showing the previous snapshot.");
      }
    } finally {
      setRefreshing(false);
    }
  }, [client]);

  const saveExcludedResources = useCallback(
    async (nextExcludedIds: string[], closePanelOnSuccess = false) => {
      setSavingFilter(true);
      setLoadError(null);
      setFilterPanelError(null);
      try {
        const updated = await client.putAdminCostFilter(
          new api.AzureCostFilterUpdate({
            excludedResourceIds: nextExcludedIds,
          }),
        );
        setSummary(updated);
        if (closePanelOnSuccess) {
          setFilterPanelOpen(false);
        }
      } catch {
        const msg = "Could not save resource filter. Please try again.";
        if (closePanelOnSuccess) {
          setFilterPanelError(msg);
        } else {
          setLoadError(msg);
        }
      } finally {
        setSavingFilter(false);
      }
    },
    [client],
  );

  const handleToggleSingleResource = useCallback(
    async (resourceId: string, currentlyExcluded: boolean) => {
      if (!resourceId || savingFilter) return;
      const key = normalizeResourceKey(resourceId);
      const currentIds = summary?.excludedResourceIds ?? [];
      const next = currentlyExcluded
        ? currentIds.filter((id) => normalizeResourceKey(id) !== key)
        : currentIds.some((id) => normalizeResourceKey(id) === key)
          ? currentIds
          : [...currentIds, resourceId];
      await saveExcludedResources(next, false);
    },
    [summary, savingFilter, saveExcludedResources],
  );

  const activeCategories = useMemo(() => {
    if (!summary?.dailySeries?.length) return [] as CategoryMeta[];
    const present = new Set<string>();
    for (const day of summary.dailySeries) {
      if (!day.byCategory) continue;
      for (const [k, v] of Object.entries(day.byCategory)) {
        if (v > 0) present.add(k);
      }
    }
    return CATEGORIES.filter((c) => present.has(c.id));
  }, [summary]);

  const chartData = useMemo(() => {
    if (!summary?.dailySeries) return [];
    return summary.dailySeries.map((day) => {
      const row: Record<string, string | number> = {
        date: day.date ?? "",
        label: formatDayLabel(day.date),
        total: day.total ?? 0,
      };
      for (const cat of activeCategories) {
        row[cat.id] = day.byCategory?.[cat.id] ?? 0;
      }
      return row;
    });
  }, [summary, activeCategories]);

  if (loading && !summary) {
    return (
      <Page title="Azure Cost">
        <Loading />
      </Page>
    );
  }

  if (summary?.status === "disabled") {
    return <NotFoundPage errMsg={NOT_FOUND} />;
  }

  const rgName =
    summary?.scope?.resourceGroupName ?? featureStatus.resourceGroupName;
  const cacheHours = featureStatus.cacheTtlHours ?? 6;
  const fetchedRelative = summary?.fetchedAtUtc
    ? moment(summary.fetchedAtUtc).fromNow()
    : undefined;

  const subtitleParts = [
    "Pre-tax estimates",
    "Azure billing lags 8–24h",
    fetchedRelative ? `Updated ${fetchedRelative}` : undefined,
    `Cached ${cacheHours}h per instance`,
  ].filter(Boolean);

  const excludedIds = summary?.excludedResourceIds ?? [];
  const isFiltered = excludedIds.length > 0;
  const allResources = summary?.byResource ?? [];
  const excludedInWindow = allResources.filter((r) => r.excluded);
  const includedCount = allResources.length - excludedInWindow.length;
  const allExcluded =
    isFiltered && allResources.length > 0 && includedCount === 0;
  const excludedNamesPreview = excludedIds
    .slice(0, 3)
    .map((id) => {
      const match = allResources.find(
        (r) => normalizeResourceKey(r.resourceId) === normalizeResourceKey(id),
      );
      return match?.resourceName || parseResourceName(id);
    })
    .join(", ");

  const canRefresh = !refreshing && cooldownMinutesLeft === 0;
  const refreshLabel = refreshing
    ? "Refreshing…"
    : cooldownMinutesLeft > 0
      ? `Refresh in ${cooldownMinutesLeft}m`
      : "Refresh";

  const showFilterButton = summary?.status === "ok" && summary.hasData;

  const headerActions = (
    <div className="flex items-center gap-2.5">
      {rgName && (
        <Badge variant="secondary" className="font-mono text-[11px]">
          {rgName}
        </Badge>
      )}
      {showFilterButton && (
        <Button
          type="button"
          variant="outline"
          colorScheme={isFiltered ? "primary" : "gray"}
          size="sm"
          disabled={savingFilter}
          onClick={() => {
            setFilterPanelError(null);
            setFilterPanelOpen(true);
          }}
        >
          Filter resources
          {isFiltered && (
            <span className="ml-1.5 rounded-full bg-ink px-1.5 py-0.5 text-[10px] font-semibold text-[#F4F2EA]">
              {excludedIds.length} excluded
            </span>
          )}
        </Button>
      )}
      <Button
        type="button"
        variant="outline"
        size="sm"
        disabled={!canRefresh}
        onClick={handleRefresh}
        title={
          cooldownMinutesLeft > 0
            ? `Refresh cooldown or backoff active (${cooldownMinutesLeft}m remaining)`
            : "Fetch fresh figures from Azure Cost Management"
        }
      >
        {refreshLabel}
      </Button>
    </div>
  );

  return (
    <Page
      title="Azure Cost"
      subtitle={subtitleParts.join(" · ")}
      actions={headerActions}
    >
      <div className="flex w-full flex-col gap-4">
        {loadError && (
          <div
            role="alert"
            className="rounded-nb-md border border-status-danger/30 bg-status-danger-50 px-4 py-3 text-sm text-status-danger-ink"
          >
            {loadError}
          </div>
        )}

        {summary && summary.status !== "ok" ? (
          <NonOkState
            summary={summary}
            rgName={rgName}
            onRetry={handleRefresh}
            canRetry={canRefresh}
          />
        ) : summary && !summary.hasData ? (
          <EmptyState
            className="w-full"
            title="No Azure cost data yet"
            description={`Azure Cost Management returned no billed usage rows for ${rgName ?? "this resource group"} over the last 30 days. Newly provisioned resource groups typically appear after 24–48 hours.`}
          />
        ) : summary ? (
          <div className="w-full space-y-5">
            {summary.stale && (
              <div
                role="status"
                className="rounded-nb-md border border-status-warning/35 bg-status-warning-50 px-4 py-3 text-sm text-status-warning-ink"
              >
                <strong>Showing cached snapshot (stale):</strong>{" "}
                {summary.staleReason === "throttled"
                  ? "The latest refresh was throttled by Azure Cost Management (HTTP 429)."
                  : "The latest refresh failed transiently."}{" "}
                Displaying the last successful snapshot
                {fetchedRelative ? ` from ${fetchedRelative}` : ""}.
              </div>
            )}

            {summary.truncated && (
              <div
                role="status"
                className="rounded-nb-md border border-status-warning/35 bg-status-warning-50 px-4 py-3 text-sm text-status-warning-ink"
              >
                <strong>Partial results:</strong> Azure Cost Management returned
                more pages than the 5-page cap. Totals and breakdowns may be
                incomplete.
              </div>
            )}

            {isFiltered && (
              <div
                role="status"
                className={cn(
                  "flex flex-wrap items-center justify-between gap-3 rounded-nb-md border px-4 py-2.5 text-sm",
                  allExcluded
                    ? "border-status-warning/35 bg-status-warning-50 text-status-warning-ink"
                    : "border-border bg-surface-2/60 text-foreground",
                )}
              >
                <div>
                  {allExcluded ? (
                    <>
                      <strong>All resources are excluded:</strong> None of the{" "}
                      {allResources.length} resources in{" "}
                      <span className="font-mono text-xs">{rgName}</span> are
                      currently included.
                    </>
                  ) : (
                    <>
                      <strong>Resource filter active:</strong> Excluding{" "}
                      {excludedIds.length}{" "}
                      {excludedIds.length === 1 ? "resource" : "resources"} (
                      {excludedNamesPreview}
                      {excludedIds.length > 3
                        ? `, +${excludedIds.length - 3} more`
                        : ""}
                      ). Shared across all Site Owners.
                    </>
                  )}
                </div>
                <div className="flex items-center gap-2">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    disabled={savingFilter}
                    onClick={() => {
                      setFilterPanelError(null);
                      setFilterPanelOpen(true);
                    }}
                  >
                    Edit filter
                  </Button>
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    disabled={savingFilter}
                    onClick={() => saveExcludedResources([], false)}
                  >
                    Show all resources
                  </Button>
                </div>
              </div>
            )}

            <StatRow>
              <StatTile
                label="Month-to-date (pre-tax)"
                value={formatCurrency(summary.monthToDate, summary.currency)}
                delta={`${summary.costType ?? "ActualCost"}${summary.currency ? ` · ${summary.currency}` : ""}`}
                tone="muted"
              />
              <StatTile
                label="Forecasted month-end"
                value={
                  !isFiltered && summary.forecastMonthEnd != null
                    ? formatCurrency(summary.forecastMonthEnd, summary.currency)
                    : "—"
                }
                delta={
                  isFiltered
                    ? "Unavailable when filtered"
                    : summary.forecastMonthEnd != null
                      ? "Azure Cost Management forecast"
                      : "Forecast unavailable"
                }
                tone="muted"
              />
              <StatTile
                label="Last 30 days"
                value={formatCurrency(summary.last30DaysTotal, summary.currency)}
                delta={
                  isFiltered && allResources.length > 0
                    ? `Filtered · ${includedCount} of ${allResources.length} resources`
                    : isFiltered
                      ? "Filtered pre-tax spend"
                      : "Pre-tax resource group spend"
                }
                tone="muted"
              />
              <StatTile
                label="Cost / 1M handled"
                value={
                  summary.costPerMillionMessages != null
                    ? formatCurrency(
                        summary.costPerMillionMessages,
                        summary.currency,
                      )
                    : "—"
                }
                delta={unitCostCaption(summary)}
                tone="muted"
              />
            </StatRow>

            {/* Daily stacked spend chart */}
            <section className="rounded-nb-lg border border-border bg-card p-5">
              <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
                <h2 className="text-sm font-bold text-foreground">
                  Daily pre-tax spend by component (last 30 days)
                </h2>
                <div className="flex flex-wrap items-center gap-3 text-xs text-muted-foreground">
                  {activeCategories.map((c) => (
                    <span
                      key={c.id}
                      className="inline-flex items-center gap-1.5"
                    >
                      <span
                        className="inline-block h-2.5 w-2.5 rounded-[2px]"
                        style={{ backgroundColor: c.color }}
                      />
                      {c.label}
                    </span>
                  ))}
                </div>
              </div>

              {activeCategories.length === 0 && isFiltered ? (
                <div className="flex h-[240px] items-center justify-center text-sm text-muted-foreground">
                  No spend in the selected resources over the last 30 days.
                </div>
              ) : (
                <div className="h-[240px] w-full">
                  <ResponsiveContainer width="100%" height="100%">
                    <BarChart
                      data={chartData}
                      margin={{ top: 8, right: 12, left: 0, bottom: 0 }}
                    >
                      <CartesianGrid
                        strokeDasharray="3 3"
                        stroke="#E5DFCE"
                        vertical={false}
                      />
                      <XAxis
                        dataKey="label"
                        tick={{ fontSize: 11, fill: "#8A8473" }}
                        interval="preserveStartEnd"
                        minTickGap={24}
                      />
                      <YAxis
                        tick={{ fontSize: 11, fill: "#8A8473" }}
                        width={58}
                        tickFormatter={(v: number) =>
                          formatCurrency(v, summary.currency)
                        }
                      />
                      <Tooltip
                        formatter={(value: unknown, name: unknown) => [
                          formatCurrency(Number(value ?? 0), summary.currency),
                          categoryInfo(String(name ?? "")).label,
                        ]}
                        labelFormatter={(label: unknown, payload) => {
                          const iso =
                            payload?.[0]?.payload?.date ?? String(label ?? "");
                          return iso;
                        }}
                      />
                      {activeCategories.map((cat) => (
                        <Bar
                          key={cat.id}
                          dataKey={cat.id}
                          stackId="cost"
                          fill={cat.color}
                          isAnimationActive={false}
                        />
                      ))}
                    </BarChart>
                  </ResponsiveContainer>
                </div>
              )}
            </section>

            {/* Breakdown table */}
            <section className="rounded-nb-lg border border-border bg-card p-5">
              <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
                <h2 className="text-sm font-bold text-foreground">
                  Cost breakdown
                </h2>
                <div
                  className="inline-flex overflow-hidden rounded-nb-md border border-border"
                  role="group"
                  aria-label="Breakdown grouping"
                >
                  <button
                    type="button"
                    onClick={() => setBreakdownMode("service")}
                    aria-pressed={breakdownMode === "service"}
                    className={cn(
                      "px-3 py-1 text-xs font-semibold transition-colors",
                      breakdownMode === "service"
                        ? "bg-ink text-[#F4F2EA]"
                        : "bg-card text-muted-foreground hover:text-foreground",
                    )}
                  >
                    By service
                  </button>
                  <button
                    type="button"
                    onClick={() => setBreakdownMode("resource")}
                    aria-pressed={breakdownMode === "resource"}
                    className={cn(
                      "px-3 py-1 text-xs font-semibold transition-colors",
                      breakdownMode === "resource"
                        ? "bg-ink text-[#F4F2EA]"
                        : "bg-card text-muted-foreground hover:text-foreground",
                    )}
                  >
                    By resource
                  </button>
                </div>
              </div>

              {breakdownMode === "service" ? (
                <ServiceBreakdownTable
                  rows={summary.byService ?? []}
                  total30={summary.last30DaysTotal ?? 0}
                  currency={summary.currency}
                  isFiltered={isFiltered}
                />
              ) : (
                <ResourceBreakdownTable
                  rows={allResources}
                  total30={summary.last30DaysTotal ?? 0}
                  currency={summary.currency}
                  saving={savingFilter}
                  onToggleResource={handleToggleSingleResource}
                />
              )}
            </section>

            <ResourceFilterPanel
              isOpen={filterPanelOpen}
              onClose={() => setFilterPanelOpen(false)}
              rgName={rgName}
              resources={allResources}
              savedExcludedIds={excludedIds}
              currency={summary.currency}
              saving={savingFilter}
              error={filterPanelError}
              onSave={(next) => saveExcludedResources(next, true)}
            />
          </div>
        ) : null}
      </div>
    </Page>
  );
}

interface ResourceFilterPanelProps {
  isOpen: boolean;
  onClose: () => void;
  rgName: string | undefined;
  resources: api.AzureCostResourceItem[];
  savedExcludedIds: string[];
  currency: string | undefined;
  saving: boolean;
  error: string | null;
  onSave: (excludedResourceIds: string[]) => Promise<void>;
}

function ResourceFilterPanel({
  isOpen,
  onClose,
  rgName,
  resources,
  savedExcludedIds,
  currency,
  saving,
  error,
  onSave,
}: ResourceFilterPanelProps) {
  const [search, setSearch] = useState("");
  // Map of lowercase resourceId -> canonical resourceId for every excluded resource.
  const [draftExcluded, setDraftExcluded] = useState<Map<string, string>>(
    () => new Map(),
  );

  useEffect(() => {
    if (!isOpen) return;
    const initial = new Map<string, string>();
    for (const id of savedExcludedIds) {
      const key = normalizeResourceKey(id);
      if (key) initial.set(key, id);
    }
    setDraftExcluded(initial);
    setSearch("");
  }, [isOpen, savedExcludedIds]);

  const knownKeys = useMemo(() => {
    const keys = new Set<string>();
    for (const r of resources) {
      const key = normalizeResourceKey(r.resourceId);
      if (key) keys.add(key);
    }
    return keys;
  }, [resources]);

  // Saved excluded IDs that had no billed rows in the current 30d window.
  const staleExcludedEntries = useMemo(() => {
    const entries: Array<{ key: string; id: string; name: string }> = [];
    for (const id of savedExcludedIds) {
      const key = normalizeResourceKey(id);
      if (key && !knownKeys.has(key)) {
        entries.push({ key, id, name: parseResourceName(id) });
      }
    }
    return entries;
  }, [savedExcludedIds, knownKeys]);

  // Group selectable resources by Azure service for one-click service exclusion/inclusion.
  const serviceGroups = useMemo(() => {
    const map = new Map<
      string,
      {
        serviceName: string;
        category: string;
        resourceIds: string[];
        total30: number;
      }
    >();
    for (const r of resources) {
      if (!r.resourceId) continue;
      const serviceName = r.serviceName || "Other";
      const existing = map.get(serviceName);
      if (existing) {
        existing.resourceIds.push(r.resourceId);
        existing.total30 += r.last30Days ?? 0;
      } else {
        map.set(serviceName, {
          serviceName,
          category: r.category ?? "other",
          resourceIds: [r.resourceId],
          total30: r.last30Days ?? 0,
        });
      }
    }
    return Array.from(map.values()).sort(
      (a, b) =>
        b.total30 - a.total30 || a.serviceName.localeCompare(b.serviceName),
    );
  }, [resources]);

  const filteredResources = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return resources;
    return resources.filter((r) => {
      const name = (r.resourceName ?? "").toLowerCase();
      const type = (r.resourceType ?? "").toLowerCase();
      const svc = (r.serviceName ?? "").toLowerCase();
      return name.includes(q) || type.includes(q) || svc.includes(q);
    });
  }, [resources, search]);

  const toggleResource = (resourceId: string) => {
    const key = normalizeResourceKey(resourceId);
    if (!key) return;
    setDraftExcluded((prev) => {
      const next = new Map(prev);
      if (next.has(key)) {
        next.delete(key);
      } else {
        next.set(key, resourceId);
      }
      return next;
    });
  };

  const toggleServiceGroup = (resourceIds: string[]) => {
    setDraftExcluded((prev) => {
      const next = new Map(prev);
      const allExcludedInGroup = resourceIds.every((id) =>
        next.has(normalizeResourceKey(id)),
      );
      for (const id of resourceIds) {
        const key = normalizeResourceKey(id);
        if (!key) continue;
        if (allExcludedInGroup) {
          next.delete(key);
        } else {
          next.set(key, id);
        }
      }
      return next;
    });
  };

  const hasChanges = useMemo(() => {
    const savedKeys = new Set(
      savedExcludedIds.map(normalizeResourceKey).filter(Boolean),
    );
    if (savedKeys.size !== draftExcluded.size) return true;
    for (const key of draftExcluded.keys()) {
      if (!savedKeys.has(key)) return true;
    }
    return false;
  }, [savedExcludedIds, draftExcluded]);

  const selectableResources = resources.filter((r) => Boolean(r.resourceId));
  const draftIncludedCount = selectableResources.filter(
    (r) => !draftExcluded.has(normalizeResourceKey(r.resourceId)),
  ).length;

  return (
    <SidePanel
      isOpen={isOpen}
      onClose={onClose}
      label="Filter Azure resources"
      className="max-w-[540px]"
    >
      <div className="flex items-start justify-between gap-3 border-b border-border px-5 py-4">
        <div>
          <h2 className="text-base font-bold text-foreground">
            Filter Azure resources
          </h2>
          <p className="mt-1 text-xs text-muted-foreground">
            Uncheck unrelated resources in{" "}
            <span className="font-mono">{rgName ?? "this resource group"}</span>{" "}
            to exclude them from NimBus cost totals, charts, and unit cost.
            Saved for all Site Owners.
          </p>
        </div>
        <button
          type="button"
          onClick={onClose}
          aria-label="Close resource filter"
          className="rounded-nb-sm p-1 text-muted-foreground hover:bg-surface-2 hover:text-foreground"
        >
          ✕
        </button>
      </div>

      <div className="space-y-3 border-b border-border px-5 py-3.5">
        <Input
          type="search"
          value={search}
          onChange={(e) => setSearch(e.target.value)}
          placeholder="Search by resource name, type, or service…"
          aria-label="Search Azure resources"
        />

        {serviceGroups.length > 1 && (
          <div>
            <div className="mb-1.5 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
              Quick toggle by service
            </div>
            <div className="flex flex-wrap gap-1.5">
              {serviceGroups.map((group) => {
                const excludedInGroup = group.resourceIds.filter((id) =>
                  draftExcluded.has(normalizeResourceKey(id)),
                ).length;
                const allExcludedInGroup =
                  excludedInGroup === group.resourceIds.length;
                const partiallyExcluded =
                  excludedInGroup > 0 && !allExcludedInGroup;
                const cat = categoryInfo(group.category);

                return (
                  <button
                    key={group.serviceName}
                    type="button"
                    disabled={saving}
                    onClick={() => toggleServiceGroup(group.resourceIds)}
                    aria-pressed={!allExcludedInGroup}
                    title={
                      allExcludedInGroup
                        ? `Include all ${group.serviceName} resources`
                        : `Exclude all ${group.serviceName} resources`
                    }
                    className={cn(
                      "inline-flex items-center gap-1.5 rounded-full border px-2.5 py-1 text-xs transition-colors",
                      allExcludedInGroup
                        ? "border-border bg-surface-2/60 text-muted-foreground line-through"
                        : partiallyExcluded
                          ? "border-border-strong bg-surface-2 text-foreground"
                          : "border-border bg-card text-foreground hover:bg-surface-2",
                    )}
                  >
                    <span
                      className="inline-block h-2 w-2 rounded-[2px]"
                      style={{
                        backgroundColor: cat.color,
                        opacity: allExcludedInGroup ? 0.4 : 1,
                      }}
                    />
                    <span>{group.serviceName}</span>
                    <span className="font-mono text-[10px] text-muted-foreground">
                      ({group.resourceIds.length - excludedInGroup}/
                      {group.resourceIds.length})
                    </span>
                  </button>
                );
              })}
            </div>
          </div>
        )}
      </div>

      <div className="flex-1 overflow-y-auto px-5 py-3">
        {error && (
          <div
            role="alert"
            className="mb-3 rounded-nb-md border border-status-danger/30 bg-status-danger-50 px-3.5 py-2.5 text-xs text-status-danger-ink"
          >
            {error}
          </div>
        )}

        {filteredResources.length === 0 ? (
          <p className="py-6 text-center text-sm text-muted-foreground">
            No matching resources.
          </p>
        ) : (
          <ul className="divide-y divide-border rounded-nb-md border border-border">
            {filteredResources.map((row) => {
              const id = row.resourceId ?? "";
              const key = normalizeResourceKey(id);
              const isExcluded = Boolean(key) && draftExcluded.has(key);
              const cat = categoryInfo(row.category);
              const canToggle = Boolean(key) && !saving;

              return (
                <li
                  key={id || row.resourceName}
                  className={cn(
                    "flex items-center justify-between gap-3 px-3.5 py-2.5 transition-colors hover:bg-surface-2/40",
                    isExcluded && "opacity-60",
                  )}
                >
                  <label className="flex min-w-0 flex-1 cursor-pointer items-start gap-2.5">
                    <Checkbox
                      checked={!isExcluded}
                      disabled={!canToggle}
                      onChange={() => toggleResource(id)}
                      aria-label={`Include ${row.resourceName ?? "resource"}`}
                      className="mt-0.5"
                    />
                    <div className="min-w-0">
                      <div className="truncate text-sm font-semibold text-foreground">
                        {row.resourceName}
                      </div>
                      <div className="truncate font-mono text-[11px] text-muted-foreground">
                        {row.resourceType}
                      </div>
                      <div className="mt-0.5 flex items-center gap-1.5 text-[11px] text-muted-foreground">
                        <span
                          className="inline-block h-2 w-2 rounded-[2px]"
                          style={{ backgroundColor: cat.color }}
                        />
                        <span>{row.serviceName}</span>
                      </div>
                    </div>
                  </label>
                  <div className="shrink-0 text-right font-mono text-xs text-foreground">
                    {formatCurrency(row.last30Days, currency)}
                    <div className="text-[10px] text-muted-foreground">30d</div>
                  </div>
                </li>
              );
            })}
          </ul>
        )}

        {staleExcludedEntries.length > 0 && (
          <div className="mt-4">
            <div className="mb-1.5 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
              Excluded with no recent 30d spend
            </div>
            <ul className="divide-y divide-border rounded-nb-md border border-border">
              {staleExcludedEntries.map((entry) => {
                const isExcluded = draftExcluded.has(entry.key);
                return (
                  <li
                    key={entry.key}
                    className={cn(
                      "flex items-center justify-between gap-3 px-3.5 py-2",
                      isExcluded && "opacity-70",
                    )}
                  >
                    <label className="flex min-w-0 flex-1 cursor-pointer items-start gap-2.5">
                      <Checkbox
                        checked={!isExcluded}
                        disabled={saving}
                        onChange={() => toggleResource(entry.id)}
                        aria-label={`Include ${entry.name}`}
                        className="mt-0.5"
                      />
                      <div className="min-w-0">
                        <div className="truncate text-xs font-semibold text-foreground">
                          {entry.name}
                        </div>
                        <div className="truncate font-mono text-[10px] text-muted-foreground">
                          {entry.id}
                        </div>
                      </div>
                    </label>
                  </li>
                );
              })}
            </ul>
          </div>
        )}
      </div>

      <div className="flex flex-wrap items-center justify-between gap-3 border-t border-border bg-surface-2/40 px-5 py-3.5">
        <div className="flex items-center gap-2 text-xs text-muted-foreground">
          <span>
            {draftIncludedCount} of {selectableResources.length} included
          </span>
          {draftExcluded.size > 0 && (
            <button
              type="button"
              disabled={saving}
              onClick={() => setDraftExcluded(new Map())}
              className="font-semibold text-foreground underline underline-offset-2 hover:text-primary"
            >
              Include all
            </button>
          )}
        </div>
        <div className="flex items-center gap-2">
          <Button
            type="button"
            variant="outline"
            size="sm"
            disabled={saving}
            onClick={onClose}
          >
            Cancel
          </Button>
          <Button
            type="button"
            size="sm"
            disabled={saving || !hasChanges}
            onClick={() => onSave(Array.from(draftExcluded.values()))}
          >
            {saving ? "Saving…" : "Save filter"}
          </Button>
        </div>
      </div>
    </SidePanel>
  );
}

function ServiceBreakdownTable({
  rows,
  total30,
  currency,
  isFiltered,
}: {
  rows: api.AzureCostServiceItem[];
  total30: number;
  currency: string | undefined;
  isFiltered: boolean;
}) {
  if (rows.length === 0) {
    return (
      <p className="py-4 text-sm text-muted-foreground">
        {isFiltered
          ? "All services are excluded by the current resource filter."
          : "No service breakdown rows available."}
      </p>
    );
  }
  return (
    <div className="overflow-x-auto rounded-nb-md border border-border">
      <table className="w-full border-collapse text-left text-sm">
        <thead className="bg-surface-2 text-[11px] uppercase tracking-wider text-muted-foreground">
          <tr>
            <th className="px-3.5 py-2.5 font-semibold">Azure service</th>
            <th className="px-3.5 py-2.5 text-right font-semibold">
              Month-to-date
            </th>
            <th className="px-3.5 py-2.5 text-right font-semibold">
              Last 30 days
            </th>
            <th className="px-3.5 py-2.5 text-right font-semibold">
              Share (30d)
            </th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => {
            const cat = categoryInfo(row.category);
            const pct =
              total30 > 0 ? ((row.last30Days ?? 0) / total30) * 100 : 0;
            return (
              <tr
                key={row.serviceName}
                className="border-t border-border hover:bg-surface-2/40"
              >
                <td className="px-3.5 py-2.5 font-semibold">
                  <span
                    className="mr-2 inline-block h-2.5 w-2.5 rounded-[2px] align-middle"
                    style={{ backgroundColor: cat.color }}
                  />
                  {row.serviceName}
                </td>
                <td className="px-3.5 py-2.5 text-right font-mono">
                  {formatCurrency(row.monthToDate, currency)}
                </td>
                <td className="px-3.5 py-2.5 text-right font-mono">
                  {formatCurrency(row.last30Days, currency)}
                </td>
                <td className="px-3.5 py-2.5 text-right font-mono text-muted-foreground">
                  {pct.toFixed(1)}%
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

function ResourceBreakdownTable({
  rows,
  total30,
  currency,
  saving,
  onToggleResource,
}: {
  rows: api.AzureCostResourceItem[];
  total30: number;
  currency: string | undefined;
  saving: boolean;
  onToggleResource: (resourceId: string, currentlyExcluded: boolean) => void;
}) {
  if (rows.length === 0) {
    return (
      <p className="py-4 text-sm text-muted-foreground">
        No resource breakdown rows available.
      </p>
    );
  }
  return (
    <div className="overflow-x-auto rounded-nb-md border border-border">
      <table className="w-full border-collapse text-left text-sm">
        <thead className="bg-surface-2 text-[11px] uppercase tracking-wider text-muted-foreground">
          <tr>
            <th className="w-10 px-3.5 py-2.5 font-semibold">
              <span className="sr-only">Included</span>
            </th>
            <th className="px-3.5 py-2.5 font-semibold">Azure resource</th>
            <th className="px-3.5 py-2.5 font-semibold">Category</th>
            <th className="px-3.5 py-2.5 text-right font-semibold">
              Month-to-date
            </th>
            <th className="px-3.5 py-2.5 text-right font-semibold">
              Last 30 days
            </th>
            <th className="px-3.5 py-2.5 text-right font-semibold">
              Share (30d)
            </th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => {
            const cat = categoryInfo(row.category);
            const isExcluded = Boolean(row.excluded);
            const pct =
              !isExcluded && total30 > 0
                ? ((row.last30Days ?? 0) / total30) * 100
                : 0;
            const canToggle = Boolean(row.resourceId) && !saving;

            return (
              <tr
                key={row.resourceId || row.resourceName}
                className={cn(
                  "border-t border-border hover:bg-surface-2/40",
                  isExcluded && "opacity-60",
                )}
              >
                <td className="px-3.5 py-2.5">
                  <Checkbox
                    checked={!isExcluded}
                    disabled={!canToggle}
                    onChange={() =>
                      onToggleResource(row.resourceId ?? "", isExcluded)
                    }
                    aria-label={
                      isExcluded
                        ? `Include ${row.resourceName ?? "resource"}`
                        : `Exclude ${row.resourceName ?? "resource"}`
                    }
                    title={
                      !row.resourceId
                        ? "Resource-group-level charge cannot be individually excluded"
                        : isExcluded
                          ? "Include this resource in cost totals"
                          : "Exclude this resource from cost totals"
                    }
                  />
                </td>
                <td className="px-3.5 py-2.5">
                  <div className="flex items-center gap-2 font-semibold">
                    <span>{row.resourceName}</span>
                    {isExcluded && (
                      <Badge variant="secondary" className="text-[10px]">
                        Excluded
                      </Badge>
                    )}
                  </div>
                  <div className="font-mono text-[11px] text-muted-foreground">
                    {row.resourceType}
                  </div>
                </td>
                <td className="px-3.5 py-2.5 text-muted-foreground">
                  <span
                    className="mr-1.5 inline-block h-2.5 w-2.5 rounded-[2px] align-middle"
                    style={{ backgroundColor: cat.color }}
                  />
                  {cat.label}
                </td>
                <td className="px-3.5 py-2.5 text-right font-mono">
                  {formatCurrency(row.monthToDate, currency)}
                </td>
                <td className="px-3.5 py-2.5 text-right font-mono">
                  {formatCurrency(row.last30Days, currency)}
                </td>
                <td className="px-3.5 py-2.5 text-right font-mono text-muted-foreground">
                  {isExcluded ? "—" : `${pct.toFixed(1)}%`}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

function NonOkState({
  summary,
  rgName,
  onRetry,
  canRetry,
}: {
  summary: api.AzureCostSummary;
  rgName: string | undefined;
  onRetry: () => void;
  canRetry: boolean;
}) {
  switch (summary.status) {
    case "forbidden":
      return (
        <div className="mx-auto my-8 w-full max-w-xl self-start rounded-nb-lg border border-border bg-card p-6">
          <h2 className="text-base font-bold text-foreground">
            WebApp identity cannot read Azure costs
          </h2>
          <p className="mt-2 text-sm text-muted-foreground">
            {summary.message ??
              "The WebApp's managed identity needs the Cost Management Reader role on this resource group."}
          </p>
          <pre className="mt-4 overflow-x-auto rounded-nb-md bg-ink px-4 py-3 font-mono text-xs text-[#EFE7D3]">
            {`nb infra apply --resource-group ${rgName ?? "<resource-group>"} --cost-visibility on`}
          </pre>
        </div>
      );
    case "cost_disabled":
      return (
        <EmptyState
          className="w-full"
          title="Cost data is not exposed for this subscription"
          description={
            summary.message ??
            "Partner-managed CSP subscriptions and some Enterprise Agreements restrict Cost Management API access by policy."
          }
        />
      );
    case "provider_not_registered":
      return (
        <div className="mx-auto my-8 w-full max-w-xl self-start rounded-nb-lg border border-border bg-card p-6">
          <h2 className="text-base font-bold text-foreground">
            Cost Management provider is not registered
          </h2>
          <p className="mt-2 text-sm text-muted-foreground">
            {summary.message ??
              "Register Microsoft.CostManagement on the subscription to query resource group costs."}
          </p>
          <pre className="mt-4 overflow-x-auto rounded-nb-md bg-ink px-4 py-3 font-mono text-xs text-[#EFE7D3]">
            az provider register --namespace Microsoft.CostManagement
          </pre>
        </div>
      );
    case "not_configured":
      return (
        <EmptyState
          className="w-full"
          title="Azure cost visibility is not fully configured"
          description={
            summary.message ??
            "Configure NimBus:AzureCost:SubscriptionId and NimBus:AzureCost:ResourceGroupName."
          }
        />
      );
    case "throttled":
      return (
        <EmptyState
          className="w-full"
          title="Azure Cost Management is throttling requests"
          description={
            summary.message ??
            "The upstream API returned HTTP 429. Wait until the backoff window expires, then retry."
          }
          action={
            <Button
              type="button"
              variant="outline"
              size="sm"
              disabled={!canRetry}
              onClick={onRetry}
            >
              Retry
            </Button>
          }
        />
      );
    default:
      return (
        <EmptyState
          className="w-full"
          title="Azure cost data is temporarily unavailable"
          description={
            summary.message ??
            "Could not fetch cost data from Azure Cost Management. Try again shortly."
          }
          action={
            <Button
              type="button"
              variant="outline"
              size="sm"
              disabled={!canRetry}
              onClick={onRetry}
            >
              Retry
            </Button>
          }
        />
      );
  }
}
