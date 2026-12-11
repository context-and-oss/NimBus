#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Services.AzureCost;

namespace NimBus.WebApp.Tests.AzureCost;

[TestClass]
public class AzureCostSnapshotServiceTests
{
    private const string SubId = "11111111-2222-3333-4444-555555555555";
    private const string RgName = "rg-nimbus-prod";

    [TestMethod]
    public async Task Disabled_MakesZeroArmCalls()
    {
        var calls = 0;
        var client = new FakeCostClient((_, _) => { calls++; return Task.FromResult(OkResult()); });
        var svc = CreateService(new AzureCostOptions { Enabled = false }, client);

        var status = svc.GetStatus();
        var summary = await svc.GetSummaryAsync(CancellationToken.None);

        Assert.IsFalse(status.Enabled);
        Assert.AreEqual(AzureCostStatusKind.Disabled, summary.Status);
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task InvalidScope_MakesZeroArmCallsAndReturnsNotConfigured()
    {
        var calls = 0;
        var client = new FakeCostClient((_, _) => { calls++; return Task.FromResult(OkResult()); });
        var svc = CreateService(new AzureCostOptions { Enabled = true, SubscriptionId = "bad", ResourceGroupName = RgName }, client);

        var status = svc.GetStatus();
        var summary = await svc.GetSummaryAsync(CancellationToken.None);

        Assert.IsTrue(status.Enabled);
        Assert.IsFalse(status.Configured);
        Assert.AreEqual(AzureCostStatusKind.NotConfigured, summary.Status);
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task Cache_HoldsFor6HoursAndRefetchesAfterTtlUsingTimeProvider()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var client = new FakeCostClient((_, _) => { calls++; return Task.FromResult(OkResult(mtd: calls * 100m)); });
        var svc = CreateService(EnabledOptions(), client, clock: clock);

        var first = await svc.GetSummaryAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(59));
        var cached = await svc.GetSummaryAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(2));
        var refreshed = await svc.GetSummaryAsync(CancellationToken.None);

