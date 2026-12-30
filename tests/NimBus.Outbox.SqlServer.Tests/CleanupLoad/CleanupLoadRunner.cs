#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NimBus.Core.Messages;
using NimBus.Core.Outbox;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

internal interface ICleanupLoadBackend : IAsyncDisposable
{
    Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken cancellationToken);
    Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, CancellationToken cancellationToken);
}

internal interface IArmObserver : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken);
    Task<CleanupObservation> StopAsync(CancellationToken cancellationToken);
}

internal sealed record ArmContext(
    IOutbox WorkloadOutbox, IOutboxClaiming WorkloadClaiming, IOutboxCleanup Cleanup, IArmObserver Observer,
    SentinelSet Sentinels, Func<CancellationToken, Task> StampBoundarySentinelsAsync,
    Func<IEnumerable<string>, CancellationToken, Task<IReadOnlyDictionary<string, OutboxRowSnapshot>>> ReadSnapshotsAsync,
    Func<string, CancellationToken, Task<long>> CountRowsWithPrefixAsync,
    Func<int> ReadWorkloadRetriedDeadlocks, Func<int> ReadCleanupRetriedDeadlocks,
    Func<Func<CancellationToken, Task>, Func<CancellationToken, Task<int>>, CancellationToken, Task<int>>? RunPurgeWithOverlapAsync,
    Func<CancellationToken, Task> DisposeArmAsync);

internal static class CleanupLoadRunner
{
    public static IReadOnlyList<bool> BuildAbbaSchedule(int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        return Enumerable.Range(0, rounds).SelectMany(static _ => new[] { false, true, true, false }).ToArray();
    }

    public static async Task<CleanupLoadReport> RunAsync(ICleanupLoadBackend backend, CleanupLoadOptions options, bool requireConcurrentOverlap = false, CancellationToken ct = default)
    {
        var metadata = await backend.InitializeAsync(options, ct);
        var schedule = BuildAbbaSchedule(options.Rounds);
        var arms = new List<(ArmResult Arm, ArmTelemetryRecorder Recorder)>(schedule.Count);
        for (var i = 0; i < schedule.Count; i++) arms.Add(await RunArmAsync(backend, options, i + 1, (i / 4) + 1, schedule[i], requireConcurrentOverlap, ct));
        return FinalizeReport(metadata, options, arms);
    }

    public static async Task<CleanupLoadReport> RunSingleArmForShortCheckAsync(ICleanupLoadBackend backend, EnvironmentMetadata metadata, CleanupLoadOptions options, CancellationToken ct = default) =>
        FinalizeReport(metadata, options, [await RunArmAsync(backend, options, 1, 1, cleanupEnabled: true, requireConcurrentOverlap: true, ct)]);

    private static CleanupLoadReport FinalizeReport(EnvironmentMetadata metadata, CleanupLoadOptions options, IReadOnlyList<(ArmResult Arm, ArmTelemetryRecorder Recorder)> runs)
    {
        var arms = runs.Select(static r => r.Arm).ToArray();
        var failures = arms.SelectMany(a => a.Verification.Failures.Select(f => $"Arm #{a.ArmIndex}: {f}")).ToList();
        foreach (var arm in arms)
        {
            if (arm.FullArm.SendErrors > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.SendErrors} unrecovered store/sending error(s).");
            if (arm.FullArm.FailedSends > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.FailedSends} failed send(s).");
            if (arm.FullArm.DispatchFailuresRecorded > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.DispatchFailuresRecorded} dispatcher failure(s) recorded.");
            if (arm.FullArm.RepeatedSends > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.RepeatedSends} repeated/duplicate send(s).");
            if (arm.Cleanup is { CleanupErrors: > 0 } c) failures.Add($"Arm #{arm.ArmIndex}: {c.CleanupErrors} cleanup error(s) ({c.CleanupErrorDetail}).");
        }

        return new CleanupLoadReport(metadata, options, AdvisoryThresholds.Default, arms, BuildComparison(runs, options, AdvisoryThresholds.Default), failures.Count == 0, failures);
    }

