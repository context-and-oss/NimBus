using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Dedicated singleton snapshot service for Azure Cost Management data.
/// Replaces <see cref="IStoreResultCache"/> for cost queries because TTL depends on the ARM
/// outcome, negative/backoff states must be cached, expiry uses injectable <see cref="TimeProvider"/>,
/// manual refreshes must check cooldown atomically with the single-flight task, and persisted
/// resource exclusion filters re-project the cached raw usage rows without extra ARM calls.
/// </summary>
internal sealed partial class AzureCostSnapshotService : IAzureCostSnapshotService
{
    internal static readonly TimeSpan ManualRefreshCooldown = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan MaxStaleAge = TimeSpan.FromHours(48);
    internal static readonly TimeSpan ForbiddenBackoff = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan PolicyBlockBackoff = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan TransientErrorBackoff = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MinThrottleBackoff = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxThrottleBackoff = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan DefaultThrottleBackoff = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan OverallFetchTimeout = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan FilterCacheTtl = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan FilterFailureCacheTtl = TimeSpan.FromSeconds(5);
    internal const long MinHandledMessagesForUnitCost = 50_000;
    internal const int SettledWindowDays = 28;
    internal const int MinimumRetentionDays = 30;
    internal const int MaxExcludedResources = 500;
    internal const int MaxResourceIdLength = 1024;

    private readonly AzureCostOptions _options;
    private readonly IAzureCostClient _client;
    private readonly IMetricsStore _metricsStore;
    private readonly TimeProvider _timeProvider;
    private readonly RetentionPolicy? _retentionPolicy;
    private readonly IConfiguration? _configuration;
    private readonly IEndpointMetadataStore? _metadataStore;
    private readonly ILogger<AzureCostSnapshotService> _logger;

    private readonly object _gate = new();
    private CachedSnapshotState? _currentEntry;
    private DateTimeOffset _currentExpiresAtUtc;
    private CachedSnapshotState? _lastGoodEntry;
    private DateTimeOffset? _lastGoodFetchedAtUtc;
    private DateTimeOffset? _lastAttemptAtUtc;
    private DateTimeOffset? _throttleBackoffUntilUtc;
    private Task<CachedSnapshotState>? _inFlight;

    private IReadOnlyList<string>? _cachedExcludedResourceIds;
    private DateTimeOffset _filterCacheExpiresAtUtc;

    public AzureCostSnapshotService(
        IOptions<AzureCostOptions> options,
        IAzureCostClient client,
        IMetricsStore metricsStore,
        TimeProvider timeProvider,
        ILogger<AzureCostSnapshotService> logger,
        RetentionPolicy? retentionPolicy = null,
        IConfiguration? configuration = null,
        IEndpointMetadataStore? metadataStore = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _metricsStore = metricsStore ?? throw new ArgumentNullException(nameof(metricsStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _retentionPolicy = retentionPolicy;
        _configuration = configuration;
        _metadataStore = metadataStore;

        if (_options.Enabled)
        {
            if (_options.HasInvalidCostType)
            {
                LogUnrecognizedCostType(_logger, _options.CostType);
            }

            if (!_options.TryGetValidatedScope(out _, out _, out var validationError))
            {
                LogInvalidConfiguration(_logger, validationError);
            }
        }
    }

    public AzureCostFeatureStatus GetStatus()
    {
        if (!_options.Enabled)
        {
            return new AzureCostFeatureStatus(
                Enabled: false,
                Configured: false,
                CacheTtlHours: _options.EffectiveCacheTtlHours,
                ResourceGroupName: null);
        }

        var configured = _options.TryGetValidatedScope(out _, out var rgName, out _);
        return new AzureCostFeatureStatus(
            Enabled: true,
            Configured: configured,
            CacheTtlHours: _options.EffectiveCacheTtlHours,
            ResourceGroupName: configured ? rgName : null);
    }

    public async Task<AzureCostSnapshot> GetSummaryAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return CreateStaticSnapshot(AzureCostStatusKind.Disabled, scope: null);

        if (!_options.TryGetValidatedScope(out var subId, out var rgName, out _))
            return CreateStaticSnapshot(AzureCostStatusKind.NotConfigured, scope: null);

        CachedSnapshotState? cachedEntry = null;
        Task<CachedSnapshotState>? task = null;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (_currentEntry is not null && now < _currentExpiresAtUtc)
            {
                cachedEntry = _currentEntry;
            }
            else if (_inFlight is not null)
            {
                task = _inFlight;
            }
            else
            {
                _lastAttemptAtUtc = now;
                task = StartFetchLocked(subId, rgName, now);
            }
        }

        var state = cachedEntry ?? await task!.WaitAsync(cancellationToken).ConfigureAwait(false);
        var excludedIds = await GetExcludedResourceIdsAsync(cancellationToken).ConfigureAwait(false);
        return ProjectSnapshot(state, excludedIds);
    }

