#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Outbox;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

[TestClass]
public sealed class OutboxCleanupLoadHarnessTests
{
    [TestMethod]
    public void BuildAbbaSchedule_and_LoadStats_compute_turns_percentiles_and_spread()
    {
        CollectionAssert.AreEqual(new[] { false, true, true, false }, CleanupLoadRunner.BuildAbbaSchedule(1).ToArray());
        CollectionAssert.AreEqual(new[] { false, true, true, false, false, true, true, false }, CleanupLoadRunner.BuildAbbaSchedule(2).ToArray());
        var p = LoadStats.ComputePercentiles([10, 20, 30, 40, 50, 60, 70, 80, 90, 100]);
        Assert.AreEqual(55.0, p.P50Ms, 0.01); Assert.AreEqual(95.5, p.P95Ms, 0.01); Assert.AreEqual(99.1, p.P99Ms, 0.01); Assert.AreEqual(100.0, p.MaxMs, 0.01); Assert.AreEqual(10, p.Count);
        var s = LoadStats.ComputeMedianSpread([100, 120, 80, 140]);
        Assert.AreEqual(110.0, s.Median, 0.01); Assert.AreEqual(80.0, s.Min, 0.01); Assert.AreEqual(140.0, s.Max, 0.01); Assert.AreEqual(30.0, s.Iqr, 0.01); Assert.AreEqual(4, s.Samples);
    }