    private static async Task<(ArmResult Arm, ArmTelemetryRecorder Recorder)> RunArmAsync(
        ICleanupLoadBackend backend, CleanupLoadOptions options, int armIndex, int round, bool cleanupEnabled, bool requireConcurrentOverlap, CancellationToken ct)
    {
        var ctx = await backend.PrepareArmAsync(armIndex, options, ct);
        var sentNotConfirmedIds = ctx.Sentinels.IdsByGroup[SentinelGroup.SentNotConfirmed];
        using var inFlightHold = new InFlightSentinelHolder(ctx.WorkloadOutbox, sentNotConfirmedIds);
        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stopPollingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? producerTask = null, dispatcherTask = null;
        bool observerRunning = false, inFlightHeld = false;

        try
        {
            await inFlightHold.ClaimAndHoldInSenderAsync(ct);
            inFlightHeld = true;

            var survivorIds = ctx.Sentinels.IdsByGroup.Where(kv => kv.Key != SentinelGroup.DispatchedJustOutsideLimit).SelectMany(kv => kv.Value).ToArray();
            var beforeSnapshots = new Dictionary<string, OutboxRowSnapshot>(await ctx.ReadSnapshotsAsync(survivorIds, ct), StringComparer.Ordinal);

            var recorder = new ArmTelemetryRecorder();
            var observingOutbox = new ObservingOutbox(ctx.WorkloadOutbox, ctx.WorkloadClaiming, recorder);
            var dispatcher = new OutboxDispatcher(observingOutbox, new TimedLoadSender(options.SenderLatency, recorder), new OutboxDispatcherOptions { DispatcherId = $"load-arm-{armIndex}" }, logger: null);

            var armStartTicks = Stopwatch.GetTimestamp();
            recorder.SetArmStart(armStartTicks);
            var storedRows = new ConcurrentDictionary<string, OutboxMessage>(StringComparer.Ordinal);
            var storedTimes = new ConcurrentQueue<(string Id, double S, double E)>();

            producerTask = RunProducerAsync(observingOutbox, options, armIndex, armStartTicks, storedRows, storedTimes, producerCts.Token);
            dispatcherTask = RunDispatcherAsync(dispatcher, options.DispatchBatchSize, stopPollingCts.Token, ct);

            if (options.WarmupDuration > TimeSpan.Zero) await Task.Delay(options.WarmupDuration, ct);
            await ctx.StampBoundarySentinelsAsync(ct);
            foreach (var kv in await ctx.ReadSnapshotsAsync(ctx.Sentinels.IdsByGroup[SentinelGroup.DispatchedJustInsideLimit], ct)) beforeSnapshots[kv.Key] = kv.Value;

            double? cleanupStartSec = null, cleanupEndSec = null;
            int cleanupDeleted = 0, cleanupErrors = 0, cleanupDeadlocks = 0;
            string? cleanupErrorDetail = null;
            var extendedForCleanup = false;
            IReadOnlyDictionary<string, OutboxRowSnapshot>? postCleanupSentNotConfirmed = null;

            await ctx.Observer.StartAsync(ct);
            observerRunning = true;
            CleanupObservation? observation = null;

            if (cleanupEnabled)
            {
                var beforeCleanRetried = ctx.ReadCleanupRetriedDeadlocks();
                cleanupStartSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
                try
                {
                    cleanupDeleted = ctx.RunPurgeWithOverlapAsync is not null
                        ? await ctx.RunPurgeWithOverlapAsync(ovCt => RunDeterministicOverlapAsync(observingOutbox, armIndex, armStartTicks, cleanupStartSec.Value, storedRows, storedTimes, ovCt), pCt => ctx.Cleanup.PurgeDispatchedAsync(options.RetentionPeriod, pCt), ct)
                        : await ctx.Cleanup.PurgeDispatchedAsync(options.RetentionPeriod, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    cleanupErrors++;
                    if (SqlServerOutbox.IsDeadlock(ex, includeAppLockDeadlock: false)) cleanupDeadlocks++;
                    cleanupErrorDetail = $"{ex.GetType().Name}: {ex.Message}";
                }

                cleanupEndSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
                observation = await ctx.Observer.StopAsync(ct);
                observerRunning = false;
                postCleanupSentNotConfirmed = await ctx.ReadSnapshotsAsync(sentNotConfirmedIds, ct);
                recorder.SetCleanupRetriedDeadlocks(Math.Max(0, ctx.ReadCleanupRetriedDeadlocks() - beforeCleanRetried));
            }

            var elapsed = Stopwatch.GetElapsedTime(armStartTicks);
            if (elapsed < options.ArmDuration) await Task.Delay(options.ArmDuration - elapsed, ct);
            else if (cleanupEnabled && elapsed > options.ArmDuration + TimeSpan.FromMilliseconds(250)) extendedForCleanup = true;

            postCleanupSentNotConfirmed ??= await ctx.ReadSnapshotsAsync(sentNotConfirmedIds, ct);
            await producerCts.CancelAsync();
            await AwaitQuietlyAsync(producerTask); producerTask = null;
            await stopPollingCts.CancelAsync();
            await AwaitQuietlyAsync(dispatcherTask); dispatcherTask = null;

            var armDurationSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
            if (observerRunning) { observation = await ctx.Observer.StopAsync(ct); observerRunning = false; }
            await inFlightHold.ReleaseAndConfirmAsync(ct); inFlightHeld = false;

            var afterSnapshots = await ctx.ReadSnapshotsAsync(survivorIds, ct);
            var remainingOldSentinels = await ctx.ReadSnapshotsAsync(ctx.Sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit], ct);
            var remainingBulkOld = await ctx.CountRowsWithPrefixAsync(ctx.Sentinels.OldRowPrefix, ct);

            var winStart = cleanupEnabled && cleanupStartSec.HasValue ? cleanupStartSec.Value : options.WarmupDuration.TotalSeconds;
            var winEnd = cleanupEnabled && cleanupEndSec.HasValue ? cleanupEndSec.Value : armDurationSec;
            var overlapStored = storedTimes.Where(x => x.E >= winStart && x.S <= winEnd).Select(x => x.Id).Distinct(StringComparer.Ordinal).Count();
            var overlapConfirmed = recorder.GetConfirmedIdsOverlapping(winStart, winEnd).Count;
            var sentIds = recorder.GetSentIds();
            var confirmedIds = recorder.GetConfirmedIdsOverlapping(0, armDurationSec + 10);
            var liveIds = storedRows.Keys.Concat(sentIds).Concat(confirmedIds).Distinct(StringComparer.Ordinal).ToArray();
            var liveSnapshots = liveIds.Length == 0 ? (IReadOnlyDictionary<string, OutboxRowSnapshot>)new Dictionary<string, OutboxRowSnapshot>(StringComparer.Ordinal) : await ctx.ReadSnapshotsAsync(liveIds, ct);

            var verification = VerifyArm(cleanupEnabled, requireConcurrentOverlap, ctx.Sentinels, beforeSnapshots, afterSnapshots, postCleanupSentNotConfirmed, remainingOldSentinels, remainingBulkOld, cleanupEnabled && cleanupErrors == 0 ? cleanupDeleted : null, storedRows, sentIds, confirmedIds, liveSnapshots, overlapStored, overlapConfirmed);
            var workloadRetried = ctx.ReadWorkloadRetriedDeadlocks();
            var fullArm = recorder.BuildWindow("full-arm", 0, armDurationSec, workloadRetried);
            var steadyWindow = recorder.BuildWindow("steady-window", Math.Min(options.WarmupDuration.TotalSeconds, armDurationSec), armDurationSec, workloadRetried);
            WindowSendMetrics? duringCleanup = null, afterCleanup = null;
            CleanupPhaseMetrics? cleanupMetrics = null;
            if (cleanupEnabled && cleanupStartSec.HasValue && cleanupEndSec.HasValue)
            {
                duringCleanup = recorder.BuildWindow("during-cleanup", cleanupStartSec.Value, cleanupEndSec.Value, 0);
                afterCleanup = recorder.BuildWindow("after-cleanup", cleanupEndSec.Value, armDurationSec, 0);
                var durMs = Math.Max(0.001, (cleanupEndSec.Value - cleanupStartSec.Value) * 1000.0);
                cleanupMetrics = new CleanupPhaseMetrics(durMs, cleanupDeleted, cleanupDeleted / (durMs / 1000.0), cleanupErrors, cleanupDeadlocks, recorder.CleanupRetriedDeadlocks, cleanupErrorDetail, durMs < 500.0 || duringCleanup.RowsSent < 10, observation!);
            }

            return (new ArmResult(armIndex, round, cleanupEnabled, armDurationSec, extendedForCleanup, fullArm, steadyWindow, duringCleanup, afterCleanup, cleanupMetrics, observation!, verification), recorder);
        }
        finally
        {
            await producerCts.CancelAsync();
            await stopPollingCts.CancelAsync();
            if (producerTask is not null) await AwaitQuietlyAsync(producerTask);
            if (dispatcherTask is not null) await AwaitQuietlyAsync(dispatcherTask);
            if (inFlightHeld) { try { await inFlightHold.ReleaseAndConfirmAsync(CancellationToken.None); } catch { } }
            if (observerRunning) { try { await ctx.Observer.StopAsync(CancellationToken.None); } catch { } }
            await ctx.DisposeArmAsync(CancellationToken.None);
        }
    }

