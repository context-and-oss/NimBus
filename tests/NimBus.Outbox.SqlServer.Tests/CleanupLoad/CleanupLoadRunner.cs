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
    SentinelSet Sentinels, Func<IEnumerable<string>, CancellationToken, Task<IReadOnlyDictionary<string, OutboxRowSnapshot>>> ReadSnapshotsAsync,
    Func<string, CancellationToken, Task<long>> CountRowsWithPrefixAsync, TimeSpan ClaimLockTimeout, Func<CancellationToken, Task> DisposeArmAsync);

internal static class CleanupLoadRunner
{
    public static IReadOnlyList<bool> BuildAbbaSchedule(int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        return Enumerable.Range(0, rounds).SelectMany(static _ => new[] { false, true, true, false }).ToArray();
    }

    public static async Task<CleanupLoadReport> RunAsync(ICleanupLoadBackend backend, CleanupLoadOptions options, CancellationToken ct = default)
    {
        var metadata = await backend.InitializeAsync(options, ct);
        var arms = new List<ArmResult>();
        var schedule = BuildAbbaSchedule(options.Rounds);
        for (var i = 0; i < schedule.Count; i++) arms.Add(await RunArmAsync(backend, options, i + 1, (i / 4) + 1, schedule[i], ct));
        return FinalizeReport(metadata, options, arms);
    }

    public static async Task<CleanupLoadReport> RunSingleArmForShortCheckAsync(
        ICleanupLoadBackend backend, EnvironmentMetadata metadata, CleanupLoadOptions options, CancellationToken ct = default) =>
        FinalizeReport(metadata, options, [await RunArmAsync(backend, options, 1, 1, cleanupEnabled: true, ct)]);

    private static CleanupLoadReport FinalizeReport(EnvironmentMetadata metadata, CleanupLoadOptions options, IReadOnlyList<ArmResult> arms)
    {
        var failures = arms.SelectMany(a => a.Verification.Failures.Select(f => $"Arm #{a.ArmIndex}: {f}")).ToList();
        foreach (var arm in arms)
        {
            if (arm.FullArm.SendErrors > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.SendErrors} unrecovered store/sending error(s).");
            if (arm.FullArm.FailedSends > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.FailedSends} failed send(s).");
            if (arm.FullArm.RepeatedSends > 0) failures.Add($"Arm #{arm.ArmIndex}: {arm.FullArm.RepeatedSends} repeated/duplicate send(s).");
            if (arm.Cleanup is { CleanupErrors: > 0 } c) failures.Add($"Arm #{arm.ArmIndex}: {c.CleanupErrors} cleanup error(s) ({c.CleanupErrorDetail}).");
        }

        return new CleanupLoadReport(metadata, options, AdvisoryThresholds.Default, arms, BuildComparison(arms, AdvisoryThresholds.Default), failures.Count == 0, failures);
    }