    [TestMethod]
    [DataRow("Server=myserver.database.windows.net;Database=app;")]
    [DataRow("Data Source=tcp:MYSERVER.DATABASE.WINDOWS.NET,1433;Initial Catalog=app;")]
    [DataRow("Server=foo.database.usgovcloudapi.net;Database=app;")]
    [DataRow("Server=localhost,1433;Failover Partner=backup.database.windows.net;Database=app;")]
    public void CleanupLoadGuard_refuses_azure_sql_hosts_and_failover_partners_unless_override_enabled(string connectionString)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: false));
        CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: true);
    }

    [TestMethod]
    [DataRow("Database=app;")]
    [DataRow("Server=tcp:,1433;Database=app;")]
    [DataRow("Server=localhost,1433;Failover Partner=tcp:,1433;Database=app;")]
    public void CleanupLoadGuard_rejects_empty_or_unparseable_host(string connectionString)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: false));
        Assert.ThrowsExactly<InvalidOperationException>(() => CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: true));
    }

    [TestMethod]
    [DataRow("Server=localhost,1433;Database=NimBusOutboxCleanupLoad;User Id=sa;Password=x;")]
    [DataRow("Data Source=127.0.0.1,1433;Initial Catalog=NimBusOutboxCleanupLoad;")]
    [DataRow("Server=(localdb)\\MSSQLLocalDB;Database=NimBusOutboxCleanupLoad;")]
    public void CleanupLoadGuard_allows_local_and_container_hosts(string connectionString) => CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: false);

    [TestMethod]
    [DataRow(SentinelGroup.NotSent)]
    [DataRow(SentinelGroup.ClaimedLiveLease)]
    [DataRow(SentinelGroup.ClaimedExpiredLease)]
    [DataRow(SentinelGroup.Parked)]
    [DataRow(SentinelGroup.WaitingForRetry)]
    [DataRow(SentinelGroup.SentNotConfirmed)]
    [DataRow(SentinelGroup.DispatchedRecent)]
    [DataRow(SentinelGroup.DispatchedJustInsideLimit)]
    public void VerifyArm_fails_red_when_any_survivor_sentinel_group_is_deleted(SentinelGroup victimGroup)
    {
        var f = DirectFixture.CreateClean();
        var victimId = f.Sentinels.IdsByGroup[victimGroup][0];
        if (victimGroup == SentinelGroup.SentNotConfirmed) f.PostCleanupInFlight.Remove(victimId);
        f.After.Remove(victimId);
        var res = f.RunVerify();
        Assert.IsFalse(res.Passed, $"Deleting {victimGroup} must fail red.");
        Assert.IsTrue(res.Failures.Any(msg => msg.Contains(victimGroup.ToString(), StringComparison.Ordinal) && msg.Contains("deleted", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void VerifyArm_fails_red_on_mutation_leftover_old_wrong_delete_count_live_mismatch_and_missing_overlap()
    {
        Assert.IsTrue(DirectFixture.CreateClean().RunVerify().Passed);
        void AssertRed(Action<DirectFixture> breakIt, string expectedText, bool requireOverlap = true)
        {
            var f = DirectFixture.CreateClean(); breakIt(f);
            var r = f.RunVerify(requireOverlap);
            Assert.IsFalse(r.Passed, $"Expected failure containing '{expectedText}'.");
            Assert.IsTrue(r.Failures.Any(m => m.Contains(expectedText, StringComparison.Ordinal)), $"Expected '{expectedText}', got: {string.Join(" | ", r.Failures)}");
        }

        AssertRed(f => { var id = f.Sentinels.IdsByGroup[SentinelGroup.Parked][0]; f.After[id] = f.After[id] with { LastError = "tampered" }; }, "changed columns");
        AssertRed(f => { var id = f.Sentinels.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit][0]; f.RemainingOldSentinels[id] = DirectFixture.Snap(id, disp: DateTime.UtcNow.AddDays(-2)); }, "NOT deleted");
        AssertRed(f => f.RemainingBulkOld = 1, "bulk old rows remained");
        AssertRed(f => f.ReturnedDeleted = 0, "returned 0");
        AssertRed(f => f.LiveSnapshots.Remove("live-1"), "lost or deleted");
        AssertRed(f => f.LiveSnapshots["live-1"] = f.LiveSnapshots["live-1"] with { Payload = "{\"tampered\":1}" }, "immutable fields");
        AssertRed(f => f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { DispatchedAtUtc = DateTime.UtcNow }, "without send+confirm");
        AssertRed(f => f.LiveSnapshots["live-1"] = f.LiveSnapshots["live-1"] with { LeaseUntilUtc = DateTime.UtcNow.AddMinutes(5) }, "LeaseUntilUtc");
        AssertRed(f => f.SentIds.Add("live-2"), "not confirmed");
        AssertRed(f => f.OverlapConfirmed = 0, "Point 4 not proven", requireOverlap: true);

        var noOverlapLoad = DirectFixture.CreateClean();
        noOverlapLoad.OverlapStored = 0;
        var loadRes = noOverlapLoad.RunVerify(requireOverlap: false);
        Assert.IsTrue(loadRes.Passed); Assert.IsFalse(loadRes.Point4Proven);
    }

    [TestMethod]
    public async Task Harness_runs_abba_arms_with_overlap_observer_symmetry_and_unavailable_dmv_reporting()
    {
        await using var backend = new FakeCleanupLoadBackend(deterministicOverlap: true, unavailableDmvs: true);
        var report = await CleanupLoadRunner.RunAsync(backend, CreateFastFakeOptions(oldRows: 30, purgeBatchSize: 10), requireConcurrentOverlap: true);

        Assert.IsTrue(report.CorrectnessPassed, string.Join(" | ", report.CorrectnessFailures));
        CollectionAssert.AreEqual(new[] { false, true, true, false }, report.Arms.Select(a => a.CleanupEnabled).ToArray());
        Assert.AreEqual(4, backend.PreparedArmCount); Assert.AreEqual(4, backend.ObserverStartedCount); Assert.AreEqual(4, backend.ObserverStoppedCount); Assert.AreEqual(4, backend.BoundaryStampedCount);

        foreach (var arm in report.Arms)
        {
            Assert.IsTrue(arm.Verification.Passed, string.Join(" | ", arm.Verification.Failures));
            Assert.AreEqual(16, arm.Verification.SurvivorsChecked); Assert.IsTrue(arm.FullArm.RowsSent > 0);
            if (arm.CleanupEnabled)
            {
                Assert.IsNotNull(arm.Cleanup); Assert.IsNotNull(arm.DuringCleanup); Assert.IsNotNull(arm.AfterCleanup);
                Assert.IsTrue(arm.Verification.Point4Proven); Assert.AreEqual(32, arm.Cleanup.RowsDeleted); Assert.AreEqual(4, arm.Cleanup.Observation.BatchCount);
                Assert.AreEqual(0, arm.Verification.OldSentinelsRemaining); Assert.AreEqual(0L, arm.Verification.BulkOldRowsRemaining);
                Assert.IsNull(arm.ObserverData.PeakLockCount); Assert.IsNull(arm.ObserverData.TableLockEscalationObserved); Assert.IsNull(arm.ObserverData.PeakLogSpaceUsedBytes);
            }
            else
            {
                Assert.IsNull(arm.Cleanup); Assert.AreEqual(2, arm.Verification.OldSentinelsRemaining); Assert.AreEqual(30L, arm.Verification.BulkOldRowsRemaining);
            }
        }

        var text = report.FormatText();
        StringAssert.Contains(text, "Sampler note: lock and wait polling runs every 25 ms", StringComparison.Ordinal);
        StringAssert.Contains(text, "Advisory cost marks", StringComparison.Ordinal);
        StringAssert.Contains(text, "Cleanup errors: 0 | Cleanup deadlocks: 0", StringComparison.Ordinal);
        StringAssert.Contains(text, "log space in use, highest seen=not available", StringComparison.Ordinal);
        StringAssert.Contains(text, "tableLockEscalation=not available", StringComparison.Ordinal);
        StringAssert.Contains(text, "too few to say", StringComparison.Ordinal);
        StringAssert.Contains(CleanupLoadOptions.SerializeReport(report), "\"CorrectnessPassed\": true", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Harness_reports_cleanup_errors_separately_and_cancels_everything_on_mid_arm_exception()
    {
        await using (var errBackend = new FakeCleanupLoadBackend(throwInCleanup: new InvalidOperationException("purge boom")))
        {
            var report = await CleanupLoadRunner.RunAsync(errBackend, CreateFastFakeOptions(oldRows: 10, purgeBatchSize: 10));
            Assert.IsFalse(report.CorrectnessPassed);
            var withArm = report.Arms.First(a => a.CleanupEnabled);
            Assert.AreEqual(1, withArm.Cleanup!.CleanupErrors); Assert.AreEqual(0, withArm.Cleanup.CleanupDeadlocks); Assert.AreEqual(0, withArm.FullArm.SendErrors);
            Assert.IsTrue(withArm.Cleanup.EndedTooSoonToIsolate);
            StringAssert.Contains(report.FormatText(), "WARNING: cleanup ended too soon", StringComparison.Ordinal);
        }

        await using var crashBackend = new FakeCleanupLoadBackend(throwOnBoundaryStamp: new InvalidOperationException("mid-arm boom"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CleanupLoadRunner.RunAsync(crashBackend, CreateFastFakeOptions(oldRows: 10, purgeBatchSize: 10)));
        Assert.AreEqual(1, crashBackend.ArmDisposedCount, "Mid-arm failure must still cancel workload and dispose the arm.");
    }

    internal static CleanupLoadOptions CreateFastFakeOptions(int oldRows = 20, int purgeBatchSize = 10) =>
        new(oldRows, 1, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(15), purgeBatchSize, TimeSpan.FromHours(24), TimeSpan.Zero, TimeSpan.FromMilliseconds(5), 2, 10, 4, false, null);

    private sealed class DirectFixture
    {
        public SentinelSet Sentinels { get; init; } = null!;
        public Dictionary<string, OutboxRowSnapshot> Before { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> After { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> PostCleanupInFlight { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> RemainingOldSentinels { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxMessage> StoredLive { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SentIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ConfirmedIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> LiveSnapshots { get; } = new(StringComparer.Ordinal);
        public long RemainingBulkOld { get; set; }
        public int ReturnedDeleted { get; set; } = 12;
        public int OverlapStored { get; set; } = 1;
        public int OverlapConfirmed { get; set; } = 1;

        public static OutboxRowSnapshot Snap(string id, DateTime? disp = null, string? by = null, DateTime? lease = null) { var m = CleanupLoadRunner.CreateOutboxMessage(id, "s", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)); return new(id, m.MessageId!, m.To, m.EventTypeId, m.SessionId, m.CorrelationId, m.Payload, 0, null, m.CreatedAtUtc, disp, "tp", "ts", 1, null, null, null, null, lease, by); }

        public static DirectFixture CreateClean()
        {
            var map = Enum.GetValues<SentinelGroup>().ToDictionary(g => g, g => (IReadOnlyList<string>)[$"s-{g}-0", $"s-{g}-1"]);
            var f = new DirectFixture { Sentinels = new SentinelSet(map, "old-", 10) };
            foreach (var (g, ids) in map)
            {
                if (g == SentinelGroup.DispatchedJustOutsideLimit) continue;
                foreach (var id in ids)
                {
                    var snap = g == SentinelGroup.SentNotConfirmed ? Snap(id, by: "inflight", lease: DateTime.UtcNow.AddMinutes(20)) : Snap(id);
                    f.Before[id] = snap;
                    if (g == SentinelGroup.SentNotConfirmed) { f.PostCleanupInFlight[id] = snap; f.After[id] = snap with { DispatchedAtUtc = DateTime.UtcNow, LeaseUntilUtc = null }; }
                    else f.After[id] = snap;
                }
            }

            var live1 = CleanupLoadRunner.CreateOutboxMessage("live-1", "ls1", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var live2 = CleanupLoadRunner.CreateOutboxMessage("live-2", "ls2", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            f.StoredLive["live-1"] = live1; f.StoredLive["live-2"] = live2; f.SentIds.Add("live-1"); f.ConfirmedIds.Add("live-1");
            f.LiveSnapshots["live-1"] = new(live1.Id, live1.MessageId!, live1.To, live1.EventTypeId, live1.SessionId, live1.CorrelationId, live1.Payload, 0, null, live1.CreatedAtUtc, DateTime.UtcNow, null, null, 2, null, null, null, null, null, "arm");
            f.LiveSnapshots["live-2"] = new(live2.Id, live2.MessageId!, live2.To, live2.EventTypeId, live2.SessionId, live2.CorrelationId, live2.Payload, 0, null, live2.CreatedAtUtc, null, null, null, 3, null, null, null, null, null, null);
            return f;
        }

        public SentinelVerificationResult RunVerify(bool requireOverlap = true) =>
            CleanupLoadRunner.VerifyArm(true, requireOverlap, Sentinels, Before, After, PostCleanupInFlight, RemainingOldSentinels, RemainingBulkOld, ReturnedDeleted, StoredLive, SentIds, ConfirmedIds, LiveSnapshots, OverlapStored, OverlapConfirmed);
    }

    internal sealed class FakeCleanupLoadBackend(bool deterministicOverlap = false, bool unavailableDmvs = false, Exception? throwInCleanup = null, Exception? throwOnBoundaryStamp = null) : ICleanupLoadBackend
    {
        public int PreparedArmCount { get; private set; }
        public int ObserverStartedCount { get; private set; }
        public int ObserverStoppedCount { get; private set; }
        public int BoundaryStampedCount { get; private set; }
        public int ArmDisposedCount { get; private set; }

        public Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken ct) => Task.FromResult(CleanupLoadRunner.CreateEnvironmentMetadata("fake-in-memory", "FakeSqlServer", null, "in-memory"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, CancellationToken ct)
        {
            PreparedArmCount++;
            var store = new FakeOutboxStore(options.PurgeBatchSize, throwInCleanup);
            var sentinels = store.SeedArm(armIndex, options);
            var observer = new FakeObserver(store, unavailableDmvs, () => ObserverStartedCount++, () => ObserverStoppedCount++);
            Func<Func<CancellationToken, Task>, Func<CancellationToken, Task<int>>, CancellationToken, Task<int>>? overlapHook = deterministicOverlap ? (ov, purge, token) => store.RunPurgeWithPauseAsync(ov, purge, token) : null;
            return Task.FromResult(new ArmContext(store, store, store, observer, sentinels, _ => { BoundaryStampedCount++; if (throwOnBoundaryStamp is not null) throw throwOnBoundaryStamp; store.StampBoundaries(sentinels, options.RetentionPeriod); return Task.CompletedTask; }, (ids, _) => Task.FromResult(store.ReadSnapshots(ids)), (p, _) => Task.FromResult(store.CountWithPrefix(p)), () => 0, () => 0, overlapHook, _ => { ArmDisposedCount++; return Task.CompletedTask; }));
        }

        private sealed class FakeObserver(FakeOutboxStore store, bool unavailableDmvs, Action onStart, Action onStop) : IArmObserver
        {
            public Task StartAsync(CancellationToken ct) { onStart(); return Task.CompletedTask; }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task<CleanupObservation> StopAsync(CancellationToken ct) { onStop(); var b = store.PurgeBatchDurationsMs.ToArray(); return Task.FromResult(unavailableDmvs ? new CleanupObservation(b.Length, b, LoadStats.ComputePercentiles(b), null, null, null, null, null, null, null, null, ["DMV permissions denied (simulated)"]) : new CleanupObservation(b.Length, b, LoadStats.ComputePercentiles(b), 0, 0, 0, 0, false, 0, 0, 0, [])); }
        }

        private sealed class FakeOutboxStore(int purgeBatchSize, Exception? throwInCleanup) : IOutbox, IOutboxClaiming, IOutboxCleanup
        {
            private readonly object _gate = new();
            private readonly Dictionary<string, OutboxRowSnapshot> _rows = new(StringComparer.Ordinal);
            private TaskCompletionSource? _pauseGate, _pausedSignal;
            private long _seq;
            public ConcurrentQueue<double> PurgeBatchDurationsMs { get; } = new();

            public SentinelSet SeedArm(int armIndex, CleanupLoadOptions options)
            {
                var (oldPrefix, now, cutoff) = ($"old-a{armIndex}-", DateTime.UtcNow, DateTime.UtcNow - options.RetentionPeriod);
                lock (_gate)
                {
                    for (var i = 1; i <= options.OldRowCount; i++) _rows[$"{oldPrefix}{i:D7}"] = MakeRow($"{oldPrefix}{i:D7}", $"old-s{i % 16}", cutoff.AddHours(-2), disp: cutoff.AddHours(-1));
                    var map = new Dictionary<SentinelGroup, IReadOnlyList<string>>();
                    void Add(SentinelGroup g, string sfx, string sess, DateTime cr, DateTime? disp = null, int? att = null, DateTime? next = null, string? err = null, DateTime? park = null, DateTime? lease = null, string? by = null) { var id = $"sent-a{armIndex}-{sfx}"; _rows[id] = MakeRow(id, sess, cr, disp, att, next, err, park, lease, by); map[g] = map.TryGetValue(g, out var ex) ? [.. ex, id] : [id]; }
                    for (var i = 0; i < 2; i++)
                    {
                        Add(SentinelGroup.Parked, $"parked-{i}", "sentinel-blocked", cutoff.AddHours(-48), att: 20, err: "poison", park: cutoff.AddHours(-24));
                        Add(SentinelGroup.NotSent, $"notsent-{i}", "sentinel-blocked", cutoff.AddHours(-48));
                        Add(SentinelGroup.ClaimedExpiredLease, $"expired-{i}", "sentinel-blocked", cutoff.AddHours(-48), lease: now.AddHours(-2), by: "sentinel-expired-owner");
                        Add(SentinelGroup.ClaimedLiveLease, $"livelease-{i}", $"sentinel-live-{i}", cutoff.AddHours(-48), lease: now.AddHours(2), by: "sentinel-live-owner");
                        Add(SentinelGroup.WaitingForRetry, $"retry-{i}", $"sentinel-retry-{i}", cutoff.AddHours(-48), att: 2, next: now.AddHours(2), err: "transient");
                        Add(SentinelGroup.SentNotConfirmed, $"inflight-{i}", $"sentinel-inflight-{i}", now.AddMinutes(-5));
                        Add(SentinelGroup.DispatchedRecent, $"recent-{i}", $"sentinel-recent-{i}", now.AddMinutes(-10), disp: now.AddMinutes(-1));
                        Add(SentinelGroup.DispatchedJustInsideLimit, $"inside-{i}", $"sentinel-inside-{i}", cutoff.AddMinutes(-5), disp: cutoff.AddSeconds(5));
                        Add(SentinelGroup.DispatchedJustOutsideLimit, $"outside-{i}", $"sentinel-outside-{i}", cutoff.AddMinutes(-10), disp: cutoff.AddSeconds(-5));
                    }

                    return new SentinelSet(map, oldPrefix, options.OldRowCount);
                }
            }

            public void StampBoundaries(SentinelSet s, TimeSpan retention) { var cutoff = DateTime.UtcNow - retention; lock (_gate) { foreach (var id in s.IdsByGroup[SentinelGroup.DispatchedJustInsideLimit]) _rows[id] = _rows[id] with { DispatchedAtUtc = cutoff.AddSeconds(5) }; foreach (var id in s.IdsByGroup[SentinelGroup.DispatchedJustOutsideLimit]) _rows[id] = _rows[id] with { DispatchedAtUtc = cutoff.AddSeconds(-5) }; } }

            public async Task<int> RunPurgeWithPauseAsync(Func<CancellationToken, Task> overlap, Func<CancellationToken, Task<int>> purge, CancellationToken ct)
            {
                _pausedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously); _pauseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var purgeTask = Task.Run(() => purge(ct), ct);
                try { await _pausedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); await overlap(ct); } finally { _pauseGate.TrySetResult(); }
                return await purgeTask;
            }

            public IReadOnlyDictionary<string, OutboxRowSnapshot> ReadSnapshots(IEnumerable<string> ids) { lock (_gate) return ids.Where(_rows.ContainsKey).ToDictionary(static id => id, id => _rows[id], StringComparer.Ordinal); }
            public long CountWithPrefix(string prefix) { lock (_gate) return _rows.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal)); }
            public Task StoreAsync(OutboxMessage m, CancellationToken ct = default) { lock (_gate) _rows[m.Id] = FromMessage(m); return Task.CompletedTask; }
            public Task StoreBatchAsync(IEnumerable<OutboxMessage> ms, CancellationToken ct = default) { lock (_gate) foreach (var m in ms) _rows[m.Id] = FromMessage(m); return Task.CompletedTask; }
            public Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken ct = default) { lock (_gate) return Task.FromResult<IReadOnlyList<OutboxMessage>>(_rows.Values.Where(r => r.DispatchedAtUtc is null).OrderBy(r => r.SequenceNumber).Take(batchSize).Select(ToMessage).ToList()); }
            public Task MarkAsDispatchedAsync(string id, CancellationToken ct = default) => MarkAsDispatchedAsync([id], ct);
            public Task MarkAsDispatchedAsync(IEnumerable<string> ids, CancellationToken ct = default) { lock (_gate) { var now = DateTime.UtcNow; foreach (var id in ids) if (_rows.TryGetValue(id, out var r) && r.DispatchedAtUtc is null) _rows[id] = r with { DispatchedAtUtc = now }; } return Task.CompletedTask; }
            public Task RecordDispatchFailureAsync(string id, string claimantId, string error, TimeSpan retryDelay, bool park, CancellationToken ct = default) => Task.CompletedTask;
            public Task ReleaseClaimsAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default) { lock (_gate) foreach (var id in ids) if (_rows.TryGetValue(id, out var r) && r.DispatchedAtUtc is null && r.ClaimedBy == claimantId) _rows[id] = r with { LeaseUntilUtc = null }; return Task.CompletedTask; }

            public Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(int batchSize, string claimantId, TimeSpan leaseDuration, CancellationToken ct = default)
            {
                lock (_gate)
                {
                    var now = DateTime.UtcNow;
                    var blocked = _rows.Values.Where(r => r.DispatchedAtUtc is null && !string.IsNullOrEmpty(r.SessionId) && (r.ParkedAtUtc is not null || r.NextAttemptAtUtc > now || r.LeaseUntilUtc > now)).Select(r => r.SessionId!).ToHashSet(StringComparer.Ordinal);
                    var claimed = new List<OutboxMessage>();
                    foreach (var r in _rows.Values.Where(r => r.DispatchedAtUtc is null && r.ParkedAtUtc is null && (r.NextAttemptAtUtc is null || r.NextAttemptAtUtc <= now) && (r.LeaseUntilUtc is null || r.LeaseUntilUtc <= now) && (string.IsNullOrEmpty(r.SessionId) || !blocked.Contains(r.SessionId))).OrderBy(r => r.SequenceNumber).Take(batchSize).ToList())
                    { var u = r with { LeaseUntilUtc = now + leaseDuration, ClaimedBy = claimantId }; _rows[r.Id] = u; claimed.Add(ToMessage(u)); }
                    return Task.FromResult<IReadOnlyList<OutboxMessage>>(claimed);
                }
            }

            public Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default)
            {
                lock (_gate)
                {
                    var now = DateTime.UtcNow;
                    var confirmed = new List<string>();
                    foreach (var id in ids) if (_rows.TryGetValue(id, out var r) && string.Equals(r.ClaimedBy, claimantId, StringComparison.Ordinal)) { _rows[id] = r with { DispatchedAtUtc = r.DispatchedAtUtc ?? now, LeaseUntilUtc = null }; confirmed.Add(id); }
                    return Task.FromResult<IReadOnlyCollection<string>>(confirmed);
                }
            }

            public async Task<int> PurgeDispatchedAsync(TimeSpan olderThan, CancellationToken ct = default)
            {
                if (throwInCleanup is not null) throw throwInCleanup;
                var (cutoff, total, batchNum) = (DateTime.UtcNow - olderThan, 0, 0);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (batchNum == 1 && _pausedSignal is not null && _pauseGate is not null) { _pausedSignal.TrySetResult(); await _pauseGate.Task.WaitAsync(ct); }
                    var start = Stopwatch.GetTimestamp();
                    int deleted;
                    lock (_gate) { var v = _rows.Values.Where(r => r.DispatchedAtUtc is not null && r.DispatchedAtUtc < cutoff).Take(purgeBatchSize).Select(r => r.Id).ToList(); foreach (var id in v) _rows.Remove(id); deleted = v.Count; }
                    batchNum++; PurgeBatchDurationsMs.Enqueue(Stopwatch.GetElapsedTime(start).TotalMilliseconds); total += deleted;
                    if (deleted < purgeBatchSize) return total;
                }
            }

            private OutboxRowSnapshot MakeRow(string id, string sess, DateTime cr, DateTime? disp = null, int? att = null, DateTime? next = null, string? err = null, DateTime? park = null, DateTime? lease = null, string? by = null) { var m = CleanupLoadRunner.CreateOutboxMessage(id, sess, cr); return new(id, m.MessageId!, m.To, m.EventTypeId, sess, m.CorrelationId, m.Payload, 0, null, cr, disp, "00-tp", "ts", ++_seq, att, next, err, park, lease, by); }
            private OutboxRowSnapshot FromMessage(OutboxMessage m) => new(m.Id, m.MessageId ?? m.Id, m.To, m.EventTypeId, m.SessionId, m.CorrelationId, m.Payload, m.EnqueueDelayMinutes, m.ScheduledEnqueueTimeUtc, m.CreatedAtUtc, m.DispatchedAtUtc, m.TraceParent, m.TraceState, ++_seq, null, null, null, null, null, null);
            private static OutboxMessage ToMessage(OutboxRowSnapshot r) => new() { Id = r.Id, MessageId = r.MessageId, To = r.To, EventTypeId = r.EventTypeId, SessionId = r.SessionId, CorrelationId = r.CorrelationId, Payload = r.Payload, EnqueueDelayMinutes = r.EnqueueDelayMinutes, ScheduledEnqueueTimeUtc = r.ScheduledEnqueueTimeUtc, CreatedAtUtc = r.CreatedAtUtc, DispatchedAtUtc = r.DispatchedAtUtc, TraceParent = r.TraceParent, TraceState = r.TraceState, AttemptCount = r.AttemptCount ?? 0 };
        }
    }
}