    internal static SentinelVerificationResult VerifyArm(
        bool cleanupEnabled, bool requireConcurrentOverlap, SentinelSet sentinels,
        IReadOnlyDictionary<string, OutboxRowSnapshot> before, IReadOnlyDictionary<string, OutboxRowSnapshot> after,
        IReadOnlyDictionary<string, OutboxRowSnapshot> postCleanupInFlight, IReadOnlyDictionary<string, OutboxRowSnapshot> remainingOldSentinels,
        long remainingBulkOld, int? returnedDeleted,
        IReadOnlyDictionary<string, OutboxMessage> storedLiveRows, IReadOnlyCollection<string> sentLiveIds, IReadOnlyCollection<string> confirmedLiveIds,
        IReadOnlyDictionary<string, OutboxRowSnapshot> liveSnapshots, int overlapStoredCount, int overlapConfirmedCount)
    {
        var failures = new List<string>();
        var checkedCount = 0;
        foreach (var (group, ids) in sentinels.IdsByGroup)
        {
            if (group == SentinelGroup.DispatchedJustOutsideLimit) continue;
            foreach (var id in ids)
            {
                checkedCount++;
                if (!before.TryGetValue(id, out var b)) { failures.Add($"Sentinel {group}:{id} missing before arm."); continue; }
                if (group == SentinelGroup.SentNotConfirmed)
                {
                    if (b.DispatchedAtUtc is not null || string.IsNullOrEmpty(b.ClaimedBy)) failures.Add($"Sentinel {group}:{id} not held claimed-unconfirmed.");
                    if (!postCleanupInFlight.TryGetValue(id, out var mid)) failures.Add($"Sentinel {group}:{id} deleted while sent-not-confirmed.");
                    else if (b != mid) failures.Add($"Sentinel {group}:{id} modified while sent-not-confirmed.");
                    if (!after.TryGetValue(id, out var a)) failures.Add($"Sentinel {group}:{id} missing after confirmation.");
                    else if (a.DispatchedAtUtc is null || a.LeaseUntilUtc is not null) failures.Add($"Sentinel {group}:{id} not confirmed with cleared lease.");
                    else if (b with { DispatchedAtUtc = a.DispatchedAtUtc, LeaseUntilUtc = null } != a) failures.Add($"Sentinel {group}:{id} non-dispatch columns altered.");
                    continue;
                }

                if (!after.TryGetValue(id, out var row)) failures.Add($"Sentinel {group}:{id} was deleted.");
                else if (b != row) failures.Add($"Sentinel {group}:{id} changed columns during arm.");
            }
        }

        var outsideIds = sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit];
        var expectedDeleted = cleanupEnabled ? sentinels.OldRowCount + outsideIds.Count : 0;
        if (cleanupEnabled)
        {
            foreach (var id in outsideIds) if (remainingOldSentinels.ContainsKey(id)) failures.Add($"Old sentinel {SentinelGroup.DispatchedJustOutsideLimit}:{id} was NOT deleted.");
            if (remainingBulkOld > 0) failures.Add($"{remainingBulkOld} bulk old rows remained after cleanup.");
            var actualGone = (sentinels.OldRowCount - remainingBulkOld) + (outsideIds.Count - remainingOldSentinels.Count);
            if (returnedDeleted.HasValue && (returnedDeleted.Value != actualGone || returnedDeleted.Value != expectedDeleted))
                failures.Add($"PurgeDispatchedAsync returned {returnedDeleted.Value}, expected {expectedDeleted} (gone: {actualGone}).");
        }
        else
        {
            foreach (var id in outsideIds) if (!remainingOldSentinels.ContainsKey(id)) failures.Add($"Old sentinel {id} disappeared in WITHOUT arm.");
            if (remainingBulkOld != sentinels.OldRowCount) failures.Add($"Expected {sentinels.OldRowCount} bulk old rows in WITHOUT arm, found {remainingBulkOld}.");
        }