        Assert.AreEqual(2, calls);
        Assert.AreEqual(100m, first.MonthToDate);
        Assert.AreEqual(100m, cached.MonthToDate);
        Assert.AreEqual(200m, refreshed.MonthToDate);
    }

    [TestMethod]
    public async Task SingleFlight_CoalescesConcurrentCallersAndSurvivesFirstCallerCancel()
    {
        var tcs = new TaskCompletionSource<AzureCostFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var client = new FakeCostClient((_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return tcs.Task;
        });

        var svc = CreateService(EnabledOptions(), client);

        using var cts1 = new CancellationTokenSource();
        var task1 = svc.GetSummaryAsync(cts1.Token);
        await started.Task;
        var task2 = svc.GetSummaryAsync(CancellationToken.None);

        // First caller disconnects; shared upstream call must still finish for caller 2.
        cts1.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => task1);

        tcs.SetResult(OkResult(mtd: 250m));
        var result2 = await task2;

        Assert.AreEqual(1, calls);
        Assert.AreEqual(250m, result2.MonthToDate);
    }

    [TestMethod]
    public async Task ManualRefresh_Enforces15MinCooldownAndRespectsLonger429Backoff()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var nextResult = OkResult(mtd: 100m);
        var client = new FakeCostClient((_, _) => { calls++; return Task.FromResult(nextResult); });
        var svc = CreateService(EnabledOptions(), client, clock: clock);

        await svc.GetSummaryAsync(CancellationToken.None);
        Assert.AreEqual(1, calls);

        // Within 15-minute cooldown -> refused
        clock.Advance(TimeSpan.FromMinutes(10));
        var refused = await svc.RefreshAsync(CancellationToken.None);
        Assert.IsTrue(refused.CooldownActive);
        Assert.AreEqual(1, calls);

        // After 15 minutes -> allowed, returns 429 with 35m retry-after -> serves stale & sets 35m backoff
        clock.Advance(TimeSpan.FromMinutes(6));
        nextResult = AzureCostFetchResult.Failure(AzureCostStatusKind.Throttled, "ActualCost", TimeSpan.FromMinutes(35));
        var throttled = await svc.RefreshAsync(CancellationToken.None);
        Assert.IsFalse(throttled.CooldownActive);
        Assert.IsNotNull(throttled.Snapshot);
        Assert.AreEqual(AzureCostStatusKind.Ok, throttled.Snapshot!.Status);
        Assert.IsTrue(throttled.Snapshot.Stale);
        Assert.AreEqual(AzureCostStaleReason.Throttled, throttled.Snapshot.StaleReason);

        // 20 minutes later: past 15m cooldown, still inside 35m 429 backoff -> MUST stay refused
        clock.Advance(TimeSpan.FromMinutes(20));
        var stillBlocked = await svc.RefreshAsync(CancellationToken.None);
        Assert.IsTrue(stillBlocked.CooldownActive);
        Assert.AreEqual(2, calls);

        // 16 minutes later (total 36m): backoff expired -> refresh succeeds
        clock.Advance(TimeSpan.FromMinutes(16));
        nextResult = OkResult(mtd: 150m);
        var okAgain = await svc.RefreshAsync(CancellationToken.None);
        Assert.IsFalse(okAgain.CooldownActive);
        Assert.IsFalse(okAgain.Snapshot!.Stale);
        Assert.AreEqual(150m, okAgain.Snapshot.MonthToDate);
    }

    [TestMethod]
    public async Task StaleFallback_ExpiresAfter48HoursAndNeverAppliesToForbidden()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero));
        var nextResult = OkResult(mtd: 100m);
        var client = new FakeCostClient((_, _) => Task.FromResult(nextResult));
        var svc = CreateService(EnabledOptions(), client, clock: clock);

        await svc.GetSummaryAsync(CancellationToken.None);

        // 7 hours later, transient error -> stale served (< 48h)
        clock.Advance(TimeSpan.FromHours(7));
        nextResult = AzureCostFetchResult.Failure(AzureCostStatusKind.Error, "ActualCost");
        var stale = await svc.GetSummaryAsync(CancellationToken.None);
        Assert.AreEqual(AzureCostStatusKind.Ok, stale.Status);
        Assert.IsTrue(stale.Stale);
        Assert.AreEqual(AzureCostStaleReason.RefreshFailed, stale.StaleReason);

        // Advance past 48 hours from original fetch -> returns error instead of stale
        clock.Advance(TimeSpan.FromHours(42));
        var expired = await svc.GetSummaryAsync(CancellationToken.None);
        Assert.AreEqual(AzureCostStatusKind.Error, expired.Status);
        Assert.IsFalse(expired.Stale);

        // Forbidden never serves stale even on a fresh snapshot
        clock.Advance(TimeSpan.FromHours(1));
        nextResult = OkResult(mtd: 120m);
        await svc.GetSummaryAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(7));
        nextResult = AzureCostFetchResult.Failure(AzureCostStatusKind.Forbidden, "ActualCost");
        var forbidden = await svc.GetSummaryAsync(CancellationToken.None);
        Assert.AreEqual(AzureCostStatusKind.Forbidden, forbidden.Status);
        Assert.IsFalse(forbidden.Stale);
    }

    [TestMethod]
    public async Task UnitCost_ComputesPerMillionHandledWithLongSumAndRespectsFloorAndRetention()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero));
        var client = new FakeCostClient((_, _) => Task.FromResult(OkResult(settledCost: 300m)));

        // Sum exceeds int.MaxValue when added as long (2 endpoints × 1,500,000,000 = 3,000,000,000)
        var hugeMetrics = new FakeMetricsStore(new EndpointMetricsResult
        {
            Handled =
            [
                new EndpointEventTypeCount { EndpointId = "A", EventTypeId = "E", Count = 1_500_000_000 },
                new EndpointEventTypeCount { EndpointId = "B", EventTypeId = "E", Count = 1_500_000_000 },
            ],
        });
        var svcHuge = CreateService(EnabledOptions(), client, metrics: hugeMetrics, clock: clock);
        var snapHuge = await svcHuge.GetSummaryAsync(CancellationToken.None);
        Assert.AreEqual(3_000_000_000L, snapHuge.HandledMessagesSettledWindow);
        Assert.AreEqual(0.10m, snapHuge.CostPerMillionMessages);
        Assert.IsNull(snapHuge.UnitCostUnavailableReason);

        // Below 50,000 floor -> suppressed
        var lowMetrics = new FakeMetricsStore(new EndpointMetricsResult
        {
            Handled = [new EndpointEventTypeCount { EndpointId = "A", EventTypeId = "E", Count = 12_000 }],
        });
        var svcLow = CreateService(EnabledOptions(), client, metrics: lowMetrics, clock: clock);
        var snapLow = await svcLow.GetSummaryAsync(CancellationToken.None);
        Assert.AreEqual(12_000L, snapLow.HandledMessagesSettledWindow);
        Assert.IsNull(snapLow.CostPerMillionMessages);
        Assert.AreEqual(AzureUnitCostUnavailableReason.BelowVolumeFloor, snapLow.UnitCostUnavailableReason);

        // Short retention (< 30 days) -> suppressed
        var shortRetention = new RetentionPolicy(
            new RetentionPeriods(30, 30, 14, 30),
            _ => null);
        var svcRet = CreateService(EnabledOptions(), client, metrics: hugeMetrics, clock: clock, retention: shortRetention);
        var snapRet = await svcRet.GetSummaryAsync(CancellationToken.None);
        Assert.IsNull(snapRet.CostPerMillionMessages);
        Assert.AreEqual(AzureUnitCostUnavailableReason.RetentionShorterThanWindow, snapRet.UnitCostUnavailableReason);
    }

    private static AzureCostOptions EnabledOptions() => new()
    {
        Enabled = true,
        SubscriptionId = SubId,
        ResourceGroupName = RgName,
        CacheTtlHours = 6,
    };

    private static AzureCostFetchResult OkResult(decimal mtd = 100m, decimal settledCost = 280m) => new(
        AzureCostStatusKind.Ok,
        HasData: true,
        Truncated: false,
        Currency: "USD",
        CostType: "ActualCost",
        MonthToDate: mtd,
        ForecastMonthEnd: mtd * 2.5m,
        Last30DaysTotal: settledCost + 20m,
        SettledWindowCost: settledCost,
        SettledWindowDays: 28,
        DailySeries: [],
        ByService: [],
        ByResource: []);

    private static AzureCostSnapshotService CreateService(
        AzureCostOptions options,
        IAzureCostClient client,
        IMetricsStore? metrics = null,
        TimeProvider? clock = null,
        RetentionPolicy? retention = null) =>
        new(
            Options.Create(options),
            client,
            metrics ?? new FakeMetricsStore(new EndpointMetricsResult()),
            clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero)),
            NullLogger<AzureCostSnapshotService>.Instance,
            retention);

    private sealed class FakeCostClient(Func<DateTimeOffset, CancellationToken, Task<AzureCostFetchResult>> fn) : IAzureCostClient
    {
        public Task<AzureCostFetchResult> FetchResourceGroupCostAsync(
            string subscriptionId, string resourceGroupName, string costType, DateTimeOffset utcNow, CancellationToken cancellationToken) =>
            fn(utcNow, cancellationToken);
    }

    private sealed class FakeMetricsStore(EndpointMetricsResult result) : IMetricsStore
    {
        public Task<EndpointMetricsResult> GetEndpointMetrics(DateTime from) => Task.FromResult(result);
        public Task<EndpointMetricsResult> GetEndpointMetrics(DateTime from, DateTime to) => Task.FromResult(result);
        public Task<EndpointLatencyMetricsResult> GetEndpointLatencyMetrics(DateTime from) => Task.FromResult(new EndpointLatencyMetricsResult());
        public Task<EndpointLatencyMetricsResult> GetEndpointLatencyMetrics(DateTime from, DateTime to) => Task.FromResult(new EndpointLatencyMetricsResult());
        public Task<List<FailedMessageInfo>> GetFailedMessageInsights(DateTime from) => Task.FromResult(new List<FailedMessageInfo>());
        public Task<TimeSeriesResult> GetTimeSeriesMetrics(DateTime from, int substringLength, string bucketLabel) => Task.FromResult(new TimeSeriesResult());
        public Task<EventTypeTimeSeriesResult> GetEventTypeTimeSeriesMetrics(DateTime from, int substringLength, string bucketLabel) => Task.FromResult(new EventTypeTimeSeriesResult());
    }

    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