    private static async Task<ArmResult> RunArmAsync(ICleanupLoadBackend backend, CleanupLoadOptions options, int armIndex, int round, bool cleanupEnabled, CancellationToken ct)
    {
        var ctx = await backend.PrepareArmAsync(armIndex, options, ct);
        try
        {
            var sentNotConfirmedIds = ctx.Sentinels.IdsByGroup[SentinelGroup.SentNotConfirmed];
            using var inFlightHold = new InFlightSentinelHolder(ctx.WorkloadOutbox, sentNotConfirmedIds);
            await inFlightHold.ClaimAndHoldInSenderAsync(ct);

            var survivorIds = ctx.Sentinels.IdsByGroup.Where(kv => kv.Key != SentinelGroup.DispatchedJustOutsideLimit).SelectMany(kv => kv.Value).ToArray();
            var beforeSnapshots = await ctx.ReadSnapshotsAsync(survivorIds, ct);

            var recorder = new ArmTelemetryRecorder();
            var observingOutbox = new ObservingOutbox(ctx.WorkloadOutbox, ctx.WorkloadClaiming, ctx.ClaimLockTimeout, recorder);
            var dispatcher = new OutboxDispatcher(observingOutbox, new TimedLoadSender(options.SenderLatency, recorder), new OutboxDispatcherOptions { DispatcherId = $"load-arm-{armIndex}" }, logger: null);

            await ctx.Observer.StartAsync(ct);
            var armStartTicks = Stopwatch.GetTimestamp();
            recorder.SetArmStart(armStartTicks);

            using var workloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var storedDuringArm = new ConcurrentQueue<(string Id, double StartSec, double EndSec)>();
            var producerTask = RunProducerAsync(observingOutbox, options, armIndex, armStartTicks, storedDuringArm, workloadCts.Token);
            var dispatcherTask = RunDispatcherAsync(dispatcher, options.DispatchBatchSize, workloadCts.Token);

            double? cleanupStartSec = null, cleanupEndSec = null;
            int cleanupDeleted = 0, cleanupErrors = 0, cleanupDeadlocks = 0;
            string? cleanupErrorDetail = null;
            var extendedForCleanup = false;
            IReadOnlyDictionary<string, OutboxRowSnapshot>? postCleanupSentNotConfirmed = null;

            if (cleanupEnabled)
            {
                if (options.WarmupDuration > TimeSpan.Zero) await Task.Delay(options.WarmupDuration, ct);
                cleanupStartSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
                try { cleanupDeleted = await ctx.Cleanup.PurgeDispatchedAsync(options.RetentionPeriod, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    cleanupErrors++;
                    if (SqlServerOutbox.IsDeadlock(ex, includeAppLockDeadlock: false)) cleanupDeadlocks++;
                    cleanupErrorDetail = $"{ex.GetType().Name}: {ex.Message}";
                }

                cleanupEndSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
                postCleanupSentNotConfirmed = await ctx.ReadSnapshotsAsync(sentNotConfirmedIds, ct);
            }

            var elapsed = Stopwatch.GetElapsedTime(armStartTicks);
            if (elapsed < options.ArmDuration) await Task.Delay(options.ArmDuration - elapsed, ct);
            else if (cleanupEnabled && elapsed > options.ArmDuration + TimeSpan.FromMilliseconds(250)) extendedForCleanup = true;

            postCleanupSentNotConfirmed ??= await ctx.ReadSnapshotsAsync(sentNotConfirmedIds, ct);
            await workloadCts.CancelAsync();
            try { await producerTask; } catch (OperationCanceledException) { }
            try { await dispatcherTask; } catch (OperationCanceledException) { }

            var armDurationSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
            var observation = await ctx.Observer.StopAsync(ct);
            await inFlightHold.ReleaseAndConfirmAsync(ct);

            var afterSnapshots = await ctx.ReadSnapshotsAsync(survivorIds, ct);
            var remainingOldSentinels = await ctx.ReadSnapshotsAsync(ctx.Sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit], ct);
            var remainingBulkOld = await ctx.CountRowsWithPrefixAsync(ctx.Sentinels.OldRowPrefix, ct);

            // Check EVERY row stored or confirmed during the arm (so nothing stored in warmup or
            // confirmed during cleanup can disappear), and count those overlapping the cleanup window.
            var winStart = cleanupEnabled && cleanupStartSec.HasValue ? cleanupStartSec.Value : 0;
            var winEnd = cleanupEnabled && cleanupEndSec.HasValue ? cleanupEndSec.Value : armDurationSec;
            var allStoredIds = storedDuringArm.Select(x => x.Id).Distinct(StringComparer.Ordinal).ToArray();
            var allConfirmedIds = recorder.GetConfirmedIdsOverlapping(0, armDurationSec + 1);
            var overlapStoredCount = storedDuringArm.Where(x => x.EndSec >= winStart && x.StartSec <= winEnd).Select(x => x.Id).Distinct(StringComparer.Ordinal).Count();
            var overlapConfirmedCount = recorder.GetConfirmedIdsOverlapping(winStart, winEnd).Count;
            var liveIds = allStoredIds.Concat(allConfirmedIds).Distinct(StringComparer.Ordinal).ToArray();
            var liveSnapshots = liveIds.Length == 0
                ? (IReadOnlyDictionary<string, OutboxRowSnapshot>)new Dictionary<string, OutboxRowSnapshot>(StringComparer.Ordinal)
                : await ctx.ReadSnapshotsAsync(liveIds, ct);

            var verification = VerifyArm(cleanupEnabled, ctx.Sentinels, beforeSnapshots, afterSnapshots, postCleanupSentNotConfirmed, remainingOldSentinels, remainingBulkOld, allStoredIds, allConfirmedIds, liveSnapshots, overlapStoredCount, overlapConfirmedCount);
            var fullArm = recorder.BuildWindow("full-arm", 0, armDurationSec);
            WindowSendMetrics? duringCleanup = null, afterCleanup = null;
            CleanupPhaseMetrics? cleanupMetrics = null;
            if (cleanupEnabled && cleanupStartSec.HasValue && cleanupEndSec.HasValue)
            {
                duringCleanup = recorder.BuildWindow("during-cleanup", cleanupStartSec.Value, cleanupEndSec.Value);
                afterCleanup = recorder.BuildWindow("after-cleanup", cleanupEndSec.Value, armDurationSec);
                var durMs = Math.Max(0.001, (cleanupEndSec.Value - cleanupStartSec.Value) * 1000.0);
                cleanupMetrics = new CleanupPhaseMetrics(durMs, cleanupDeleted, cleanupDeleted / (durMs / 1000.0), cleanupErrors, cleanupDeadlocks, cleanupErrorDetail, durMs < 500.0 || duringCleanup.RowsSent < 10, observation);
            }

            return new ArmResult(armIndex, round, cleanupEnabled, armDurationSec, extendedForCleanup, fullArm, duringCleanup, afterCleanup, cleanupMetrics, observation, verification);
        }
        finally { await ctx.DisposeArmAsync(CancellationToken.None); }
    }

