using System;
using System.Collections.Generic;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>Status of an Azure Cost Management snapshot.</summary>
public enum AzureCostStatusKind
{
    /// <summary>Valid cost snapshot fetched from Azure.</summary>
    Ok,

    /// <summary>Feature is disabled (<c>NimBus:AzureCost:Enabled</c> is false).</summary>
    Disabled,

    /// <summary>Feature is enabled but subscription ID or resource group is missing or invalid.</summary>
    NotConfigured,

    /// <summary>WebApp identity lacks Cost Management Reader access on the resource group.</summary>
    Forbidden,

    /// <summary>Azure billing policy (CSP or EA AccountCostDisabled) does not expose cost data.</summary>
    CostDisabled,

    /// <summary>Microsoft.CostManagement resource provider is not registered on the subscription.</summary>
    ProviderNotRegistered,

    /// <summary>Azure Cost Management throttled the request (HTTP 429) and no usable cached snapshot exists.</summary>
    Throttled,

    /// <summary>Transient or parsing error and no usable cached snapshot exists.</summary>
    Error,
}

/// <summary>Reason a cached snapshot is being served stale.</summary>
public enum AzureCostStaleReason
{
    /// <summary>The latest refresh was throttled by Azure Cost Management (HTTP 429).</summary>
    Throttled,

    /// <summary>The latest refresh failed with a transient error or timeout.</summary>
    RefreshFailed,
}

/// <summary>Reason <c>costPerMillionMessages</c> is omitted.</summary>
public enum AzureUnitCostUnavailableReason
{
    /// <summary>Handled messages in the 28-day settled window were below the 50,000 minimum floor.</summary>
    BelowVolumeFloor,

    /// <summary>Message history retention is configured below 30 days, so the denominator would be incomplete.</summary>
    RetentionShorterThanWindow,

    /// <summary>Reading handled message counts from the metrics store failed.</summary>
    MetricsUnavailable,
}

/// <summary>Stable NimBus component category IDs for Azure services.</summary>
public static class AzureCostCategories
{
    public const string ServiceBus = "service_bus";
    public const string Database = "database";
    public const string Compute = "compute";
    public const string Observability = "observability";
    public const string NetworkingSecurity = "networking_security";
    public const string Storage = "storage";
    public const string Other = "other";

