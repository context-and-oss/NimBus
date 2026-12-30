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
    string TargetDescription { get; }
    void MarkUnsafeToDrop(string reason);
    Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken cancellationToken);
    Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, Action<EventKind> recordRetriedDeadlock, CancellationToken cancellationToken);
}

internal interface IArmObserver : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken);
    Task<CleanupObservation> StopAsync(TimeSpan shutdownTimeout, CancellationToken cancellationToken);
}

internal sealed record ArmContext(
    IOutbox WorkloadOutbox, IOutboxClaiming WorkloadClaiming, IOutboxCleanup Cleanup, IArmObserver Observer,
    SentinelSet Sentinels, long BoundaryStampedTicks,
    Func<IEnumerable<string>, CancellationToken, Task<IReadOnlyDictionary<string, OutboxRowSnapshot>>> ReadSnapshotsAsync,
    Func<string, CancellationToken, Task<long>> CountRowsWithPrefixAsync,
    Func<Func<CancellationToken, Task>, Func<CancellationToken, Task<int>>, CancellationToken, Task<int>>? RunPurgeWithOverlapAsync);

internal static class CleanupLoadRunner
{
    internal const double MinComparableWindowSec = 2.0;
    internal static readonly TimeSpan MaxBoundaryAgeBeforePurge = TimeSpan.FromSeconds(30);

    public static IReadOnlyList<bool> BuildAbbaSchedule(int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        return Enumerable.Range(0, rounds).SelectMany(static _ => new[] { false, true, true, false }).ToArray();
    }

    public static async Task<CleanupLoadReport> RunAsync(ICleanupLoadBackend backend, CleanupLoadOptions options, bool requireConcurrentOverlap = false, CancellationToken ct = default)
    {
        var metadata = await backend.InitializeAsync(options, ct);
        if (options.MaxRunDuration > CleanupLoadOptions.MaxAllowedRunDuration)
            return InvalidReport(metadata, options, $"MaxRunDuration ({options.MaxRunDuration}) exceeds safe held-sender limit ({CleanupLoadOptions.MaxAllowedRunDuration}).");

        using var runLimitCts = new CancellationTokenSource(options.MaxRunDuration);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, runLimitCts.Token);

        var schedule = BuildAbbaSchedule(options.Rounds);
        var runs = new List<(ArmResult Arm, ArmEventLog Log, double WarmupEndSec, double? CleanupStartSec, double? CleanupEndSec)>(schedule.Count);
        for (var i = 0; i < schedule.Count; i++)
        {
            var run = await RunArmAsync(backend, options, i + 1, (i / 4) + 1, schedule[i], requireConcurrentOverlap, runLimitCts, linkedCts.Token);
            runs.Add(run);
            if (run.Arm.InvalidReason is not null) break;
        }