    internal static SentinelVerificationResult VerifyArm(
        bool cleanupEnabled, SentinelSet sentinels,
        IReadOnlyDictionary<string, OutboxRowSnapshot> before, IReadOnlyDictionary<string, OutboxRowSnapshot> after,
        IReadOnlyDictionary<string, OutboxRowSnapshot> postCleanupInFlight, IReadOnlyDictionary<string, OutboxRowSnapshot> remainingOldSentinels,
        long remainingBulkOld, IReadOnlyList<string> allStoredIds, IReadOnlyList<string> allConfirmedIds,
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
                    if (b.DispatchedAtUtc is not null || string.IsNullOrEmpty(b.ClaimedBy))
                        failures.Add($"Sentinel {group}:{id} was not held in claimed-unconfirmed state before cleanup.");
                    if (!postCleanupInFlight.TryGetValue(id, out var mid)) failures.Add($"Sentinel {group}:{id} was deleted while sent-not-confirmed.");
                    else if (b != mid) failures.Add($"Sentinel {group}:{id} was modified while sent-not-confirmed.");
                    if (!after.TryGetValue(id, out var a)) failures.Add($"Sentinel {group}:{id} missing after confirmation.");
                    else if (a.DispatchedAtUtc is null) failures.Add($"Sentinel {group}:{id} was not confirmed after release.");
                    else if (b with { DispatchedAtUtc = a.DispatchedAtUtc, LeaseUntilUtc = a.LeaseUntilUtc } != a) failures.Add($"Sentinel {group}:{id} had non-dispatch columns altered.");
                    continue;
                }