    /// <summary>Maps an Azure Cost Management <c>ServiceName</c> to a stable category ID.</summary>
    public static string MapService(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return Other;

        return serviceName.Trim() switch
        {
            var s when s.Equals("Service Bus", StringComparison.OrdinalIgnoreCase) => ServiceBus,
            var s when s.Equals("Azure Cosmos DB", StringComparison.OrdinalIgnoreCase)
                || s.Equals("SQL Database", StringComparison.OrdinalIgnoreCase) => Database,
            var s when s.Equals("Azure App Service", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Functions", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Azure Container Apps", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Container Instances", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Azure Kubernetes Service", StringComparison.OrdinalIgnoreCase) => Compute,
            var s when s.Equals("Log Analytics", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Azure Monitor", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Application Insights", StringComparison.OrdinalIgnoreCase) => Observability,
            var s when s.Equals("Key Vault", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Virtual Network", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Private Link", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Azure DNS", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Bandwidth", StringComparison.OrdinalIgnoreCase) => NetworkingSecurity,
            var s when s.Equals("Storage", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Container Registry", StringComparison.OrdinalIgnoreCase) => Storage,
            _ => Other,
        };
    }
}

/// <summary>Lightweight status response returned by <c>GET /api/v1/admin/cost/status</c> without calling ARM.</summary>
public sealed record AzureCostFeatureStatus(
    bool Enabled,
    bool Configured,
    int CacheTtlHours,
    string? ResourceGroupName);

/// <summary>Scope identifiers reported alongside a cost snapshot.</summary>
public sealed record AzureCostScope(
    string SubscriptionId,
    string ResourceGroupName);

/// <summary>One UTC day's pre-tax cost broken down by NimBus component category ID.</summary>
public sealed record AzureCostDailyPoint(
    string Date,
    decimal Total,
    IReadOnlyDictionary<string, decimal> ByCategory);

/// <summary>Pre-tax cost rolled up per Azure service.</summary>
public sealed record AzureCostServiceItem(
    string ServiceName,
    string Category,
    decimal MonthToDate,
    decimal Last30Days);

/// <summary>One UTC day's pre-tax cost for a single Azure resource and service.</summary>
public sealed record AzureCostUsageEntry(
    DateOnly Date,
    string? ResourceId,
    string ServiceName,
    decimal Amount);

/// <summary>Pre-tax cost rolled up per Azure resource over the current month and trailing 30 days.</summary>
public sealed record AzureCostResourceItem(
    string ResourceId,
    string ResourceName,
    string ResourceType,
    string ServiceName,
    string Category,
    decimal Last30Days,
    decimal MonthToDate = 0m,
    bool Excluded = false);

/// <summary>Raw aggregated result returned by <see cref="IAzureCostClient"/> for one refresh cycle.</summary>
public sealed record AzureCostFetchResult(
    AzureCostStatusKind Status,
    bool HasData,
    bool Truncated,
    string? Currency,
    string CostType,
    decimal MonthToDate,
    decimal? ForecastMonthEnd,
    decimal Last30DaysTotal,
    decimal SettledWindowCost,
    int SettledWindowDays,
    IReadOnlyList<AzureCostDailyPoint> DailySeries,
    IReadOnlyList<AzureCostServiceItem> ByService,
    IReadOnlyList<AzureCostResourceItem> ByResource,
    TimeSpan? RetryAfter = null,
    IReadOnlyList<AzureCostUsageEntry>? UsageEntries = null,
    DateOnly? AsOfUtcDate = null)
{
    /// <summary>Creates a non-OK outcome with optional throttle backoff.</summary>
    public static AzureCostFetchResult Failure(AzureCostStatusKind status, string costType, TimeSpan? retryAfter = null) =>
        new(
            status,
            HasData: false,
            Truncated: false,
            Currency: null,
            CostType: costType,
            MonthToDate: 0m,
            ForecastMonthEnd: null,
            Last30DaysTotal: 0m,
            SettledWindowCost: 0m,
            SettledWindowDays: 0,
            DailySeries: [],
            ByService: [],
            ByResource: [],
            RetryAfter: retryAfter,
            UsageEntries: [],
            AsOfUtcDate: null);
}

/// <summary>Complete cost snapshot served by <see cref="IAzureCostSnapshotService"/>.</summary>
public sealed record AzureCostSnapshot(
    AzureCostStatusKind Status,
    string? Message,
    bool HasData,
    bool Truncated,
    string? Currency,
    string CostType,
    AzureCostScope? Scope,
    DateTimeOffset? FetchedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? NextRefreshAllowedAtUtc,
    bool Stale,
    AzureCostStaleReason? StaleReason,
    decimal MonthToDate,
    decimal? ForecastMonthEnd,
    decimal Last30DaysTotal,
    int SettledWindowDays,
    long? HandledMessagesSettledWindow,
    decimal? CostPerMillionMessages,
    AzureUnitCostUnavailableReason? UnitCostUnavailableReason,
    IReadOnlyList<AzureCostDailyPoint> DailySeries,
    IReadOnlyList<AzureCostServiceItem> ByService,
    IReadOnlyList<AzureCostResourceItem> ByResource,
    IReadOnlyList<string>? ExcludedResourceIds = null);

/// <summary>Outcome of a manual refresh request.</summary>
public sealed record AzureCostRefreshResult(
    bool CooldownActive,
    DateTimeOffset? NextRefreshAllowedAtUtc,
    AzureCostSnapshot? Snapshot);
