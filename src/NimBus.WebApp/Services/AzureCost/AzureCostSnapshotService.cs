using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NimBus.MessageStore.Abstractions;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>
/// Dedicated singleton snapshot service for Azure Cost Management data.
/// Replaces <see cref="IStoreResultCache"/> for cost queries because TTL depends on the ARM
/// outcome, negative/backoff states must be cached, expiry uses injectable <see cref="TimeProvider"/>,
/// and manual refreshes must check cooldown atomically with the single-flight task.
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
    internal const long MinHandledMessagesForUnitCost = 50_000;
    internal const int SettledWindowDays = 28;
    internal const int MinimumRetentionDays = 30;

    private readonly AzureCostOptions _options;
    private readonly IAzureCostClient _client;
    private readonly IMetricsStore _metricsStore;
    private readonly TimeProvider _timeProvider;
    private readonly RetentionPolicy? _retentionPolicy;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<AzureCostSnapshotService> _logger;

    private readonly object _gate = new();
    private AzureCostSnapshot? _currentEntry;
    private DateTimeOffset _currentExpiresAtUtc;
    private AzureCostSnapshot? _lastGoodSnapshot;
    private DateTimeOffset? _lastGoodFetchedAtUtc;
    private DateTimeOffset? _lastAttemptAtUtc;
    private DateTimeOffset? _throttleBackoffUntilUtc;
    private Task<AzureCostSnapshot>? _inFlight;

    public AzureCostSnapshotService(
        IOptions<AzureCostOptions> options,
        IAzureCostClient client,
        IMetricsStore metricsStore,
        TimeProvider timeProvider,
        ILogger<AzureCostSnapshotService> logger,
        RetentionPolicy? retentionPolicy = null,
        IConfiguration? configuration = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _metricsStore = metricsStore ?? throw new ArgumentNullException(nameof(metricsStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _retentionPolicy = retentionPolicy;
        _configuration = configuration;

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

    public Task<AzureCostSnapshot> GetSummaryAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return Task.FromResult(CreateStaticSnapshot(AzureCostStatusKind.Disabled, scope: null));

        if (!_options.TryGetValidatedScope(out var subId, out var rgName, out _))
            return Task.FromResult(CreateStaticSnapshot(AzureCostStatusKind.NotConfigured, scope: null));

        Task<AzureCostSnapshot> task;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (_currentEntry is not null && now < _currentExpiresAtUtc)
                return Task.FromResult(_currentEntry);

            if (_inFlight is not null)
            {
                task = _inFlight;
            }
            else
            {
                _lastAttemptAtUtc = now;
                task = StartFetchLocked(subId, rgName, now);
            }
        }

        return task.WaitAsync(cancellationToken);
    }

    public async Task<AzureCostRefreshResult> RefreshAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return new AzureCostRefreshResult(false, null, CreateStaticSnapshot(AzureCostStatusKind.Disabled, scope: null));

        if (!_options.TryGetValidatedScope(out var subId, out var rgName, out _))
            return new AzureCostRefreshResult(false, null, CreateStaticSnapshot(AzureCostStatusKind.NotConfigured, scope: null));

        Task<AzureCostSnapshot> task;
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

        var snapshot = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new AzureCostRefreshResult(CooldownActive: false, NextRefreshAllowedAtUtc: snapshot.NextRefreshAllowedAtUtc, Snapshot: snapshot);
    }

    private Task<AzureCostSnapshot> StartFetchLocked(string subscriptionId, string resourceGroupName, DateTimeOffset startedAtUtc)
    {
        // Assign _inFlight to the TCS task BEFORE starting the async fetch so that even if
        // _client completes synchronously (e.g. unit tests), clearing _inFlight inside
        // ExecuteFetchAsync happens AFTER assignment and never leaves a stale completed task.
        var tcs = new TaskCompletionSource<AzureCostSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inFlight = tcs.Task;
        _ = RunFetchAsync(tcs, subscriptionId, resourceGroupName, startedAtUtc);
        return tcs.Task;
    }

    private async Task RunFetchAsync(
        TaskCompletionSource<AzureCostSnapshot> tcs,
        string subscriptionId,
        string resourceGroupName,
        DateTimeOffset startedAtUtc)
    {
        try
        {
            var snapshot = await ExecuteFetchAsync(subscriptionId, resourceGroupName, startedAtUtc).ConfigureAwait(false);
            tcs.TrySetResult(snapshot);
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

    private async Task<AzureCostSnapshot> ExecuteFetchAsync(string subscriptionId, string resourceGroupName, DateTimeOffset startedAtUtc)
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
                    ByResource: fetched.ByResource);

                _currentEntry = snapshot;
                _currentExpiresAtUtc = expiresAt;
                _lastGoodSnapshot = snapshot;
                _lastGoodFetchedAtUtc = completedAtUtc;
                return snapshot;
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
                && _lastGoodSnapshot is not null
                && _lastGoodFetchedAtUtc is { } lastGoodAt
                && (completedAtUtc - lastGoodAt) <= MaxStaleAge)
            {
                var staleReason = fetched.Status == AzureCostStatusKind.Throttled
                    ? AzureCostStaleReason.Throttled
                    : AzureCostStaleReason.RefreshFailed;

                var staleSnapshot = _lastGoodSnapshot with
                {
                    Stale = true,
                    StaleReason = staleReason,
                    ExpiresAtUtc = backoffUntil,
                    NextRefreshAllowedAtUtc = nextAllowed,
                };

                _currentEntry = staleSnapshot;
                _currentExpiresAtUtc = backoffUntil;
                return staleSnapshot;
            }

            var errorSnapshot = CreateStaticSnapshot(
                fetched.Status,
                scope,
                fetchedAtUtc: completedAtUtc,
                expiresAtUtc: backoffUntil,
                nextRefreshAllowedAtUtc: nextAllowed);

            _currentEntry = errorSnapshot;
            _currentExpiresAtUtc = backoffUntil;
            return errorSnapshot;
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
            ByResource: []);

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

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Unrecognized NimBus:AzureCost:CostType '{CostType}'; falling back to ActualCost.")]
    private static partial void LogUnrecognizedCostType(ILogger logger, string? costType);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Azure cost visibility is enabled but not properly configured: {Error}")]
    private static partial void LogInvalidConfiguration(ILogger logger, string? error);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Azure Cost Management refresh failed unexpectedly for resource group {ResourceGroup}.")]
    private static partial void LogRefreshFailedUnexpectedly(ILogger logger, Exception exception, string resourceGroup);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Failed to read handled message volume from metrics store for unit-cost calculation.")]
    private static partial void LogMetricsReadFailed(ILogger logger, Exception exception);
}