        return FinalizeReport(metadata, options, runs);
    }

    public static async Task<CleanupLoadReport> RunSingleArmForShortCheckAsync(ICleanupLoadBackend backend, EnvironmentMetadata metadata, CleanupLoadOptions options, CancellationToken ct = default)
    {
        using var runLimitCts = new CancellationTokenSource(options.MaxRunDuration);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, runLimitCts.Token);
        return FinalizeReport(metadata, options, [await RunArmAsync(backend, options, 1, 1, cleanupEnabled: true, requireConcurrentOverlap: true, runLimitCts, linkedCts.Token)]);
    }

    private static CleanupLoadReport InvalidReport(EnvironmentMetadata metadata, CleanupLoadOptions options, string reason) =>
        new(metadata, options, AdvisoryThresholds.Default, [], new ComparisonSummary(new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), null, null, true, []), RunOutcome.Invalid, [], [reason]);

    private static CleanupLoadReport FinalizeReport(EnvironmentMetadata metadata, CleanupLoadOptions options, IReadOnlyList<(ArmResult Arm, ArmEventLog Log, double WarmupEndSec, double? CleanupStartSec, double? CleanupEndSec)> runs)
    {
        var arms = runs.Select(static r => r.Arm).ToArray();
        var invalidReasons = arms.Where(a => a.InvalidReason is not null).Select(a => $"Arm #{a.ArmIndex}: {a.InvalidReason}").ToList();
        var failures = new List<string>();
        foreach (var r in runs)
        {
            var a = r.Arm;
            if (a.Verification is not null) failures.AddRange(a.Verification.Failures.Select(f => $"Arm #{a.ArmIndex}: {f}"));
            var full = r.Log.BuildWindow("all", 0, a.TotalArmSeconds + 1);
            if (full.SendErrors > 0) failures.Add($"Arm #{a.ArmIndex}: {full.SendErrors} unrecovered store/sending error(s).");
            if (full.FailedSends > 0) failures.Add($"Arm #{a.ArmIndex}: {full.FailedSends} failed send(s).");
            if (full.DispatchFailuresRecorded > 0) failures.Add($"Arm #{a.ArmIndex}: {full.DispatchFailuresRecorded} dispatcher failure(s) recorded.");
            if (full.RepeatedSends > 0) failures.Add($"Arm #{a.ArmIndex}: {full.RepeatedSends} repeated/duplicate send(s).");
            if (a.Cleanup is { CleanupErrors: > 0 } c) failures.Add($"Arm #{a.ArmIndex}: {c.CleanupErrors} cleanup error(s) ({c.CleanupErrorDetail}).");
        }

        var outcome = invalidReasons.Count > 0 ? RunOutcome.Invalid : failures.Count > 0 ? RunOutcome.Failed : RunOutcome.Passed;
        return new CleanupLoadReport(metadata, options, AdvisoryThresholds.Default, arms, BuildComparison(runs, options, AdvisoryThresholds.Default), outcome, failures, invalidReasons);
    }

    private static async Task<(ArmResult Arm, ArmEventLog Log, double WarmupEndSec, double? CleanupStartSec, double? CleanupEndSec)> RunArmAsync(
        ICleanupLoadBackend backend, CleanupLoadOptions options, int armIndex, int round, bool cleanupEnabled, bool requireConcurrentOverlap, CancellationTokenSource runLimitCts, CancellationToken ct)
    {
        var eventLog = new ArmEventLog();
        var ctx = await backend.PrepareArmAsync(armIndex, options, kind => eventLog.RecordPoint(kind), ct);
        var startedTasks = new List<(string Name, Task Task)>();
        var sentNotConfirmedIds = ctx.Sentinels.IdsByGroup[SentinelGroup.SentNotConfirmed];
        using var inFlightHold = new InFlightSentinelHolder(ctx.WorkloadOutbox, sentNotConfirmedIds, startedTasks);
        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stopPollingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var hardCancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var (armStartTicks, warmupEndSec, measuredEndSec, extendedForCleanup, observerRunning) = (Stopwatch.GetTimestamp(), 0.0, 0.0, false, false);
        eventLog.SetArmStart(armStartTicks);
        double? cleanupStartSec = null, cleanupEndSec = null;
        int? returnedDeleted = null;
        int cleanupErrors = 0, cleanupDeadlocks = 0;
        string? cleanupErrorDetail = null, invalidReason = null;
        CleanupObservation? observation = null;
        SentinelVerificationResult? verification = null;
        IReadOnlyDictionary<string, OutboxRowSnapshot>? postCleanupSentNotConfirmed = null;
        Dictionary<string, OutboxRowSnapshot>? beforeSnapshots = null;
        string[]? survivorIds = null;
        var storedRows = new ConcurrentDictionary<string, OutboxMessage>(StringComparer.Ordinal);

        try
        {
            await inFlightHold.ClaimAndHoldInSenderAsync(hardCancelCts.Token);
            survivorIds = ctx.Sentinels.IdsByGroup.Where(kv => kv.Key != SentinelGroup.DispatchedJustOutsideLimit).SelectMany(kv => kv.Value).ToArray();
            beforeSnapshots = new Dictionary<string, OutboxRowSnapshot>(await ctx.ReadSnapshotsAsync(survivorIds, ct), StringComparer.Ordinal);
            var observingOutbox = new ObservingOutbox(ctx.WorkloadOutbox, ctx.WorkloadClaiming, eventLog);
            var dispatcher = new OutboxDispatcher(observingOutbox, new TimedLoadSender(options.SenderLatency, eventLog), new OutboxDispatcherOptions { DispatcherId = $"load-arm-{armIndex}" }, logger: null);
            startedTasks.Add(("producer", RunProducerAsync(observingOutbox, options, armIndex, storedRows, producerCts.Token)));
            startedTasks.Add(("dispatcher", RunDispatcherAsync(dispatcher, options.DispatchBatchSize, stopPollingCts.Token, hardCancelCts.Token)));

            if (options.WarmupDuration > TimeSpan.Zero) await Task.Delay(options.WarmupDuration, ct);
            warmupEndSec = eventLog.ElapsedSec();
            var boundaryAge = Stopwatch.GetElapsedTime(ctx.BoundaryStampedTicks);
            if (cleanupEnabled && boundaryAge >= MaxBoundaryAgeBeforePurge)
            {
                invalidReason = string.Create(CultureInfo.InvariantCulture, $"Boundary sentinels were stamped {boundaryAge.TotalSeconds:F1}s before purge start (>= {MaxBoundaryAgeBeforePurge.TotalSeconds:F0}s limit).");
            }
            else
            {
                await ctx.Observer.StartAsync(ct); observerRunning = true;
                if (cleanupEnabled)
                {
                    cleanupStartSec = eventLog.ElapsedSec();
                    try
                    {
                        returnedDeleted = ctx.RunPurgeWithOverlapAsync is not null
                            ? await ctx.RunPurgeWithOverlapAsync(ovCt => RunDeterministicOverlapAsync(observingOutbox, armIndex, cleanupStartSec.Value, storedRows, ovCt), pCt => ctx.Cleanup.PurgeDispatchedAsync(options.RetentionPeriod, pCt), ct)
                            : await ctx.Cleanup.PurgeDispatchedAsync(options.RetentionPeriod, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        cleanupErrors++;
                        if (SqlServerOutbox.IsDeadlock(ex, includeAppLockDeadlock: false)) cleanupDeadlocks++;
                        cleanupErrorDetail = $"{ex.GetType().Name}: {ex.Message}";
                    }

                    cleanupEndSec = eventLog.ElapsedSec();
                    observation = await ctx.Observer.StopAsync(options.ShutdownTimeout, ct); observerRunning = false;
                    postCleanupSentNotConfirmed = await ctx.ReadSnapshotsAsync(sentNotConfirmedIds, ct);
                }

                var targetEnd = warmupEndSec + options.MeasuredDuration.TotalSeconds;
                var nowSec = eventLog.ElapsedSec();
                if (nowSec < targetEnd) await Task.Delay(TimeSpan.FromSeconds(targetEnd - nowSec), ct);
                else if (cleanupEnabled && nowSec > targetEnd + 0.25) extendedForCleanup = true;
                measuredEndSec = eventLog.ElapsedSec();
                if (observerRunning) { observation = await ctx.Observer.StopAsync(options.ShutdownTimeout, ct); observerRunning = false; }
                postCleanupSentNotConfirmed ??= await ctx.ReadSnapshotsAsync(sentNotConfirmedIds, ct);
            }
        }
        catch (OperationCanceledException) when (runLimitCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            invalidReason = $"Total run limit ({options.MaxRunDuration}) exceeded before held-sender lease window.";
        }
        finally
        {
            await producerCts.CancelAsync(); await stopPollingCts.CancelAsync(); inFlightHold.Release();
            if (observerRunning) { try { observation ??= await ctx.Observer.StopAsync(options.ShutdownTimeout, CancellationToken.None); } catch (TimeoutException ex) { invalidReason ??= ex.Message; backend.MarkUnsafeToDrop(invalidReason); } catch { } }
            var hung = await AwaitAllStartedTasksAsync(startedTasks, hardCancelCts, options.ShutdownTimeout);
            if (hung.Count > 0) { invalidReason = $"Task(s) [{string.Join(", ", hung)}] did not stop within {options.ShutdownTimeout.TotalSeconds:F1}s; leaving {backend.TargetDescription} intact."; backend.MarkUnsafeToDrop(invalidReason); }
        }

        var totalArmSec = eventLog.ElapsedSec();
        if (measuredEndSec <= warmupEndSec) measuredEndSec = totalArmSec;
        long observedGone = 0;
        if (invalidReason is null && beforeSnapshots is not null && survivorIds is not null)
        {
            var afterSnapshots = await ctx.ReadSnapshotsAsync(survivorIds, ct);
            var remainingOldSentinels = await ctx.ReadSnapshotsAsync(ctx.Sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit], ct);
            var remainingBulkOld = await ctx.CountRowsWithPrefixAsync(ctx.Sentinels.OldRowPrefix, ct);
            observedGone = (ctx.Sentinels.OldRowCount - remainingBulkOld) + (ctx.Sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit].Count - remainingOldSentinels.Count);
            var overlapStored = cleanupEnabled && cleanupStartSec.HasValue && cleanupEndSec.HasValue ? eventLog.CountStrictInside(EventKind.Insert, cleanupStartSec.Value, cleanupEndSec.Value) : 0;
            var overlapConfirmed = cleanupEnabled && cleanupStartSec.HasValue && cleanupEndSec.HasValue ? eventLog.CountStrictInside(EventKind.Confirm, cleanupStartSec.Value, cleanupEndSec.Value) : 0;
            var (sentIds, confirmedIds) = (eventLog.GetRowIds(EventKind.Send), eventLog.GetRowIds(EventKind.Confirm));
            var liveIds = storedRows.Keys.Concat(sentIds).Concat(confirmedIds).Distinct(StringComparer.Ordinal).ToArray();
            var liveSnapshots = liveIds.Length == 0 ? (IReadOnlyDictionary<string, OutboxRowSnapshot>)new Dictionary<string, OutboxRowSnapshot>(StringComparer.Ordinal) : await ctx.ReadSnapshotsAsync(liveIds, ct);
            verification = VerifyArm(cleanupEnabled, requireConcurrentOverlap, ctx.Sentinels, beforeSnapshots, afterSnapshots, postCleanupSentNotConfirmed!, remainingOldSentinels, remainingBulkOld, returnedDeleted, observedGone, storedRows, sentIds, confirmedIds, liveSnapshots, overlapStored, overlapConfirmed);
        }

        var steadyWindow = eventLog.BuildWindow("steady-window", warmupEndSec, measuredEndSec);
        WindowSendMetrics? duringCleanup = null, afterCleanup = null;
        CleanupPhaseMetrics? cleanupMetrics = null;
        if (cleanupEnabled && cleanupStartSec.HasValue && cleanupEndSec.HasValue && observation is not null)
        {
            duringCleanup = eventLog.BuildWindow("during-cleanup", cleanupStartSec.Value, cleanupEndSec.Value);
            if (cleanupEndSec.Value < measuredEndSec - 0.01) afterCleanup = eventLog.BuildWindow("after-cleanup", cleanupEndSec.Value, measuredEndSec);
            var durMs = Math.Max(0.001, (cleanupEndSec.Value - cleanupStartSec.Value) * 1000.0);
            var countFromTable = cleanupErrors > 0;
            var deletedCount = countFromTable ? observedGone : (returnedDeleted ?? 0);
            cleanupMetrics = new CleanupPhaseMetrics(durMs, deletedCount, countFromTable ? null : deletedCount / (durMs / 1000.0), countFromTable, cleanupErrors, cleanupDeadlocks, eventLog.CountInWindow(EventKind.CleanupRetriedDeadlock, cleanupStartSec.Value, cleanupEndSec.Value), cleanupErrorDetail, (durMs / 1000.0) < MinComparableWindowSec || duringCleanup.RowsSent < 10, observation);
        }

        return (new ArmResult(armIndex, round, cleanupEnabled, Math.Max(0, measuredEndSec - warmupEndSec), totalArmSec, extendedForCleanup, steadyWindow, duringCleanup, afterCleanup, cleanupMetrics, observation, verification, invalidReason), eventLog, warmupEndSec, cleanupStartSec, cleanupEndSec);
    }

    private static async Task<List<string>> AwaitAllStartedTasksAsync(List<(string Name, Task Task)> tasks, CancellationTokenSource hardCancelCts, TimeSpan shutdownTimeout)
    {
        if (tasks.Count == 0) return [];
        var grace = TimeSpan.FromMilliseconds(Math.Max(50, shutdownTimeout.TotalMilliseconds / 2));
        var all = Task.WhenAll(tasks.Select(static t => t.Task));
        try { await all.WaitAsync(grace); return []; } catch (TimeoutException) { } catch { return []; }
        await hardCancelCts.CancelAsync();
        try { await all.WaitAsync(shutdownTimeout - grace); return []; } catch (TimeoutException) { } catch { return []; }
        return tasks.Where(static t => !t.Task.IsCompleted).Select(static t => t.Name).ToList();
    }

    internal static SentinelVerificationResult VerifyArm(
        bool cleanupEnabled, bool requireConcurrentOverlap, SentinelSet sentinels,
        IReadOnlyDictionary<string, OutboxRowSnapshot> before, IReadOnlyDictionary<string, OutboxRowSnapshot> after,
        IReadOnlyDictionary<string, OutboxRowSnapshot> postCleanupInFlight, IReadOnlyDictionary<string, OutboxRowSnapshot> remainingOldSentinels,
        long remainingBulkOld, int? returnedDeleted, long observedGone,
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
            if (returnedDeleted.HasValue && (returnedDeleted.Value != observedGone || returnedDeleted.Value != expectedDeleted))
                failures.Add($"PurgeDispatchedAsync returned {returnedDeleted.Value}, expected {expectedDeleted} (gone: {observedGone}).");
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
            if (!LiveImmutableColumnsMatch(expected, actual)) failures.Add($"Live row '{id}' immutable fields altered.");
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
            failures.Add($"Point 4 not proven: strict overlap stored={overlapStoredCount}, confirmed={overlapConfirmedCount}.");

        return new SentinelVerificationResult(failures.Count == 0, failures, checkedCount, remainingOldSentinels.Count, remainingBulkOld, expectedDeleted, returnedDeleted, observedGone, overlapStoredCount, overlapConfirmedCount, point4Proven);
    }

    private static bool LiveImmutableColumnsMatch(OutboxMessage e, OutboxRowSnapshot a) =>
        Math.Abs((e.CreatedAtUtc - a.CreatedAtUtc).TotalMilliseconds) <= 10.0 && a.AttemptCount is null or 0
        && new OutboxRowSnapshot(e.Id, e.MessageId ?? e.Id, e.To, e.EventTypeId, e.SessionId, e.CorrelationId, e.Payload, e.EnqueueDelayMinutes, e.ScheduledEnqueueTimeUtc, a.CreatedAtUtc, a.DispatchedAtUtc, e.TraceParent, e.TraceState, a.SequenceNumber, a.AttemptCount, null, null, null, a.LeaseUntilUtc, a.ClaimedBy) == a;

    private static ComparisonSummary BuildComparison(IReadOnlyList<(ArmResult Arm, ArmEventLog Log, double WarmupEndSec, double? CleanupStartSec, double? CleanupEndSec)> runs, CleanupLoadOptions options, AdvisoryThresholds t)
    {
        var withoutMatched = new List<WindowSendMetrics>();
        var withMatched = new List<WindowSendMetrics>();
        var tooFew = false;

        foreach (var grp in runs.GroupBy(static r => r.Arm.Round))
        {
            var wOut = grp.Where(r => !r.Arm.CleanupEnabled && r.Arm.InvalidReason is null).ToList();
            var wIn = grp.Where(r => r.Arm.CleanupEnabled && r.Arm.InvalidReason is null && r.CleanupStartSec.HasValue && r.CleanupEndSec.HasValue).ToList();
            if (wOut.Count == 0 || wIn.Count == 0) { tooFew = true; continue; }

            var cleanDurs = wIn.Select(r => r.CleanupEndSec!.Value - r.CleanupStartSec!.Value).ToList();
            var l = Math.Min(LoadStats.ComputeMedianSpread(cleanDurs).Median, options.MeasuredDuration.TotalSeconds);
            if (l < MinComparableWindowSec) tooFew = true;

            foreach (var r in wOut) { var w = r.Log.BuildWindow("without-matched", r.WarmupEndSec, r.WarmupEndSec + l); withoutMatched.Add(w); if (w.RowsSent < 10) tooFew = true; }
            foreach (var r in wIn) { var w = r.Log.BuildWindow("with-matched", r.CleanupStartSec!.Value, r.CleanupStartSec.Value + l); withMatched.Add(w); if (w.RowsSent < 10) tooFew = true; }
        }

        var withoutRps = LoadStats.ComputeMedianSpread(withoutMatched.Select(w => w.RowsPerSecond).ToList());
        var withRps = LoadStats.ComputeMedianSpread(withMatched.Select(w => w.RowsPerSecond).ToList());
        var afterRps = LoadStats.ComputeMedianSpread(runs.Where(r => r.Arm.AfterCleanup is not null).Select(r => r.Arm.AfterCleanup!.RowsPerSecond).ToList());
        var withoutP99 = LoadStats.ComputeMedianSpread(withoutMatched.Where(w => w.StoreToSentMs.Count > 0).Select(w => w.StoreToSentMs.P99Ms).ToList());
        var withP99 = LoadStats.ComputeMedianSpread(withMatched.Where(w => w.StoreToSentMs.Count > 0).Select(w => w.StoreToSentMs.P99Ms).ToList());

        if (withoutMatched.Count == 0 || withMatched.Count == 0) tooFew = true;
        double? changePct = !tooFew && withoutRps.Median > 0 ? ((withRps.Median - withoutRps.Median) / withoutRps.Median) * 100.0 : null;
        double? p99Ratio = !tooFew && withoutP99.Samples > 0 && withoutP99.Median > 0 && withP99.Samples > 0 ? withP99.Median / withoutP99.Median : null;

        var marks = new List<string>();
        if (changePct.HasValue && -changePct.Value > t.MaxThroughputDropPercent) marks.Add(string.Create(CultureInfo.InvariantCulture, $"matched-window throughput changed {changePct.Value:+0.0;-0.0;0.0}% (drop > {t.MaxThroughputDropPercent:F0}%)"));
        if (p99Ratio > t.MaxP99LatencyMultiplier) marks.Add(string.Create(CultureInfo.InvariantCulture, $"matched-window p99 latency {p99Ratio.Value:F2}x (> {t.MaxP99LatencyMultiplier:F1}x)"));
        if (runs.Any(r => r.Arm.CleanupEnabled && (r.Arm.ObserverData?.TableLockEscalationObserved == true || (r.Arm.ObserverData?.IndexLockPromotions ?? 0) > 0))) marks.Add("table lock escalation observed in a cleanup arm");
        if (runs.Any(r => r.Arm.CleanupEnabled && (r.Arm.ObserverData?.MaxObservedWaitMs ?? 0) > t.MaxObservedBlockingWaitMs)) marks.Add(string.Create(CultureInfo.InvariantCulture, $"observed blocking wait exceeded {t.MaxObservedBlockingWaitMs} ms"));
        if (runs.Any(r => { var all = r.Log.BuildWindow("all", 0, r.Arm.TotalArmSeconds + 1); return all.SendErrors > 0 || all.SendDeadlocks > 0 || all.RetriedDeadlocks > 0 || all.FailedSends > 0 || all.DispatchFailuresRecorded > 0 || all.RepeatedSends > 0 || (r.Arm.Cleanup?.CleanupErrors ?? 0) > 0 || (r.Arm.Cleanup?.CleanupRetriedDeadlocks ?? 0) > 0; }))
            marks.Add("error, deadlock, retried deadlock, or duplicate send observed");

        return new ComparisonSummary(withoutRps, withRps, afterRps, withoutP99, withP99, changePct, p99Ratio, tooFew, marks);
    }

    private static async Task RunDeterministicOverlapAsync(ObservingOutbox outbox, int armIndex, double cleanupStartSec, ConcurrentDictionary<string, OutboxMessage> storedRows, CancellationToken ct)
    {
        async Task StoreOneAsync(OutboxMessage m) { await outbox.StoreAsync(m, ct); storedRows[m.Id] = m; }
        var now = DateTime.UtcNow;
        await StoreOneAsync(CreateOutboxMessage($"live-a{armIndex}-ov-confirm", "live-ov-confirm", now));
        var overlapDisp = new OutboxDispatcher(outbox, new TimedLoadSender(TimeSpan.Zero, outbox.Log), new OutboxDispatcherOptions { DispatcherId = $"load-arm-{armIndex}-overlap" }, logger: null);
        for (var i = 0; i < 20 && outbox.Log.CountStrictInside(EventKind.Confirm, cleanupStartSec, outbox.Log.ElapsedSec() + 1) == 0; i++) if (await overlapDisp.DispatchPendingAsync(10, ct) == 0) await Task.Delay(15, ct);
        await StoreOneAsync(CreateOutboxMessage($"live-a{armIndex}-ov-insert", "live-ov-insert", now));
    }
    private static async Task RunProducerAsync(ObservingOutbox outbox, CleanupLoadOptions options, int armIndex, ConcurrentDictionary<string, OutboxMessage> storedRows, CancellationToken ct)
    {
        var seq = 0;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            var batch = Enumerable.Range(0, options.ProduceBatchSize).Select(_ => { var n = seq++; return CreateOutboxMessage($"live-a{armIndex}-{n:D7}", $"live-s{n % options.SessionCount:D2}", now); }).ToList();
            try { if (batch.Count == 1) await outbox.StoreAsync(batch[0], ct); else await outbox.StoreBatchAsync(batch, ct); foreach (var msg in batch) storedRows[msg.Id] = msg; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } catch (Exception) { }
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

    internal static OutboxMessage CreateOutboxMessage(string id, string sessionId, DateTime createdAtUtc) => new()
    {
        Id = id, MessageId = id, To = "CleanupLoadEndpoint", EventTypeId = "CleanupLoadEvent", SessionId = sessionId, CorrelationId = sessionId, CreatedAtUtc = createdAtUtc,
        Payload = JsonConvert.SerializeObject(new Message { MessageId = id, EventId = id, EventTypeId = "CleanupLoadEvent", SessionId = sessionId, CorrelationId = sessionId, To = "CleanupLoadEndpoint", From = "CleanupLoadProducer", MessageType = MessageType.EventRequest, MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "CleanupLoadEvent", EventJson = "{\"k\":\"v\"}" } } }),
    };

    internal static EnvironmentMetadata CreateEnvironmentMetadata(string mode, string serverVersion, bool? rcsiOn, string targetScope) =>
        new(mode, Environment.MachineName, RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription, serverVersion, rcsiOn, targetScope, DateTimeOffset.UtcNow);

    private sealed class InFlightSentinelHolder(IOutbox outbox, IReadOnlyList<string> targetIds, List<(string Name, Task Task)> startedTasks) : IDisposable
    {
        private readonly HashSet<string> _targets = new(targetIds, StringComparer.Ordinal);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task ClaimAndHoldInSenderAsync(CancellationToken ct)
        {
            for (var i = 0; i < targetIds.Count; i++)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var dispatcher = new OutboxDispatcher(outbox, new GatedSender(_targets, entered, _release), new OutboxDispatcherOptions { DispatcherId = $"sentinel-inflight-{i}", LeaseDuration = CleanupLoadOptions.HeldSenderLeaseDuration }, logger: null);
                startedTasks.Add(($"sentinel-inflight-{i}", Task.Run(() => dispatcher.DispatchPendingAsync(1, ct), ct)));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
        }
        public void Release() => _release.TrySetResult();
        public void Dispose() => Release();
        private sealed class GatedSender(HashSet<string> targets, TaskCompletionSource entered, TaskCompletionSource release) : ISender
        {
            public async Task Send(IMessage m, int delay = 0, CancellationToken ct = default) { if (m.MessageId is null || !targets.Contains(m.MessageId)) throw new InvalidOperationException($"Unexpected sentinel '{m.MessageId}'."); entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            public Task Send(IEnumerable<IMessage> ms, int delay = 0, CancellationToken ct = default) => Task.CompletedTask;
            public Task<long> ScheduleMessage(IMessage m, DateTimeOffset t, CancellationToken ct = default) => Task.FromResult(0L);
            public Task CancelScheduledMessage(long seq, CancellationToken ct = default) => Task.CompletedTask;
        }
    }

    internal sealed class ArmEventLog
    {
        private long _armStartTicks;
        private readonly ConcurrentQueue<ArmEvent> _events = new();
        private readonly ConcurrentDictionary<string, double> _storedEndSec = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _sendCounts = new(StringComparer.Ordinal);
        public void SetArmStart(long ticks) => Volatile.Write(ref _armStartTicks, ticks);
        public double ElapsedSec() => Stopwatch.GetElapsedTime(Volatile.Read(ref _armStartTicks)).TotalSeconds;
        public void Record(EventKind kind, double startSec, double endSec, double durationMs, string? rowId = null) => _events.Enqueue(new ArmEvent(kind, startSec, endSec, durationMs, rowId));
        public void RecordPoint(EventKind kind, string? rowId = null) { var t = ElapsedSec(); _events.Enqueue(new ArmEvent(kind, t, t, 0, rowId)); }
        public void RecordStored(double s, double e, double ms, IEnumerable<string> ids) { foreach (var id in ids) { _storedEndSec[id] = e; _events.Enqueue(new ArmEvent(EventKind.Insert, s, e, ms, id)); } }
        public void RecordSent(double s, double e, string id) { if (_sendCounts.AddOrUpdate(id, 1, static (_, c) => c + 1) > 1) _events.Enqueue(new ArmEvent(EventKind.RepeatSend, s, e, 0, id)); _events.Enqueue(new ArmEvent(EventKind.Send, s, e, _storedEndSec.TryGetValue(id, out var st) ? Math.Max(0, (e - st) * 1000.0) : 0, id)); }
        public int CountStrictInside(EventKind k, double s, double e) => _events.Where(x => x.Kind == k && x.StartSec >= s && x.EndSec <= e).Select(static x => x.RowId ?? string.Empty).Distinct(StringComparer.Ordinal).Count();
        public int CountInWindow(EventKind k, double s, double e) => _events.Count(x => x.Kind == k && x.EndSec >= s && x.EndSec <= e);
        public IReadOnlyCollection<string> GetRowIds(EventKind k) => _events.Where(x => x.Kind == k && x.RowId is not null).Select(static x => x.RowId!).Distinct(StringComparer.Ordinal).ToArray();

        public WindowSendMetrics BuildWindow(string name, double s, double e)
        {
            var dur = Math.Max(0.001, e - s);
            var slice = _events.Where(x => x.EndSec >= s && x.EndSec <= e).ToList();
            List<double> Durs(EventKind k) => slice.Where(x => x.Kind == k).Select(static x => x.DurationMs).ToList();
            int Cnt(EventKind k) => slice.Count(x => x.Kind == k);
            var sends = Durs(EventKind.Send);
            return new WindowSendMetrics(name, dur, sends.Count, sends.Count / dur, LoadStats.ComputePercentiles(sends), LoadStats.ComputePercentiles(Durs(EventKind.Claim)), LoadStats.ComputePercentiles(Durs(EventKind.Confirm)), LoadStats.ComputePercentiles(Durs(EventKind.Insert)), Cnt(EventKind.StoreError), Cnt(EventKind.StoreDeadlock), Cnt(EventKind.RetriedDeadlock), Cnt(EventKind.EmptyClaim), Cnt(EventKind.DispatchFailure), Cnt(EventKind.FailedSend), Cnt(EventKind.RepeatSend));
        }
    }

    private sealed class ObservingOutbox(IOutbox inner, IOutboxClaiming claiming, ArmEventLog log) : IOutbox, IOutboxClaiming
    {
        public ArmEventLog Log => log;
        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken ct = default) => inner.GetPendingAsync(batchSize, ct);
        public Task MarkAsDispatchedAsync(string id, CancellationToken ct = default) => inner.MarkAsDispatchedAsync(id, ct);
        public Task MarkAsDispatchedAsync(IEnumerable<string> ids, CancellationToken ct = default) => inner.MarkAsDispatchedAsync(ids, ct);
        public Task ReleaseClaimsAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default) => claiming.ReleaseClaimsAsync(claimantId, ids, ct);
        public Task RecordDispatchFailureAsync(string id, string claimantId, string error, TimeSpan retryDelay, bool park, CancellationToken ct = default) { log.RecordPoint(EventKind.DispatchFailure, id); return claiming.RecordDispatchFailureAsync(id, claimantId, error, retryDelay, park, ct); }
        public async Task StoreAsync(OutboxMessage m, CancellationToken ct = default) { var s = log.ElapsedSec(); try { await inner.StoreAsync(m, ct); var e = log.ElapsedSec(); log.RecordStored(s, e, (e - s) * 1000.0, [m.Id]); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, false); throw; } }
        public async Task StoreBatchAsync(IEnumerable<OutboxMessage> ms, CancellationToken ct = default) { var list = ms as IReadOnlyList<OutboxMessage> ?? ms.ToList(); var s = log.ElapsedSec(); try { await inner.StoreBatchAsync(list, ct); var e = log.ElapsedSec(); log.RecordStored(s, e, (e - s) * 1000.0, list.Select(static x => x.Id)); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, false); throw; } }
        public async Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(int batchSize, string claimantId, TimeSpan leaseDuration, CancellationToken ct = default) { var s = log.ElapsedSec(); try { var claimed = await claiming.ClaimPendingAsync(batchSize, claimantId, leaseDuration, ct); var e = log.ElapsedSec(); log.Record(EventKind.Claim, s, e, (e - s) * 1000.0); if (claimed.Count == 0) log.Record(EventKind.EmptyClaim, s, e, 0); return claimed; } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, true); throw; } }
        public async Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default) { var s = log.ElapsedSec(); try { var confirmed = await claiming.MarkClaimedAsDispatchedAsync(claimantId, ids, ct); var e = log.ElapsedSec(); foreach (var id in confirmed) log.Record(EventKind.Confirm, s, e, (e - s) * 1000.0, id); return confirmed; } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, false); throw; } }
        private void RecordEx(Exception ex, bool appLock) { log.RecordPoint(EventKind.StoreError); if (SqlServerOutbox.IsDeadlock(ex, appLock)) log.RecordPoint(EventKind.StoreDeadlock); }
    }

    private sealed class TimedLoadSender(TimeSpan latency, ArmEventLog log) : ISender
    {
        public async Task Send(IMessage m, int delay = 0, CancellationToken ct = default) { var s = log.ElapsedSec(); try { if (latency > TimeSpan.Zero) await Task.Delay(latency, ct); log.RecordSent(s, log.ElapsedSec(), m.MessageId ?? string.Empty); } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { log.RecordPoint(EventKind.FailedSend, m.MessageId); throw; } }
        public async Task Send(IEnumerable<IMessage> ms, int delay = 0, CancellationToken ct = default) { foreach (var m in ms) await Send(m, delay, ct); }
        public Task<long> ScheduleMessage(IMessage m, DateTimeOffset t, CancellationToken ct = default) => Task.FromResult(0L);
        public Task CancelScheduledMessage(long seq, CancellationToken ct = default) => Task.CompletedTask;
    }
}
