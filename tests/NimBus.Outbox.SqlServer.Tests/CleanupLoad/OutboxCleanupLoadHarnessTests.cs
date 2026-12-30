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
    public void BuildAbbaSchedule_alternates_without_with_with_without_across_rounds()
    {
        CollectionAssert.AreEqual(new[] { false, true, true, false }, CleanupLoadRunner.BuildAbbaSchedule(1).ToArray());
        CollectionAssert.AreEqual(new[] { false, true, true, false, false, true, true, false }, CleanupLoadRunner.BuildAbbaSchedule(2).ToArray());
    }

    [TestMethod]
    public void LoadStats_computes_percentiles_and_median_spread_accurately()
    {
        var p = LoadStats.ComputePercentiles([10, 20, 30, 40, 50, 60, 70, 80, 90, 100]);
        Assert.AreEqual(55.0, p.P50Ms, 0.01);
        Assert.AreEqual(95.5, p.P95Ms, 0.01);
        Assert.AreEqual(99.1, p.P99Ms, 0.01);
        Assert.AreEqual(100.0, p.MaxMs, 0.01);
        Assert.AreEqual(10, p.Count);

        var spread = LoadStats.ComputeMedianSpread([100, 120, 80, 140]);
        Assert.AreEqual(110.0, spread.Median, 0.01);
        Assert.AreEqual(80.0, spread.Min, 0.01);
        Assert.AreEqual(140.0, spread.Max, 0.01);
        Assert.AreEqual(30.0, spread.Iqr, 0.01);
        Assert.AreEqual(4, spread.Samples);
    }

    [TestMethod]
    [DataRow("Server=myserver.database.windows.net;Database=app;")]
    [DataRow("Data Source=tcp:MYSERVER.DATABASE.WINDOWS.NET,1433;Initial Catalog=app;")]
    [DataRow("Server=foo.database.usgovcloudapi.net;Database=app;")]
    public void CleanupLoadGuard_refuses_azure_sql_hosts_unless_override_is_enabled(string connectionString)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: false));
        CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: true);
    }

    [TestMethod]
    [DataRow("Server=localhost,1433;Database=master;User Id=sa;Password=x;")]
    [DataRow("Data Source=127.0.0.1,1433;Initial Catalog=master;")]
    [DataRow("Server=(localdb)\\MSSQLLocalDB;Database=master;")]
    public void CleanupLoadGuard_allows_local_and_container_hosts(string connectionString) =>
        CleanupLoadGuard.EnsureSafeTarget(connectionString, allowAzure: false);

    [TestMethod]
    public async Task Harness_runs_abba_arms_observes_both_arms_and_verifies_all_sentinels_and_concurrent_rows()
    {
        await using var backend = new FakeCleanupLoadBackend();
        var report = await CleanupLoadRunner.RunAsync(backend, CreateFastFakeOptions(oldRows: 60, purgeBatchSize: 15));

        Assert.IsTrue(report.CorrectnessPassed, string.Join(" | ", report.CorrectnessFailures));
        CollectionAssert.AreEqual(new[] { false, true, true, false }, report.Arms.Select(a => a.CleanupEnabled).ToArray());
        Assert.AreEqual(4, backend.PreparedArmCount, "Every arm must re-seed from the same starting table.");
        Assert.AreEqual(4, backend.ObserverStartedCount, "Observers must run in BOTH without and with arms.");
        Assert.AreEqual(4, backend.ObserverStoppedCount);

        foreach (var arm in report.Arms)
        {
            Assert.IsTrue(arm.Verification.Passed, string.Join(" | ", arm.Verification.Failures));
            Assert.AreEqual(16, arm.Verification.SurvivorsChecked, "8 survivor sentinel groups x 2 rows = 16.");
            Assert.IsTrue(arm.FullArm.RowsSent > 0);
            if (arm.CleanupEnabled)
            {
                Assert.IsNotNull(arm.Cleanup);
                Assert.IsNotNull(arm.DuringCleanup);
                Assert.IsNotNull(arm.AfterCleanup);
                Assert.AreEqual(62, arm.Cleanup.RowsDeleted);
                Assert.IsTrue(arm.Cleanup.Observation.BatchCount >= 4);
                Assert.AreEqual(0, arm.Verification.OldSentinelsRemaining);
                Assert.AreEqual(0L, arm.Verification.BulkOldRowsRemaining);
            }
            else
            {
                Assert.IsNull(arm.Cleanup);
                Assert.AreEqual(2, arm.Verification.OldSentinelsRemaining);
                Assert.AreEqual(60L, arm.Verification.BulkOldRowsRemaining);
            }
        }

        var text = report.FormatText();
        StringAssert.Contains(text, "Sampler note: lock and wait polling runs every 25 ms", StringComparison.Ordinal);
        StringAssert.Contains(text, "Advisory cost marks", StringComparison.Ordinal);
        StringAssert.Contains(text, "Cleanup errors: 0 | Cleanup deadlocks: 0", StringComparison.Ordinal);
        StringAssert.Contains(CleanupLoadOptions.SerializeReport(report), "\"CorrectnessPassed\": true", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(SentinelGroup.NotSent)]
    [DataRow(SentinelGroup.ClaimedLiveLease)]
    [DataRow(SentinelGroup.ClaimedExpiredLease)]
    [DataRow(SentinelGroup.Parked)]
    [DataRow(SentinelGroup.WaitingForRetry)]
    [DataRow(SentinelGroup.SentNotConfirmed)]
    [DataRow(SentinelGroup.DispatchedRecent)]
    [DataRow(SentinelGroup.DispatchedJustInsideLimit)]
    public async Task Harness_fails_red_when_cleanup_deletes_any_survivor_sentinel_group(SentinelGroup victimGroup)
    {
        await using var backend = new FakeCleanupLoadBackend(onPurge: (rows, sentinels) => rows.Remove(sentinels.IdsByGroup[victimGroup][0]));
        var report = await CleanupLoadRunner.RunAsync(backend, CreateFastFakeOptions(oldRows: 10, purgeBatchSize: 10));

        Assert.IsFalse(report.CorrectnessPassed, $"Deleting {victimGroup} must make verification fail red.");
        Assert.IsTrue(
            report.CorrectnessFailures.Any(f => f.Contains(victimGroup.ToString(), StringComparison.Ordinal) && f.Contains("deleted", StringComparison.Ordinal)),
            $"Expected failure naming {victimGroup}, got: {string.Join(" | ", report.CorrectnessFailures)}");
    }

    [TestMethod]
    public async Task Harness_fails_red_when_survivor_column_changes_old_row_is_left_behind_or_concurrent_row_is_deleted()
    {
        await using (var mutated = new FakeCleanupLoadBackend(onPurge: (rows, s) => { var id = s.IdsByGroup[SentinelGroup.Parked][0]; rows[id] = rows[id] with { LastError = "tampered" }; }))
        {
            var r = await CleanupLoadRunner.RunAsync(mutated, CreateFastFakeOptions(10, 10));
            Assert.IsFalse(r.CorrectnessPassed);
            Assert.IsTrue(r.CorrectnessFailures.Any(f => f.Contains("Parked", StringComparison.Ordinal) && f.Contains("changed columns", StringComparison.Ordinal)));
        }

        await using (var leftOldSentinel = new FakeCleanupLoadBackend(skipIdPrefix: "sent-a2-outside-"))
        {
            var r = await CleanupLoadRunner.RunAsync(leftOldSentinel, CreateFastFakeOptions(10, 10));
            Assert.IsFalse(r.CorrectnessPassed);
            Assert.IsTrue(r.CorrectnessFailures.Any(f => f.Contains("DispatchedJustOutsideLimit", StringComparison.Ordinal) && f.Contains("NOT deleted", StringComparison.Ordinal)));
        }

        await using (var leftBulkOld = new FakeCleanupLoadBackend(skipIdPrefix: "old-a2-0000001"))
        {
            var r = await CleanupLoadRunner.RunAsync(leftBulkOld, CreateFastFakeOptions(10, 10));
            Assert.IsFalse(r.CorrectnessPassed);
            Assert.IsTrue(r.CorrectnessFailures.Any(f => f.Contains("bulk old dispatched rows remained", StringComparison.Ordinal)));
        }

        await using (var deletedLive = new FakeCleanupLoadBackend(onPurge: (rows, _) => { var live = rows.Keys.FirstOrDefault(k => k.StartsWith("live-", StringComparison.Ordinal)); if (live is not null) rows.Remove(live); }))
        {
            var r = await CleanupLoadRunner.RunAsync(deletedLive, CreateFastFakeOptions(10, 10));
            Assert.IsFalse(r.CorrectnessPassed);
            Assert.IsTrue(r.CorrectnessFailures.Any(f => f.Contains("Concurrent", StringComparison.Ordinal) && f.Contains("live-", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public async Task Harness_reports_cleanup_error_separately_from_sending_errors_and_flags_short_cleanup()
    {
        await using var backend = new FakeCleanupLoadBackend(throwInCleanup: new InvalidOperationException("simulated purge failure"));
        var report = await CleanupLoadRunner.RunAsync(backend, CreateFastFakeOptions(oldRows: 10, purgeBatchSize: 10));

        Assert.IsFalse(report.CorrectnessPassed);
        var withArm = report.Arms.First(a => a.CleanupEnabled);
        Assert.AreEqual(1, withArm.Cleanup!.CleanupErrors);
        Assert.AreEqual(0, withArm.Cleanup.CleanupDeadlocks);
        Assert.AreEqual(0, withArm.FullArm.SendErrors, "Cleanup error must not be counted as a sending error.");
        Assert.IsTrue(withArm.Cleanup.EndedTooSoonToIsolate);
        StringAssert.Contains(report.FormatText(), "WARNING: cleanup ended too soon", StringComparison.Ordinal);
    }

    internal static CleanupLoadOptions CreateFastFakeOptions(int oldRows = 40, int purgeBatchSize = 10) => new(
        oldRows, 1, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50), purgeBatchSize,
        TimeSpan.FromHours(24), TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(20), 2, 10, 4, "current", false, null);

    internal sealed class FakeCleanupLoadBackend(
        Action<Dictionary<string, OutboxRowSnapshot>, SentinelSet>? onPurge = null,
        string? skipIdPrefix = null,
        Exception? throwInCleanup = null) : ICleanupLoadBackend
    {
        public int PreparedArmCount { get; private set; }
        public int ObserverStartedCount { get; private set; }
        public int ObserverStoppedCount { get; private set; }

        public Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken ct) =>
            Task.FromResult(CleanupLoadRunner.CreateEnvironmentMetadata("fake-in-memory", "FakeSqlServer", null, "in-memory"));

        public Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, CancellationToken ct)
        {
            PreparedArmCount++;
            var store = new FakeOutboxStore(options.PurgeBatchSize, onPurge, skipIdPrefix, throwInCleanup);
            var sentinels = store.SeedArm(armIndex, options);
            var observer = new FakeObserver(store, () => ObserverStartedCount++, () => ObserverStoppedCount++);
            return Task.FromResult(new ArmContext(store, store, store, observer, sentinels, (ids, _) => Task.FromResult(store.ReadSnapshots(ids)), (p, _) => Task.FromResult(store.CountWithPrefix(p)), TimeSpan.FromSeconds(10), _ => Task.CompletedTask));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class FakeObserver(FakeOutboxStore store, Action onStart, Action onStop) : IArmObserver
        {
            public Task StartAsync(CancellationToken ct) { onStart(); return Task.CompletedTask; }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task<CleanupObservation> StopAsync(CancellationToken ct)
            {
                onStop();
                var batches = store.PurgeBatchDurationsMs.ToArray();
                return Task.FromResult(new CleanupObservation(batches.Length, batches, LoadStats.ComputePercentiles(batches), 0, 0, 0, 0, 0, 0, 0, new Dictionary<string, int>(StringComparer.Ordinal), false, 0, 0, [], 0, ["fake observer"]));
            }
        }

        private sealed class FakeOutboxStore(int purgeBatchSize, Action<Dictionary<string, OutboxRowSnapshot>, SentinelSet>? onPurge, string? skipIdPrefix, Exception? throwInCleanup) : IOutbox, IOutboxClaiming, IOutboxCleanup
        {
            private readonly object _gate = new();
            private readonly Dictionary<string, OutboxRowSnapshot> _rows = new(StringComparer.Ordinal);
            private SentinelSet _sentinels = null!;
            private long _seq;
            public ConcurrentQueue<double> PurgeBatchDurationsMs { get; } = new();

            public SentinelSet SeedArm(int armIndex, CleanupLoadOptions options)
            {
                var oldPrefix = $"old-a{armIndex}-";
                var now = DateTime.UtcNow;
                var cutoff = now - options.RetentionPeriod;
                lock (_gate)
                {
                    for (var i = 1; i <= options.OldRowCount; i++) _rows[$"{oldPrefix}{i:D7}"] = MakeRow($"{oldPrefix}{i:D7}", $"old-s{i % 16}", cutoff.AddHours(-2), disp: cutoff.AddHours(-1));
                    var map = new Dictionary<SentinelGroup, IReadOnlyList<string>>();
                    void Add(SentinelGroup g, string sfx, string sess, DateTime cr, DateTime? disp = null, int? att = null, DateTime? next = null, string? err = null, DateTime? park = null, DateTime? lease = null, string? by = null)
                    {
                        var id = $"sent-a{armIndex}-{sfx}";
                        _rows[id] = MakeRow(id, sess, cr, disp, att, next, err, park, lease, by);
                        map[g] = map.TryGetValue(g, out var ex) ? [.. ex, id] : [id];
                    }

                    for (var i = 0; i < 2; i++)
                    {
                        Add(SentinelGroup.Parked, $"parked-{i}", "sentinel-blocked", cutoff.AddHours(-48), att: 20, err: "poison", park: cutoff.AddHours(-24));
                        Add(SentinelGroup.NotSent, $"notsent-{i}", "sentinel-blocked", cutoff.AddHours(-48));
                        Add(SentinelGroup.ClaimedExpiredLease, $"expired-{i}", "sentinel-blocked", cutoff.AddHours(-48), lease: now.AddHours(-2), by: "sentinel-expired-owner");
                        Add(SentinelGroup.ClaimedLiveLease, $"livelease-{i}", $"sentinel-live-{i}", cutoff.AddHours(-48), lease: now.AddHours(2), by: "sentinel-live-owner");
                        Add(SentinelGroup.WaitingForRetry, $"retry-{i}", $"sentinel-retry-{i}", cutoff.AddHours(-48), att: 2, next: now.AddHours(2), err: "transient");
                        Add(SentinelGroup.SentNotConfirmed, $"inflight-{i}", $"sentinel-inflight-{i}", now.AddMinutes(-5));
                        Add(SentinelGroup.DispatchedRecent, $"recent-{i}", $"sentinel-recent-{i}", now.AddMinutes(-10), disp: now.AddMinutes(-1));
                        Add(SentinelGroup.DispatchedJustInsideLimit, $"inside-{i}", $"sentinel-inside-{i}", cutoff.AddMinutes(-5), disp: cutoff + options.WarmupDuration + TimeSpan.FromSeconds(5));
                        Add(SentinelGroup.DispatchedJustOutsideLimit, $"outside-{i}", $"sentinel-outside-{i}", cutoff.AddMinutes(-10), disp: cutoff - TimeSpan.FromSeconds(5));
                    }

                    return _sentinels = new SentinelSet(map, oldPrefix, options.OldRowCount);
                }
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
                    {
                        var u = r with { LeaseUntilUtc = now + leaseDuration, ClaimedBy = claimantId };
                        _rows[r.Id] = u;
                        claimed.Add(ToMessage(u));
                    }

                    return Task.FromResult<IReadOnlyList<OutboxMessage>>(claimed);
                }
            }

            public Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default)
            {
                lock (_gate)
                {
                    var now = DateTime.UtcNow;
                    var confirmed = new List<string>();
                    foreach (var id in ids)
                        if (_rows.TryGetValue(id, out var r) && string.Equals(r.ClaimedBy, claimantId, StringComparison.Ordinal)) { _rows[id] = r with { DispatchedAtUtc = r.DispatchedAtUtc ?? now, LeaseUntilUtc = null }; confirmed.Add(id); }
                    return Task.FromResult<IReadOnlyCollection<string>>(confirmed);
                }
            }

            public async Task<int> PurgeDispatchedAsync(TimeSpan olderThan, CancellationToken ct = default)
            {
                if (throwInCleanup is not null) throw throwInCleanup;
                var cutoff = DateTime.UtcNow - olderThan;
                var total = 0;
                var mutated = false;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var start = Stopwatch.GetTimestamp();
                    int deleted;
                    lock (_gate)
                    {
                        var victims = _rows.Values
                            .Where(r => r.DispatchedAtUtc is not null && r.DispatchedAtUtc < cutoff && (skipIdPrefix is null || !r.Id.StartsWith(skipIdPrefix, StringComparison.Ordinal)))
                            .Take(purgeBatchSize).Select(r => r.Id).ToList();
                        foreach (var id in victims) _rows.Remove(id);
                        deleted = victims.Count;
                        if (!mutated && onPurge is not null) { mutated = true; onPurge(_rows, _sentinels); }
                    }

                    await Task.Delay(5, ct);
                    PurgeBatchDurationsMs.Enqueue(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    total += deleted;
                    if (deleted < purgeBatchSize) return total;
                }
            }

            private OutboxRowSnapshot MakeRow(string id, string sess, DateTime cr, DateTime? disp = null, int? att = null, DateTime? next = null, string? err = null, DateTime? park = null, DateTime? lease = null, string? by = null)
            {
                var m = CleanupLoadRunner.CreateOutboxMessage(id, sess, cr);
                return new(id, m.MessageId!, m.To, m.EventTypeId, sess, m.CorrelationId, m.Payload, 0, null, cr, disp, "00-tp", "ts", ++_seq, att, next, err, park, lease, by);
            }

            private OutboxRowSnapshot FromMessage(OutboxMessage m) => new(m.Id, m.MessageId ?? m.Id, m.To, m.EventTypeId, m.SessionId, m.CorrelationId, m.Payload, m.EnqueueDelayMinutes, m.ScheduledEnqueueTimeUtc, m.CreatedAtUtc, m.DispatchedAtUtc, m.TraceParent, m.TraceState, ++_seq, null, null, null, null, null, null);
            private static OutboxMessage ToMessage(OutboxRowSnapshot r) => new() { Id = r.Id, MessageId = r.MessageId, To = r.To, EventTypeId = r.EventTypeId, SessionId = r.SessionId, CorrelationId = r.CorrelationId, Payload = r.Payload, EnqueueDelayMinutes = r.EnqueueDelayMinutes, ScheduledEnqueueTimeUtc = r.ScheduledEnqueueTimeUtc, CreatedAtUtc = r.CreatedAtUtc, DispatchedAtUtc = r.DispatchedAtUtc, TraceParent = r.TraceParent, TraceState = r.TraceState, AttemptCount = r.AttemptCount ?? 0 };
        }
    }
}