                if (!after.TryGetValue(id, out var row)) failures.Add($"Sentinel {group}:{id} was deleted.");
                else if (b != row) failures.Add($"Sentinel {group}:{id} changed columns during arm.");
            }
        }

        if (cleanupEnabled)
        {
            foreach (var id in sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit])
                if (remainingOldSentinels.ContainsKey(id)) failures.Add($"Old sentinel {SentinelGroup.DispatchedJustOutsideLimit}:{id} was NOT deleted by cleanup.");
            if (remainingBulkOld > 0) failures.Add($"{remainingBulkOld} bulk old dispatched rows remained after cleanup.");
        }
        else
        {
            foreach (var id in sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit])
                if (!remainingOldSentinels.ContainsKey(id)) failures.Add($"Old sentinel {id} disappeared during WITHOUT-cleanup arm.");
            if (remainingBulkOld != sentinels.OldRowCount) failures.Add($"Expected {sentinels.OldRowCount} bulk old rows in WITHOUT arm, found {remainingBulkOld}.");
        }

        foreach (var id in allStoredIds)
            if (!liveSnapshots.ContainsKey(id)) failures.Add($"Concurrent stored row '{id}' was lost or deleted.");
        foreach (var id in allConfirmedIds)
        {
            if (!liveSnapshots.TryGetValue(id, out var row)) failures.Add($"Concurrent confirmed row '{id}' was deleted.");
            else if (row.DispatchedAtUtc is null) failures.Add($"Concurrent confirmed row '{id}' has null DispatchedAtUtc.");
        }

        return new SentinelVerificationResult(failures.Count == 0, failures, checkedCount, remainingOldSentinels.Count, remainingBulkOld, overlapStoredCount, overlapConfirmedCount);
    }

    private static ComparisonSummary BuildComparison(IReadOnlyList<ArmResult> arms, AdvisoryThresholds t)
    {
        var without = arms.Where(a => !a.CleanupEnabled).ToList();
        var with = arms.Where(a => a.CleanupEnabled).ToList();
        var withoutRps = LoadStats.ComputeMedianSpread(without.Select(a => a.FullArm.RowsPerSecond).ToList());
        var withFullRps = LoadStats.ComputeMedianSpread(with.Select(a => a.FullArm.RowsPerSecond).ToList());
        var withDuringRps = LoadStats.ComputeMedianSpread(with.Where(a => a.DuringCleanup is not null).Select(a => a.DuringCleanup!.RowsPerSecond).ToList());
        var withoutP99 = LoadStats.ComputeMedianSpread(without.Select(a => a.FullArm.StoreToSentMs.P99Ms).ToList());
        var withDuringP99 = LoadStats.ComputeMedianSpread(with.Where(a => a.DuringCleanup is { StoreToSentMs.Count: > 0 }).Select(a => a.DuringCleanup!.StoreToSentMs.P99Ms).ToList());

        double? dropPct = withoutRps.Samples > 0 && withoutRps.Median > 0 && withDuringRps.Samples > 0 ? ((withoutRps.Median - withDuringRps.Median) / withoutRps.Median) * 100.0 : null;
        double? p99Ratio = withoutP99.Samples > 0 && withoutP99.Median > 0 && withDuringP99.Samples > 0 ? withDuringP99.Median / withoutP99.Median : null;
        var marks = new List<string>();
        if (dropPct > t.MaxThroughputDropPercent) marks.Add(string.Create(CultureInfo.InvariantCulture, $"median during-cleanup throughput dropped {dropPct.Value:F1}% (> {t.MaxThroughputDropPercent:F0}%)"));
        if (p99Ratio > t.MaxP99LatencyMultiplier) marks.Add(string.Create(CultureInfo.InvariantCulture, $"median during-cleanup p99 latency {p99Ratio.Value:F2}x (> {t.MaxP99LatencyMultiplier:F1}x)"));
        if (with.Any(a => a.ObserverData.TableLockEscalationObserved || (a.ObserverData.IndexLockPromotions ?? 0) > 0)) marks.Add("table lock escalation observed in a cleanup arm");
        if (with.Any(a => a.ObserverData.MaxObservedWaitMs > t.MaxObservedBlockingWaitMs)) marks.Add(string.Create(CultureInfo.InvariantCulture, $"observed blocking wait exceeded {t.MaxObservedBlockingWaitMs} ms"));
        if (arms.Any(a => a.FullArm.SendErrors > 0 || a.FullArm.SendDeadlocks > 0 || a.FullArm.FailedSends > 0 || a.FullArm.RepeatedSends > 0 || (a.Cleanup?.CleanupErrors ?? 0) > 0)) marks.Add("error, deadlock, or duplicate send observed");

        return new ComparisonSummary(withoutRps, withFullRps, withDuringRps, withoutP99, withDuringP99, dropPct, p99Ratio, with.Any(a => a.Cleanup?.EndedTooSoonToIsolate == true), marks);
    }

    private static async Task RunProducerAsync(ObservingOutbox outbox, CleanupLoadOptions options, int armIndex, long armStartTicks, ConcurrentQueue<(string Id, double StartSec, double EndSec)> stored, CancellationToken ct)
    {
        var seq = 0;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            var batch = Enumerable.Range(0, options.ProduceBatchSize).Select(_ => { var n = seq++; return CreateOutboxMessage($"live-a{armIndex}-{n:D7}", $"live-s{n % options.SessionCount:D2}", now); }).ToList();
            var startSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
            try
            {
                if (batch.Count == 1) await outbox.StoreAsync(batch[0], ct); else await outbox.StoreBatchAsync(batch, ct);
                var endSec = Stopwatch.GetElapsedTime(armStartTicks).TotalSeconds;
                var endTicks = Stopwatch.GetTimestamp();
                foreach (var msg in batch) { outbox.Recorder.RecordStored(msg.Id, endTicks); stored.Enqueue((msg.Id, startSec, endSec)); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { }
            await Task.Delay(options.ProduceInterval, ct);
        }
    }

    private static async Task RunDispatcherAsync(OutboxDispatcher dispatcher, int batchSize, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { if (await dispatcher.DispatchPendingAsync(batchSize, ct) == 0) await Task.Delay(10, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { await Task.Delay(25, ct); }
        }
    }

    internal static OutboxMessage CreateOutboxMessage(string id, string sessionId, DateTime createdAtUtc) => new()
    {
        Id = id, MessageId = id, To = "CleanupLoadEndpoint", EventTypeId = "CleanupLoadEvent", SessionId = sessionId, CorrelationId = sessionId, CreatedAtUtc = createdAtUtc,
        Payload = JsonConvert.SerializeObject(new Message
        {
            MessageId = id, EventId = id, EventTypeId = "CleanupLoadEvent", SessionId = sessionId, CorrelationId = sessionId,
            To = "CleanupLoadEndpoint", From = "CleanupLoadProducer", MessageType = MessageType.EventRequest,
            MessageContent = new MessageContent { EventContent = new EventContent { EventTypeId = "CleanupLoadEvent", EventJson = "{\"k\":\"v\"}" } },
        }),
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
                var dispatcher = new OutboxDispatcher(outbox, new GatedSender(_targets, entered, _release), new OutboxDispatcherOptions { DispatcherId = $"sentinel-inflight-{i}", LeaseDuration = TimeSpan.FromMinutes(10) }, logger: null);
                _tasks.Add(Task.Run(() => dispatcher.DispatchPendingAsync(1, ct), ct));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
        }

        public async Task ReleaseAndConfirmAsync(CancellationToken ct)
        {
            _release.TrySetResult();
            if (_tasks.Count > 0) await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(15), ct);
        }

        public void Dispose() => _release.TrySetResult();

        private sealed class GatedSender(HashSet<string> targets, TaskCompletionSource entered, TaskCompletionSource release) : ISender
        {
            public async Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken ct = default)
            {
                if (message.MessageId is null || !targets.Contains(message.MessageId))
                    throw new InvalidOperationException($"Unexpected sentinel claimed in-flight: '{message.MessageId}'.");
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            public Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken ct = default) => Task.CompletedTask;
            public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken ct = default) => Task.FromResult(0L);
            public Task CancelScheduledMessage(long sequenceNumber, CancellationToken ct = default) => Task.CompletedTask;
        }
    }

    internal sealed class ArmTelemetryRecorder
    {
        private long _armStartTicks;
        private readonly ConcurrentDictionary<string, long> _storedTicks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _sendCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(double T, double Ms)> _sends = new(), _claims = new(), _confirms = new(), _inserts = new();
        private readonly ConcurrentQueue<(double T, string Kind)> _events = new();
        private readonly ConcurrentQueue<(string Id, double S, double E)> _confirmed = new();

        public void SetArmStart(long ticks) => Volatile.Write(ref _armStartTicks, ticks);
        public double ElapsedSec() => Stopwatch.GetElapsedTime(Volatile.Read(ref _armStartTicks)).TotalSeconds;
        public void RecordStored(string id, long ticks) => _storedTicks[id] = ticks;
        public void RecordOp(string op, double timeSec, double ms) => (op == "claim" ? _claims : _inserts).Enqueue((timeSec, ms));
        public void RecordEvent(double timeSec, string kind) => _events.Enqueue((timeSec, kind));

        public void RecordConfirm(double startSec, double endSec, double ms, IEnumerable<string> ids)
        {
            _confirms.Enqueue((endSec, ms));
            foreach (var id in ids) _confirmed.Enqueue((id, startSec, endSec));
        }

        public void RecordSent(string messageId)
        {
            var now = Stopwatch.GetTimestamp();
            var sec = Stopwatch.GetElapsedTime(Volatile.Read(ref _armStartTicks), now).TotalSeconds;
            if (_sendCounts.AddOrUpdate(messageId, 1, static (_, c) => c + 1) > 1) _events.Enqueue((sec, "repeat"));
            var lat = _storedTicks.TryGetValue(messageId, out var st) ? Math.Max(0, Stopwatch.GetElapsedTime(st, now).TotalMilliseconds) : 0;
            _sends.Enqueue((sec, lat));
        }

        public IReadOnlyList<string> GetConfirmedIdsOverlapping(double startSec, double endSec) =>
            _confirmed.Where(c => c.E >= startSec && c.S <= endSec).Select(c => c.Id).Distinct(StringComparer.Ordinal).ToArray();

        public WindowSendMetrics BuildWindow(string name, double startSec, double endSec)
        {
            var dur = Math.Max(0.001, endSec - startSec);
            var sends = Slice(_sends, startSec, endSec);
            var evs = _events.Where(x => x.T >= startSec && x.T <= endSec).ToList();
            return new WindowSendMetrics(
                name, dur, sends.Count, sends.Count / dur,
                LoadStats.ComputePercentiles(sends), LoadStats.ComputePercentiles(Slice(_claims, startSec, endSec)),
                LoadStats.ComputePercentiles(Slice(_confirms, startSec, endSec)), LoadStats.ComputePercentiles(Slice(_inserts, startSec, endSec)),
                evs.Count(e => e.Kind == "error"), evs.Count(e => e.Kind == "deadlock"),
                evs.Count(e => e.Kind == "nolock"), evs.Count(e => e.Kind == "failedsend"), evs.Count(e => e.Kind == "repeat"));
        }

        private static List<double> Slice(ConcurrentQueue<(double T, double Ms)> q, double s, double e) =>
            q.Where(x => x.T >= s && x.T <= e).Select(x => x.Ms).ToList();
    }

    private sealed class ObservingOutbox(IOutbox inner, IOutboxClaiming claiming, TimeSpan claimLockTimeout, ArmTelemetryRecorder recorder) : IOutbox, IOutboxClaiming
    {
        private readonly double _noLockThresholdMs = Math.Max(50.0, claimLockTimeout.TotalMilliseconds * 0.8);
        public ArmTelemetryRecorder Recorder => recorder;

        public Task StoreAsync(OutboxMessage message, CancellationToken ct = default) => TimeAsync("insert", () => inner.StoreAsync(message, ct), false, ct);
        public Task StoreBatchAsync(IEnumerable<OutboxMessage> messages, CancellationToken ct = default) => TimeAsync("insert", () => inner.StoreBatchAsync(messages, ct), false, ct);
        public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken ct = default) => inner.GetPendingAsync(batchSize, ct);
        public Task MarkAsDispatchedAsync(string id, CancellationToken ct = default) => inner.MarkAsDispatchedAsync(id, ct);
        public Task MarkAsDispatchedAsync(IEnumerable<string> ids, CancellationToken ct = default) => inner.MarkAsDispatchedAsync(ids, ct);
        public Task RecordDispatchFailureAsync(string id, string claimantId, string error, TimeSpan retryDelay, bool park, CancellationToken ct = default) => claiming.RecordDispatchFailureAsync(id, claimantId, error, retryDelay, park, ct);
        public Task ReleaseClaimsAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default) => claiming.ReleaseClaimsAsync(claimantId, ids, ct);

        public async Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(int batchSize, string claimantId, TimeSpan leaseDuration, CancellationToken ct = default)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                var claimed = await claiming.ClaimPendingAsync(batchSize, claimantId, leaseDuration, ct);
                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                recorder.RecordOp("claim", recorder.ElapsedSec(), ms);
                if (claimed.Count == 0 && ms >= _noLockThresholdMs) recorder.RecordEvent(recorder.ElapsedSec(), "nolock");
                return claimed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, true); throw; }
        }

        public async Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default)
        {
            var (startSec, start) = (recorder.ElapsedSec(), Stopwatch.GetTimestamp());
            try
            {
                var confirmed = await claiming.MarkClaimedAsDispatchedAsync(claimantId, ids, ct);
                recorder.RecordConfirm(startSec, recorder.ElapsedSec(), Stopwatch.GetElapsedTime(start).TotalMilliseconds, confirmed);
                return confirmed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, false); throw; }
        }

        private async Task TimeAsync(string op, Func<Task> action, bool appLock, CancellationToken ct)
        {
            var start = Stopwatch.GetTimestamp();
            try { await action(); recorder.RecordOp(op, recorder.ElapsedSec(), Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { RecordEx(ex, appLock); throw; }
        }

        private void RecordEx(Exception ex, bool includeAppLock) { var s = recorder.ElapsedSec(); recorder.RecordEvent(s, "error"); if (SqlServerOutbox.IsDeadlock(ex, includeAppLock)) recorder.RecordEvent(s, "deadlock"); }
    }

    private sealed class TimedLoadSender(TimeSpan latency, ArmTelemetryRecorder recorder) : ISender
    {
        public async Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken ct = default)
        {
            try { if (latency > TimeSpan.Zero) await Task.Delay(latency, ct); recorder.RecordSent(message.MessageId ?? string.Empty); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { recorder.RecordEvent(recorder.ElapsedSec(), "failedsend"); throw; }
        }

        public async Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken ct = default) { foreach (var m in messages) await Send(m, messageEnqueueDelay, ct); }
        public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken ct = default) => Task.FromResult(0L);
        public Task CancelScheduledMessage(long sequenceNumber, CancellationToken ct = default) => Task.CompletedTask;
    }
}