        var sentSet = new HashSet<string>(sentLiveIds, StringComparer.Ordinal);
        var confirmedSet = new HashSet<string>(confirmedLiveIds, StringComparer.Ordinal);
        foreach (var (id, expected) in storedLiveRows)
        {
            if (!liveSnapshots.TryGetValue(id, out var actual)) { failures.Add($"Stored live row '{id}' lost or deleted."); continue; }
            if (!ImmutableFieldsMatch(expected, actual)) failures.Add($"Live row '{id}' immutable fields altered.");
            if (actual.DispatchedAtUtc is not null && (!sentSet.Contains(id) || !confirmedSet.Contains(id))) failures.Add($"Live row '{id}' dispatched in table without send+confirm.");
            if (actual.DispatchedAtUtc is not null && actual.LeaseUntilUtc is not null) failures.Add($"Confirmed live row '{id}' still has LeaseUntilUtc.");
        }

        foreach (var id in sentSet) if (!confirmedSet.Contains(id)) failures.Add($"Sent live row '{id}' not confirmed.");
        foreach (var id in confirmedSet)
        {
            if (!sentSet.Contains(id)) failures.Add($"Confirmed live row '{id}' never sent.");
            if (!liveSnapshots.TryGetValue(id, out var row)) failures.Add($"Confirmed live row '{id}' deleted.");
            else if (row.DispatchedAtUtc is null || row.LeaseUntilUtc is not null) failures.Add($"Confirmed live row '{id}' missing DispatchedAtUtc or kept lease.");
        }

        var point4Proven = overlapStoredCount > 0 && overlapConfirmedCount > 0;
        if (cleanupEnabled && requireConcurrentOverlap && !point4Proven)
            failures.Add($"Point 4 not proven: overlap stored={overlapStoredCount}, confirmed={overlapConfirmedCount}.");