    public async Task<AzureCostRefreshResult> RefreshAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return new AzureCostRefreshResult(false, null, CreateStaticSnapshot(AzureCostStatusKind.Disabled, scope: null));

        if (!_options.TryGetValidatedScope(out var subId, out var rgName, out _))
            return new AzureCostRefreshResult(false, null, CreateStaticSnapshot(AzureCostStatusKind.NotConfigured, scope: null));

        Task<CachedSnapshotState> task;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            // If a fetch is already running, join it atomically rather than queueing a second upstream call.
            if (_inFlight is not null)
            {
                task = _inFlight;
            }
            else
            {
                var nextAllowed = ComputeNextRefreshAllowedLocked();
                if (nextAllowed is { } allowedAt && now < allowedAt)
                {
                    return new AzureCostRefreshResult(CooldownActive: true, NextRefreshAllowedAtUtc: allowedAt, Snapshot: null);
                }

                _lastAttemptAtUtc = now;
                task = StartFetchLocked(subId, rgName, now);
            }
        }

        var state = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var excludedIds = await GetExcludedResourceIdsAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = ProjectSnapshot(state, excludedIds);
        return new AzureCostRefreshResult(CooldownActive: false, NextRefreshAllowedAtUtc: snapshot.NextRefreshAllowedAtUtc, Snapshot: snapshot);
    }

    public async Task<AzureCostSnapshot> SetExcludedResourcesAsync(
        IReadOnlyCollection<string> excludedResourceIds,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return CreateStaticSnapshot(AzureCostStatusKind.Disabled, scope: null);

        if (!_options.TryGetValidatedScope(out _, out _, out _))
            return CreateStaticSnapshot(AzureCostStatusKind.NotConfigured, scope: null);

        var normalized = ValidateAndNormalizeExcludedResourceIds(excludedResourceIds);

        if (_metadataStore is not null)
        {
            await _metadataStore.SetAzureCostSettings(new AzureCostSettings
            {
                ExcludedResourceIds = [.. normalized],
            }).ConfigureAwait(false);
        }

        lock (_gate)
        {
            _cachedExcludedResourceIds = normalized;
            _filterCacheExpiresAtUtc = _timeProvider.GetUtcNow() + FilterCacheTtl;
        }

        LogResourceFilterUpdated(_logger, normalized.Count);
        return await GetSummaryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static IReadOnlyList<string> ValidateAndNormalizeExcludedResourceIds(IReadOnlyCollection<string>? raw)
    {
        if (raw is null || raw.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(Math.Min(raw.Count, MaxExcludedResources));

        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;

            var trimmed = item.Trim();
            if (trimmed.Length > MaxResourceIdLength)
            {
                throw new ArgumentException(
                    $"Resource ID exceeds the maximum allowed length of {MaxResourceIdLength} characters.",
                    nameof(raw));
            }

            if (trimmed.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "Resource ID must not contain control characters.",
                    nameof(raw));
            }

            if (seen.Add(trimmed))
            {
                if (result.Count >= MaxExcludedResources)
                {
                    throw new ArgumentException(
                        $"At most {MaxExcludedResources} resources can be excluded.",
                        nameof(raw));
                }

                result.Add(trimmed);
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<string>> GetExcludedResourceIdsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string>? fallback;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (_cachedExcludedResourceIds is not null && now < _filterCacheExpiresAtUtc)
                return _cachedExcludedResourceIds;

            fallback = _cachedExcludedResourceIds;
            if (_metadataStore is null)
                return fallback ?? [];
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var settings = await _metadataStore.GetAzureCostSettings().ConfigureAwait(false);
            var normalized = NormalizeStoredExcludedResourceIds(settings?.ExcludedResourceIds);
            lock (_gate)
            {
                _cachedExcludedResourceIds = normalized;
                _filterCacheExpiresAtUtc = _timeProvider.GetUtcNow() + FilterCacheTtl;
            }
            return normalized;
        }
        catch (Exception ex)
        {
            LogResourceFilterReadFailed(_logger, ex);
            var safeFallback = fallback ?? [];
            lock (_gate)
            {
                _cachedExcludedResourceIds = safeFallback;
                _filterCacheExpiresAtUtc = _timeProvider.GetUtcNow() + FilterFailureCacheTtl;
            }
            return safeFallback;
        }
    }

    private static List<string> NormalizeStoredExcludedResourceIds(IEnumerable<string>? raw)
    {
        if (raw is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            var trimmed = item.Trim();
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }
        return result;
    }

    private static AzureCostSnapshot ProjectSnapshot(CachedSnapshotState state, IReadOnlyList<string> excludedIds)
    {
        var baseSnapshot = state.BaseSnapshot;
        if (baseSnapshot.Status != AzureCostStatusKind.Ok || !baseSnapshot.HasData)
        {
            return baseSnapshot with { ExcludedResourceIds = excludedIds };
        }

        var isFiltered = excludedIds.Count > 0;
        var forecastMonthEnd = isFiltered ? null : baseSnapshot.ForecastMonthEnd;

        if (state.UsageEntries is null || state.AsOfUtcDate is not { } utcToday)
        {
            return baseSnapshot with
            {
                ForecastMonthEnd = forecastMonthEnd,
                ExcludedResourceIds = excludedIds,
            };
        }

        var excludedSet = isFiltered
            ? new HashSet<string>(excludedIds, StringComparer.OrdinalIgnoreCase)
            : null;
        var projected = AzureCostProjector.Project(state.UsageEntries, utcToday, excludedSet);

        decimal? costPerMillion = null;
        if (state.BaseUnitCostReason is null
            && state.HandledMessagesSettledWindow is { } handled
            && handled >= MinHandledMessagesForUnitCost)
        {
            costPerMillion = Math.Round((projected.SettledWindowCost / handled) * 1_000_000m, 2, MidpointRounding.AwayFromZero);
        }

        return baseSnapshot with
        {
            MonthToDate = projected.MonthToDate,
            ForecastMonthEnd = forecastMonthEnd,
            Last30DaysTotal = projected.Last30DaysTotal,
            CostPerMillionMessages = costPerMillion,
            DailySeries = projected.DailySeries,
            ByService = projected.ByService,
            ByResource = projected.ByResource,
            ExcludedResourceIds = excludedIds,
        };
    }

    private Task<CachedSnapshotState> StartFetchLocked(string subscriptionId, string resourceGroupName, DateTimeOffset startedAtUtc)
    {
        // Assign _inFlight to the TCS task BEFORE starting the async fetch so that even if
        // _client completes synchronously (e.g. unit tests), clearing _inFlight inside
        // ExecuteFetchAsync happens AFTER assignment and never leaves a stale completed task.
        var tcs = new TaskCompletionSource<CachedSnapshotState>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inFlight = tcs.Task;
        _ = RunFetchAsync(tcs, subscriptionId, resourceGroupName, startedAtUtc);
        return tcs.Task;
    }

    private async Task RunFetchAsync(
        TaskCompletionSource<CachedSnapshotState> tcs,
        string subscriptionId,
        string resourceGroupName,
        DateTimeOffset startedAtUtc)
    {
        try
        {
            var state = await ExecuteFetchAsync(subscriptionId, resourceGroupName, startedAtUtc).ConfigureAwait(false);
            tcs.TrySetResult(state);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_inFlight, tcs.Task))
                    _inFlight = null;
            }
            tcs.TrySetException(ex);
        }
    }

    private async Task<CachedSnapshotState> ExecuteFetchAsync(string subscriptionId, string resourceGroupName, DateTimeOffset startedAtUtc)
    {
        var scope = new AzureCostScope(subscriptionId, resourceGroupName);
        var costType = _options.EffectiveCostType;

        AzureCostFetchResult fetched;
        try
        {
            using var timeoutCts = new CancellationTokenSource(OverallFetchTimeout);
            fetched = await _client.FetchResourceGroupCostAsync(
                subscriptionId,
                resourceGroupName,
                costType,
                startedAtUtc,
                timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogRefreshFailedUnexpectedly(_logger, ex, resourceGroupName);
            fetched = AzureCostFetchResult.Failure(AzureCostStatusKind.Error, costType);
        }

        var completedAtUtc = _timeProvider.GetUtcNow();

        // Pair settled cost with handled message volume only on OK snapshots with data.
        long? handledMessages = null;
        decimal? costPerMillion = null;
        AzureUnitCostUnavailableReason? unitCostReason = null;

        if (fetched.Status == AzureCostStatusKind.Ok && fetched.HasData)
        {
            (handledMessages, costPerMillion, unitCostReason) = await ComputeUnitCostAsync(
                fetched.SettledWindowCost,
                completedAtUtc).ConfigureAwait(false);
        }

        lock (_gate)
        {
            _inFlight = null;

            if (fetched.Status == AzureCostStatusKind.Ok)
            {
                var ttl = TimeSpan.FromHours(_options.EffectiveCacheTtlHours);
                var expiresAt = completedAtUtc + ttl;
                _throttleBackoffUntilUtc = null;
                var nextRefresh = ComputeNextRefreshAllowedLocked(completedAtUtc);

                var snapshot = new AzureCostSnapshot(
                    Status: AzureCostStatusKind.Ok,
                    Message: null,
                    HasData: fetched.HasData,
                    Truncated: fetched.Truncated,
                    Currency: fetched.Currency,
                    CostType: fetched.CostType,
                    Scope: scope,
                    FetchedAtUtc: completedAtUtc,
                    ExpiresAtUtc: expiresAt,
                    NextRefreshAllowedAtUtc: nextRefresh,
                    Stale: false,
                    StaleReason: null,
                    MonthToDate: fetched.MonthToDate,
                    ForecastMonthEnd: fetched.ForecastMonthEnd,
                    Last30DaysTotal: fetched.Last30DaysTotal,
                    SettledWindowDays: fetched.SettledWindowDays,
                    HandledMessagesSettledWindow: handledMessages,
                    CostPerMillionMessages: costPerMillion,
                    UnitCostUnavailableReason: unitCostReason,
                    DailySeries: fetched.DailySeries,
                    ByService: fetched.ByService,
                    ByResource: fetched.ByResource,
                    ExcludedResourceIds: []);

                var state = new CachedSnapshotState(
                    snapshot,
                    fetched.UsageEntries,
                    fetched.AsOfUtcDate ?? DateOnly.FromDateTime(startedAtUtc.UtcDateTime),
                    handledMessages,
                    unitCostReason);

                _currentEntry = state;
                _currentExpiresAtUtc = expiresAt;
                _lastGoodEntry = state;
                _lastGoodFetchedAtUtc = completedAtUtc;
                return state;
            }

            // Compute backoff duration for non-OK outcome.
            var backoff = ComputeBackoffDuration(fetched.Status, fetched.RetryAfter);
            var backoffUntil = completedAtUtc + backoff;

            if (fetched.Status == AzureCostStatusKind.Throttled)
                _throttleBackoffUntilUtc = backoffUntil;
            else
                _throttleBackoffUntilUtc = null;

            var nextAllowed = ComputeNextRefreshAllowedLocked(completedAtUtc);

            // Serve bounded stale snapshot (<= 48h) only for transient errors and 429 throttling,
            // never for permission/policy failures.
            var isTransientFailure = fetched.Status is AzureCostStatusKind.Throttled or AzureCostStatusKind.Error;
            if (isTransientFailure
                && _lastGoodEntry is not null
                && _lastGoodFetchedAtUtc is { } lastGoodAt
                && (completedAtUtc - lastGoodAt) <= MaxStaleAge)
            {
                var staleReason = fetched.Status == AzureCostStatusKind.Throttled
                    ? AzureCostStaleReason.Throttled
                    : AzureCostStaleReason.RefreshFailed;

                var staleSnapshot = _lastGoodEntry.BaseSnapshot with
                {
                    Stale = true,
                    StaleReason = staleReason,
                    ExpiresAtUtc = backoffUntil,
                    NextRefreshAllowedAtUtc = nextAllowed,
                };

                var staleState = _lastGoodEntry with { BaseSnapshot = staleSnapshot };
                _currentEntry = staleState;
                _currentExpiresAtUtc = backoffUntil;
                return staleState;
            }

            var errorSnapshot = CreateStaticSnapshot(
                fetched.Status,
                scope,
                fetchedAtUtc: completedAtUtc,
                expiresAtUtc: backoffUntil,
                nextRefreshAllowedAtUtc: nextAllowed);

            var errorState = new CachedSnapshotState(errorSnapshot, null, null, null, null);
            _currentEntry = errorState;
            _currentExpiresAtUtc = backoffUntil;
            return errorState;
        }
    }

    private async Task<(long? HandledMessages, decimal? CostPerMillion, AzureUnitCostUnavailableReason? Reason)> ComputeUnitCostAsync(
        decimal settledCost,
        DateTimeOffset utcNow)
    {
        if (IsMessageHistoryRetentionShorterThanWindow())
            return (null, null, AzureUnitCostUnavailableReason.RetentionShorterThanWindow);

        var utcToday = DateOnly.FromDateTime(utcNow.UtcDateTime);
        var settledFromUtc = utcToday.AddDays(-29).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var settledToUtc = utcToday.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        try
        {
            var metrics = await _metricsStore.GetEndpointMetrics(settledFromUtc, settledToUtc).ConfigureAwait(false);
            long handled = 0;
            if (metrics?.Handled is not null)
            {
                foreach (var item in metrics.Handled)
                {
                    if (item.Count > 0)
                        handled += item.Count;
                }
            }

            if (handled < MinHandledMessagesForUnitCost)
                return (handled, null, AzureUnitCostUnavailableReason.BelowVolumeFloor);

            var perMillion = Math.Round((settledCost / handled) * 1_000_000m, 2, MidpointRounding.AwayFromZero);
            return (handled, perMillion, null);
        }
        catch (Exception ex)
        {
            LogMetricsReadFailed(_logger, ex);
            return (null, null, AzureUnitCostUnavailableReason.MetricsUnavailable);
        }
    }

    private bool IsMessageHistoryRetentionShorterThanWindow()
    {
        if (_retentionPolicy is not null)
        {
            var days = _retentionPolicy.Current.MessageHistoryDays;
            return days != RetentionPeriods.Unlimited && days < MinimumRetentionDays;
        }

        var raw = _configuration?[$"{RetentionPolicy.SectionName}:{nameof(RetentionPeriods.MessageHistoryDays)}"];
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), out var configuredDays)
            && configuredDays != RetentionPeriods.Unlimited
            && configuredDays > 0)
        {
            return configuredDays < MinimumRetentionDays;
        }

        return false;
    }

    private DateTimeOffset? ComputeNextRefreshAllowedLocked(DateTimeOffset? fallbackAttemptAt = null)
    {
        var attempt = _lastAttemptAtUtc ?? fallbackAttemptAt;
        DateTimeOffset? cooldownUntil = attempt is { } a ? a + ManualRefreshCooldown : null;

        if (_throttleBackoffUntilUtc is { } throttleUntil)
        {
            if (cooldownUntil is null || throttleUntil > cooldownUntil)
                return throttleUntil;
        }

        return cooldownUntil;
    }

    internal static TimeSpan ComputeBackoffDuration(AzureCostStatusKind status, TimeSpan? retryAfter) =>
        status switch
        {
            AzureCostStatusKind.Forbidden => ForbiddenBackoff,
            AzureCostStatusKind.CostDisabled => PolicyBlockBackoff,
            AzureCostStatusKind.ProviderNotRegistered => PolicyBlockBackoff,
            AzureCostStatusKind.Throttled => retryAfter is { } r
                ? Clamp(r, MinThrottleBackoff, MaxThrottleBackoff)
                : DefaultThrottleBackoff,
            _ => TransientErrorBackoff,
        };

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : (value > max ? max : value);

    private AzureCostSnapshot CreateStaticSnapshot(
        AzureCostStatusKind status,
        AzureCostScope? scope,
        DateTimeOffset? fetchedAtUtc = null,
        DateTimeOffset? expiresAtUtc = null,
        DateTimeOffset? nextRefreshAllowedAtUtc = null) =>
        new(
            Status: status,
            Message: FixedMessageFor(status),
            HasData: false,
            Truncated: false,
            Currency: null,
            CostType: _options.EffectiveCostType,
            Scope: scope,
            FetchedAtUtc: fetchedAtUtc,
            ExpiresAtUtc: expiresAtUtc,
            NextRefreshAllowedAtUtc: nextRefreshAllowedAtUtc,
            Stale: false,
            StaleReason: null,
            MonthToDate: 0m,
            ForecastMonthEnd: null,
            Last30DaysTotal: 0m,
            SettledWindowDays: 0,
            HandledMessagesSettledWindow: null,
            CostPerMillionMessages: null,
            UnitCostUnavailableReason: null,
            DailySeries: [],
            ByService: [],
            ByResource: [],
            ExcludedResourceIds: []);

    /// <summary>Fixed, sanitized user-facing messages per non-OK state. Never exposes raw ARM error bodies.</summary>
    internal static string? FixedMessageFor(AzureCostStatusKind status) => status switch
    {
        AzureCostStatusKind.Ok => null,
        AzureCostStatusKind.Disabled => "Azure cost visibility is not enabled for this deployment.",
        AzureCostStatusKind.NotConfigured => "Azure cost visibility is enabled, but SubscriptionId or ResourceGroupName is missing or invalid.",
        AzureCostStatusKind.Forbidden => "The WebApp managed identity does not have Cost Management Reader access on this resource group.",
        AzureCostStatusKind.CostDisabled => "Azure cost data is not exposed for this subscription offer or billing policy.",
        AzureCostStatusKind.ProviderNotRegistered => "The Microsoft.CostManagement resource provider is not registered on this Azure subscription.",
        AzureCostStatusKind.Throttled => "Azure Cost Management is currently throttling requests. Try again after the backoff window.",
        AzureCostStatusKind.Error => "Azure Cost Management is temporarily unavailable. Try again shortly.",
        _ => "Azure Cost Management is temporarily unavailable.",
    };

    private sealed record CachedSnapshotState(
        AzureCostSnapshot BaseSnapshot,
        IReadOnlyList<AzureCostUsageEntry>? UsageEntries,
        DateOnly? AsOfUtcDate,
        long? HandledMessagesSettledWindow,
        AzureUnitCostUnavailableReason? BaseUnitCostReason);

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Unrecognized NimBus:AzureCost:CostType '{CostType}'; falling back to ActualCost.")]
    private static partial void LogUnrecognizedCostType(ILogger logger, string? costType);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Azure cost visibility is enabled but not properly configured: {Error}")]
    private static partial void LogInvalidConfiguration(ILogger logger, string? error);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Azure Cost Management refresh failed unexpectedly for resource group {ResourceGroup}.")]
    private static partial void LogRefreshFailedUnexpectedly(ILogger logger, Exception exception, string resourceGroup);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Failed to read handled message volume from metrics store for unit-cost calculation.")]
    private static partial void LogMetricsReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Failed to read Azure cost resource filter from metadata store; continuing with cached filter.")]
    private static partial void LogResourceFilterReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Updated Azure cost resource exclusion filter (excludedCount={ExcludedCount}).")]
    private static partial void LogResourceFilterUpdated(ILogger logger, int excludedCount);
}