        return new SentinelVerificationResult(failures.Count == 0, failures, checkedCount, remainingOldSentinels.Count, remainingBulkOld, expectedDeleted, returnedDeleted, overlapStoredCount, overlapConfirmedCount, point4Proven);
    }

    private static bool ImmutableFieldsMatch(OutboxMessage e, OutboxRowSnapshot a) =>
        string.Equals(e.Id, a.Id, StringComparison.Ordinal) && string.Equals(e.MessageId ?? e.Id, a.MessageId, StringComparison.Ordinal)
        && string.Equals(e.To, a.To, StringComparison.Ordinal) && string.Equals(e.EventTypeId, a.EventTypeId, StringComparison.Ordinal)
        && string.Equals(e.SessionId, a.SessionId, StringComparison.Ordinal) && string.Equals(e.CorrelationId, a.CorrelationId, StringComparison.Ordinal)
        && string.Equals(e.Payload, a.Payload, StringComparison.Ordinal) && e.EnqueueDelayMinutes == a.EnqueueDelayMinutes
        && e.ScheduledEnqueueTimeUtc == a.ScheduledEnqueueTimeUtc && Math.Abs((e.CreatedAtUtc - a.CreatedAtUtc).TotalMilliseconds) <= 10.0;

    private static ComparisonSummary BuildComparison(IReadOnlyList<(ArmResult Arm, ArmTelemetryRecorder Recorder)> runs, CleanupLoadOptions options, AdvisoryThresholds t)
    {
        var without = runs.Where(r => !r.Arm.CleanupEnabled).ToList();
        var with = runs.Where(r => r.Arm.CleanupEnabled).ToList();
        var cleanupDurs = with.Where(r => r.Arm.Cleanup is not null).Select(r => r.Arm.Cleanup!.TotalDurationMs / 1000.0).ToList();
        var matchedDurSec = cleanupDurs.Count > 0 ? LoadStats.ComputeMedianSpread(cleanupDurs).Median : Math.Max(0.001, (options.ArmDuration - options.WarmupDuration).TotalSeconds);
        var warmupSec = options.WarmupDuration.TotalSeconds;

        var withoutMatched = without.Select(r => r.Recorder.BuildWindow("without-matched", warmupSec, Math.Min(r.Arm.ArmDurationSeconds, warmupSec + matchedDurSec), 0)).ToList();
        var withoutMatchedRps = LoadStats.ComputeMedianSpread(withoutMatched.Select(w => w.RowsPerSecond).ToList());
        var withoutSteadyRps = LoadStats.ComputeMedianSpread(without.Select(r => r.Arm.SteadyWindow.RowsPerSecond).ToList());
        var withDuringRps = LoadStats.ComputeMedianSpread(with.Where(r => r.Arm.DuringCleanup is not null).Select(r => r.Arm.DuringCleanup!.RowsPerSecond).ToList());
        var withAfterRps = LoadStats.ComputeMedianSpread(with.Where(r => r.Arm.AfterCleanup is not null).Select(r => r.Arm.AfterCleanup!.RowsPerSecond).ToList());
        var withoutMatchedP99 = LoadStats.ComputeMedianSpread(withoutMatched.Where(w => w.StoreToSentMs.Count > 0).Select(w => w.StoreToSentMs.P99Ms).ToList());
        var withDuringP99 = LoadStats.ComputeMedianSpread(with.Where(r => r.Arm.DuringCleanup is { StoreToSentMs.Count: > 0 }).Select(r => r.Arm.DuringCleanup!.StoreToSentMs.P99Ms).ToList());

        var tooFew = withoutMatched.Count == 0 || with.Count == 0 || withoutMatched.Any(w => w.RowsSent < 10 || w.DurationSeconds < 0.5) || with.Any(r => r.Arm.Cleanup?.EndedTooSoonToIsolate == true);
        double? dropPct = !tooFew && withoutMatchedRps.Median > 0 ? ((withoutMatchedRps.Median - withDuringRps.Median) / withoutMatchedRps.Median) * 100.0 : null;
        double? p99Ratio = !tooFew && withoutMatchedP99.Samples > 0 && withoutMatchedP99.Median > 0 && withDuringP99.Samples > 0 ? withDuringP99.Median / withoutMatchedP99.Median : null;

        var marks = new List<string>();
        if (dropPct > t.MaxThroughputDropPercent) marks.Add(string.Create(CultureInfo.InvariantCulture, $"median during-cleanup throughput dropped {dropPct.Value:F1}% (> {t.MaxThroughputDropPercent:F0}%)"));
        if (p99Ratio > t.MaxP99LatencyMultiplier) marks.Add(string.Create(CultureInfo.InvariantCulture, $"median during-cleanup p99 latency {p99Ratio.Value:F2}x (> {t.MaxP99LatencyMultiplier:F1}x)"));
        if (with.Any(r => r.Arm.ObserverData.TableLockEscalationObserved == true || (r.Arm.ObserverData.IndexLockPromotions ?? 0) > 0)) marks.Add("table lock escalation observed in a cleanup arm");
        if (with.Any(r => (r.Arm.ObserverData.MaxObservedWaitMs ?? 0) > t.MaxObservedBlockingWaitMs)) marks.Add(string.Create(CultureInfo.InvariantCulture, $"observed blocking wait exceeded {t.MaxObservedBlockingWaitMs} ms"));
        if (runs.Any(r => r.Arm.FullArm.SendErrors > 0 || r.Arm.FullArm.SendDeadlocks > 0 || r.Arm.FullArm.FailedSends > 0 || r.Arm.FullArm.DispatchFailuresRecorded > 0 || r.Arm.FullArm.RepeatedSends > 0 || (r.Arm.Cleanup?.CleanupErrors ?? 0) > 0)) marks.Add("error, deadlock, or duplicate send observed");

        return new ComparisonSummary(withoutMatchedRps, withoutSteadyRps, withDuringRps, withAfterRps, withoutMatchedP99, withDuringP99, dropPct, p99Ratio, tooFew, marks);
    }

    private static async Task RunDeterministicOverlapAsync(ObservingOutbox outbox, int armIndex, long armStartTicks, double cleanupStartSec, ConcurrentDictionary<string, OutboxMessage> storedRows, ConcurrentQueue<(string Id, double S, double E)> storedTimes, CancellationToken ct)
    {
        async Task StoreOneAsync(OutboxMessage m)
        {
            var s = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
            await outbox.StoreAsync(m, ct);
            var e = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
            storedRows[m.Id] = m; outbox.Recorder.RecordStored(m.Id, Stopwatch.GetTimestamp()); storedTimes.Enqueue((m.Id, s, e));
        }

        var now = DateTime.UtcNow;
        await StoreOneAsync(CreateOutboxMessage($"live-a{armIndex}-ov-confirm", "live-ov-confirm", now));
        var overlapDisp = new OutboxDispatcher(outbox, new TimedLoadSender(TimeSpan.Zero, outbox.Recorder), new OutboxDispatcherOptions { DispatcherId = $"load-arm-{armIndex}-overlap" }, logger: null);
        for (var i = 0; i < 20 && outbox.Recorder.GetConfirmedIdsOverlapping(cleanupStartSec, Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds + 1).Count == 0; i++)
            if (await overlapDisp.DispatchPendingAsync(10, ct) == 0) await Task.Delay(15, ct);
        await StoreOneAsync(CreateOutboxMessage($"live-a{armIndex}-ov-insert", "live-ov-insert", now));
    }

    private static async Task RunProducerAsync(ObservingOutbox outbox, CleanupLoadOptions options, int armIndex, long armStartTicks, ConcurrentDictionary<string, OutboxMessage> storedRows, ConcurrentQueue<(string Id, double S, double E)> storedTimes, CancellationToken ct)
    {
        var seq = 0;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            var batch = Enumerable.Range(0, options.ProduceBatchSize).Select(_ => { var n = seq++; return CreateOutboxMessage($"live-a{armIndex}-{n:D7}", $"live-s{n % options.SessionCount:D2}", now); }).ToList();
            var s = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
            try
            {
                if (batch.Count == 1) await outbox.StoreAsync(batch[0], ct); else await outbox.StoreBatchAsync(batch, ct);
                var (e, ticks) = (Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds, Stopwatch.GetTimestamp());
                foreach (var msg in batch) { storedRows[msg.Id] = msg; outbox.Recorder.RecordStored(msg.Id, ticks); storedTimes.Enqueue((msg.Id, s, e)); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { }
            await Task.Delay(options.ProduceInterval, ct);
        }
    }

    private static async Task RunDispatcherAsync(OutboxDispatcher dispatcher, int batchSize, CancellationToken stopPolling, CancellationToken hardCancel)
    {
        while (!stopPolling.IsCancellationRequested && !hardCancel.IsCancellationRequested)
        {
            try { if (await dispatcher.DispatchPendingAsync(batchSize, hardCancel) == 0) await Task.Delay(10, stopPolling); }
            catch (OperationCanceledException) when (stopPolling.IsCancellationRequested || hardCancel.IsCancellationRequested) { return; }
            catch (Exception) { try { await Task.Delay(25, stopPolling); } catch (OperationCanceledException) { return; } }
        }
    }

    private static async Task AwaitQuietlyAsync(Task task) { try { await task.WaitAsync(TimeSpan.FromSeconds(15)); } catch { } }

    internal static OutboxMessage CreateOutboxMessage(string id, string sessionId, DateTime createdAtUtc) => new()
    {
        Id = id, MessageId = id, To = "CleanupLoadEndpoint", EventTypeId = "CleanupLoadEvent", SessionId = sessionId, CorrelationId = sessionId, CreatedAtUtc = createdAtUtc,
        Payload = JsonConvert.SerializeObject(new Message { MessageId = id, EventId = id, EventTypeId = "CleanupLoadEvent", SessionId = sessionId, CorrelationId = sessionId, To = "CleanupLoadEndpoint", From = "CleanupLoadProducer", MessageType = MessageType.EventRequest, MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "CleanupLoadEvent", EventJson = "{\"k\":\"v\"}" } } }),
    };

    internal static EnvironmentMetadata CreateEnvironmentMetadata(string mode, string serverVersion, bool? rcsiOn, string targetScope) =>
        new(mode, Environment.MachineName, RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription, serverVersion, rcsiOn, targetScope, DateTimeOffset.UtcNow);

    private sealed class InFlightSentinelHolder(IOutbox outbox, IReadOnlyList<string> targetIds) : IDisposable
    {
        private readonly HashSet<string> _targets = new(targetIds, StringComparer.Ordinal);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task> _tasks = [];

        public async Task ClaimAndHoldInSenderAsync(CancellationToken ct)
        {
            for (var i = 0; i < targetIds.Count; i++)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var dispatcher = new OutboxDispatcher(outbox, new GatedSender(_targets, entered, _release), new OutboxDispatcherOptions { DispatcherId = $"sentinel-inflight-{i}", LeaseDuration = TimeSpan.FromMinutes(30) }, logger: null);
                _tasks.Add(Task.Run(() => dispatcher.DispatchPendingAsync(1, ct), ct));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
        }

        public async Task ReleaseAndConfirmAsync(CancellationToken ct) { _release.TrySetResult(); if (_tasks.Count > 0) await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(15), ct); }
        public void Dispose() => _release.TrySetResult();

        private sealed class GatedSender(HashSet<string> targets, TaskCompletionSource entered, TaskCompletionSource release) : ISender
        {
            public async Task Send(IMessage m, int delay = 0, CancellationToken ct = default) { if (m.MessageId is null || !targets.Contains(m.MessageId)) throw new InvalidOperationException($"Unexpected sentinel '{m.MessageId}'."); entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            public Task Send(IEnumerable<IMessage> ms, int delay = 0, CancellationToken ct = default) => Task.CompletedTask;
            public Task<long> ScheduleMessage(IMessage m, DateTimeOffset t, CancellationToken ct = default) => Task.FromResult(0L);
            public Task CancelScheduledMessage(long seq, CancellationToken ct = default) => Task.CompletedTask;
        }
    }

    internal sealed class ArmTelemetryRecorder
    {
        private long _armStartTicks;
        private int _cleanupRetriedDeadlocks;
        private readonly ConcurrentDictionary<string, long> _storedTicks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _sendCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(double T, double Ms)> _sends = new(), _claims = new(), _confirms = new(), _inserts = new();
        private readonly ConcurrentQueue<(double T, string Kind)> _events = new();
        private readonly ConcurrentQueue<(string Id, double S, double E)> _confirmed = new();

        public int CleanupRetriedDeadlocks => Volatile.Read(ref _cleanupRetriedDeadlocks);
        public void SetCleanupRetriedDeadlocks(int count) => Volatile.Write(ref _cleanupRetriedDeadlocks, count);
        public void SetArmStart(long ticks) => Volatile.Write(ref _armStartTicks, ticks);
        public double ElapsedSec() => Stopwatch.GetElapsedTime(Volatile.Read(ref _armStartTicks)).TotalSeconds;
        public void RecordStored(string id, long ticks) => _storedTicks[id] = ticks;
        public void RecordOp(string op, double timeSec, double ms) => (op == "claim" ? _claims : _inserts).Enqueue((timeSec, ms));
        public void RecordEvent(double timeSec, string kind) => _events.Enqueue((timeSec, kind));
        public void RecordConfirm(double s, double e, double ms, IEnumerable<string> ids) { _confirms.Enqueue((e, ms)); foreach (var id in ids) _confirmed.Enqueue((id, s, e)); }
        public IReadOnlyCollection<string> GetSentIds() => _sendCounts.Keys.ToArray();
        public IReadOnlyList<string> GetConfirmedIdsOverlapping(double s, double e) => _confirmed.Where(c => c.E >= s && c.S <= e).Select(c => c.Id).Distinct(StringComparer.Ordinal).ToArray();

        public void RecordSent(string messageId)
        {
            var now = Stopwatch.GetTimestamp();
            var sec = Stopwatch.GetElapsedTime(Volatile.Read(ref _armStartTicks), now).TotalSeconds;
            if (_sendCounts.AddOrUpdate(messageId, 1, static (_, c) => c + 1) > 1) _events.Enqueue((sec, "repeat"));
            _sends.Enqueue((sec, _storedTicks.TryGetValue(messageId, out var st) ? Math.Max(0, Stopwatch.GetElapsedTime(st, now).TotalMilliseconds) : 0));
        }

        public WindowSendMetrics BuildWindow(string name, double s, double e, int retriedDeadlocks)
        {
            var dur = Math.Max(0.001, e - s);
            var sends = Slice(_sends, s, e);
            var evs = _events.Where(x => x.T >= s && x.T <= e).ToList();
            return new WindowSendMetrics(name, dur, sends.Count, sends.Count / dur, LoadStats.ComputePercentiles(sends), LoadStats.ComputePercentiles(Slice(_claims, s, e)), LoadStats.ComputePercentiles(Slice(_confirms, s, e)), LoadStats.ComputePercentiles(Slice(_inserts, s, e)), evs.Count(x => x.Kind == "error"), evs.Count(x => x.Kind == "deadlock"), retriedDeadlocks, evs.Count(x => x.Kind == "emptyclaim"), evs.Count(x => x.Kind == "dispatchfail"), evs.Count(x => x.Kind == "failedsend"), evs.Count(x => x.Kind == "repeat"));
        }

        private static List<double> Slice(ConcurrentQueue<(double T, double Ms)> q, double s, double e) => q.Where(x => x.T >= s && x.T <= e).Select(x => x.Ms).ToList();
    }

    private sealed class ObservingOutbox(IOutbox inner, IOutboxClaiming claiming, ArmTelemetryRecorder recorder) : IOutbox, IOutboxClaiming
    {
        public ArmTelemetryRecorder Recorder => recorder;
        public Task StoreAsync(OutboxMessage m, CancellationToken ct = default) => TimeAsync("insert", () => inner.StoreAsync(m, ct), false, ct);
        public Task StoreBatchAsync(IEnumerable<OutboxMessage> ms, CancellationToken ct = default) => TimeAsync("insert", () => inner.StoreBatchAsync(ms, ct), false, ct);
        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken ct = default) => inner.GetPendingAsync(batchSize, ct);
        public Task MarkAsDispatchedAsync(string id, CancellationToken ct = default) => inner.MarkAsDispatchedAsync(id, ct);
        public Task MarkAsDispatchedAsync(IEnumerable<string> ids, CancellationToken ct = default) => inner.MarkAsDispatchedAsync(ids, ct);
        public Task ReleaseClaimsAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default) => claiming.ReleaseClaimsAsync(claimantId, ids, ct);
        public Task RecordDispatchFailureAsync(string id, string claimantId, string error, TimeSpan retryDelay, bool park, CancellationToken ct = default) { recorder.RecordEvent(recorder.ElapsedSec(), "dispatchfail"); return claiming.RecordDispatchFailureAsync(id, claimantId, error, retryDelay, park, ct); }

        public async Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(int batchSize, string claimantId, TimeSpan leaseDuration, CancellationToken ct = default)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                var claimed = await claiming.ClaimPendingAsync(batchSize, claimantId, leaseDuration, ct);
                var sec = recorder.ElapsedSec();
                recorder.RecordOp("claim", sec, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (claimed.Count == 0) recorder.RecordEvent(sec, "emptyclaim");
                return claimed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, true); throw; }
        }

        public async Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default)
        {
            var (startSec, start) = (recorder.ElapsedSec(), Stopwatch.GetTimestamp());
            try { var confirmed = await claiming.MarkClaimedAsDispatchedAsync(claimantId, ids, ct); recorder.RecordConfirm(startSec, recorder.ElapsedSec(), Stopwatch.GetElapsedTime(start).TotalMilliseconds, confirmed); return confirmed; }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, false); throw; }
        }

        private async Task TimeAsync(string op, Func<Task> action, bool appLock, CancellationToken ct)
        {
            var start = Stopwatch.GetTimestamp();
            try { await action(); recorder.RecordOp(op, recorder.ElapsedSec(), Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, appLock); throw; }
        }

        private void RecordEx(Exception ex, bool appLock) { var s = recorder.ElapsedSec(); recorder.RecordEvent(s, "error"); if (SqlServerOutbox.IsDeadlock(ex, appLock)) recorder.RecordEvent(s, "deadlock"); }
    }

    private sealed class TimedLoadSender(TimeSpan latency, ArmTelemetryRecorder recorder) : ISender
    {
        public async Task Send(IMessage m, int delay = 0, CancellationToken ct = default) { try { if (latency > TimeSpan.Zero) await Task.Delay(latency, ct); recorder.RecordSent(m.MessageId ?? string.Empty); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { recorder.RecordEvent(recorder.ElapsedSec(), "failedsend"); throw; } }
        public async Task Send(IEnumerable<IMessage> ms, int delay = 0, CancellationToken ct = default) { foreach (var m in ms) await Send(m, delay, ct); }
        public Task<long> ScheduleMessage(IMessage m, DateTimeOffset t, CancellationToken ct = default) => Task.FromResult(0L);
        public Task CancelScheduledMessage(long seq, CancellationToken ct = default) => Task.CompletedTask;
    }
}
