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
    public void BuildAbbaSchedule_LoadStats_EventLog_and_MonotonicDelta_behave_as_specified()
    {
        CollectionAssert.AreEqual(new[] { false, true, true, false }, CleanupLoadRunner.BuildAbbaSchedule(1).ToArray());
        CollectionAssert.AreEqual(new[] { false, true, true, false, false, true, true, false }, CleanupLoadRunner.BuildAbbaSchedule(2).ToArray());
        var p = LoadStats.ComputePercentiles([10, 20, 30, 40, 50, 60, 70, 80, 90, 100]);
        Assert.AreEqual(55.0, p.P50Ms!.Value, 0.01); Assert.AreEqual(95.5, p.P95Ms!.Value, 0.01); Assert.AreEqual(99.1, p.P99Ms!.Value, 0.01); Assert.AreEqual(100.0, p.MaxMs!.Value, 0.01); Assert.AreEqual(10, p.Count);
        Assert.IsNull(LoadStats.ComputePercentiles([]).P50Ms);
        var s = LoadStats.ComputeMedianSpread([100, 120, 80, 140]);
        Assert.AreEqual(110.0, s.Median, 0.01); Assert.AreEqual(80.0, s.Min, 0.01); Assert.AreEqual(140.0, s.Max, 0.01); Assert.AreEqual(30.0, s.Iqr, 0.01); Assert.AreEqual(4, s.Samples);

        var log = new CleanupLoadRunner.ArmEventLog();
        log.Record(EventKind.Insert, 1.5, 2.5, 1000, "straddle-start"); log.Record(EventKind.Insert, 3.5, 4.5, 1000, "straddle-end"); log.Record(EventKind.Insert, 2.1, 3.9, 1800, "strict-inside");
        Assert.AreEqual(1, log.CountStrictInside(EventKind.Insert, 2.0, 4.0));

        Assert.AreEqual(5L, SqlServerCleanupLoadBackend.ComputeMonotonicDelta(10, 15));
        Assert.IsNull(SqlServerCleanupLoadBackend.ComputeMonotonicDelta(15, 10));
        Assert.IsNull(SqlServerCleanupLoadBackend.ComputeMonotonicDelta(null, 10));
        Assert.AreEqual(300L, SqlServerCleanupLoadBackend.ComputePeakLogBytes(100, 200, 300, anyReadFailed: false));
        Assert.IsNull(SqlServerCleanupLoadBackend.ComputePeakLogBytes(null, 200, 300, anyReadFailed: false));
        Assert.IsNull(SqlServerCleanupLoadBackend.ComputePeakLogBytes(100, null, 300, anyReadFailed: false));
        Assert.IsNull(SqlServerCleanupLoadBackend.ComputePeakLogBytes(100, 200, 300, anyReadFailed: true));

        var latLog = new CleanupLoadRunner.ArmEventLog();
        latLog.RecordSent(1.0, 1.05, "unknown-store-time");
        var latWin = latLog.BuildWindow("lat", 0, 2);
        Assert.AreEqual(1, latWin.RowsSent); Assert.AreEqual(1, latWin.UnknownLatencySends);
        Assert.AreEqual(0, latWin.StoreToSentMs.Count, "Unknown latency must not be inserted into percentiles as 0 ms.");
        var unkText = new CleanupLoadReport(CleanupLoadRunner.CreateEnvironmentMetadata("fake", "Fake", null, "in-mem"), CreateFastFakeOptions(), AdvisoryThresholds.Default, [new ArmResult(1, 1, false, 2, 2, false, latWin, null, null, null, null, null, null)], new ComparisonSummary(new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), null, null, true, []), RunOutcome.Passed, [], []).FormatText();
        StringAssert.Contains(unkText, "store->sent p50/p95/p99=not available (unknownLat=1)", StringComparison.Ordinal);
        Assert.IsFalse(unkText.Contains("0.0/0.0/0.0 ms", StringComparison.Ordinal), "Empty percentiles must print 'not available', not 0.0/0.0/0.0 ms.");

        // Shortest-L rule: 1s and 9s cleanups use L=1s (never 5s median), so post-cleanup rows never leak into the 1s arm.
        ArmRunRecord MakeSyntheticRun(int idx, bool clean, double cleanDur, int rowsFirstSec, int rowsAfterFirstSec)
        {
            var l = new CleanupLoadRunner.ArmEventLog();
            for (var i = 0; i < rowsFirstSec; i++) { l.RecordStored(1.0, 1.01, 10, [$"r{idx}-{i}"]); l.RecordSent(1.02, 1.05 + (i * 0.01), $"r{idx}-{i}"); }
            for (var i = 0; i < rowsAfterFirstSec; i++) { l.RecordStored(2.5, 2.51, 10, [$"a{idx}-{i}"]); l.RecordSent(2.52, 2.55 + (i * 0.01), $"a{idx}-{i}"); }
            var w = l.BuildWindow("steady-window", 1.0, 11.0);
            return new ArmRunRecord(new ArmResult(idx, 1, clean, 10, 11, false, w, null, null, null, null, null, null), l, 1.0, clean ? 1.0 : null, clean ? 1.0 + cleanDur : null);
        }
        var cmp = CleanupLoadRunner.BuildComparison([MakeSyntheticRun(1, false, 0, 20, 0), MakeSyntheticRun(2, true, 1.0, 20, 200), MakeSyntheticRun(3, true, 9.0, 20, 0), MakeSyntheticRun(4, false, 0, 20, 0)], CreateFastFakeOptions() with { MeasuredDuration = TimeSpan.FromSeconds(10) }, AdvisoryThresholds.Default);
        Assert.IsTrue(cmp.TooFewToSay); Assert.AreEqual(20.0, cmp.WithMatchedRowsPerSecond.Median, 0.5);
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
    [DataRow("Server=.;Database=NimBusOutboxCleanupLoad;")]
    [DataRow("Server=.\\SQLEXPRESS;Database=NimBusOutboxCleanupLoad;")]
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
        AssertRed(f => f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { ParkedAtUtc = DateTime.UtcNow }, "immutable fields");
        AssertRed(f => f.LiveSnapshots["live-1"] = f.LiveSnapshots["live-1"] with { TraceParent = "00-tampered" }, "immutable fields");
        AssertRed(f => f.LiveSnapshots["live-1"] = f.LiveSnapshots["live-1"] with { TraceState = "tampered=1" }, "immutable fields");
        AssertRed(f => f.LiveSnapshots["live-1"] = f.LiveSnapshots["live-1"] with { SequenceNumber = 99 }, "SequenceNumber");
        AssertRed(f => f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { SequenceNumber = null }, "SequenceNumber");
        AssertRed(f => f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { SequenceNumber = 2 }, "SequenceNumber");
        AssertRed(f => { f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { SequenceNumber = 4 }; f.LiveSnapshots["live-3"] = f.LiveSnapshots["live-3"] with { SequenceNumber = 3 }; }, "out of store order");
        AssertRed(f => f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { SequenceNumber = 10 }, "out of store order");
        AssertRed(f => f.LiveSnapshots["live-2"] = f.LiveSnapshots["live-2"] with { DispatchedAtUtc = DateTime.UtcNow }, "without send+confirm");
        AssertRed(f => f.LiveSnapshots["live-1"] = f.LiveSnapshots["live-1"] with { LeaseUntilUtc = DateTime.UtcNow.AddMinutes(5) }, "LeaseUntilUtc");
        AssertRed(f => f.SentIds.Add("live-2"), "not confirmed");
        AssertRed(f => f.OverlapConfirmed = 0, "Point 4 not proven", requireOverlap: true);

        var noOverlapLoad = DirectFixture.CreateClean();
        noOverlapLoad.OverlapStored = 0;
        var loadRes = noOverlapLoad.RunVerify(requireOverlap: false);
        Assert.IsTrue(loadRes.Passed); Assert.IsFalse(loadRes.Point4Proven);
        var w = new CleanupLoadRunner.ArmEventLog().BuildWindow("steady-window", 0, 1);
        var noOvReport = new CleanupLoadReport(CleanupLoadRunner.CreateEnvironmentMetadata("fake", "Fake", null, "in-mem"), CreateFastFakeOptions(), AdvisoryThresholds.Default, [new ArmResult(1, 1, true, 1, 1, false, w, null, null, null, null, loadRes, null)], new ComparisonSummary(new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), new(0, 0, 0, 0, 0), null, null, true, []), RunOutcome.Passed, [], []);
        StringAssert.Contains(noOvReport.FormatText(), "Outcome: PASSED | Point 4: NOT PROVEN", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Harness_runs_abba_arms_with_overlap_observer_symmetry_and_unavailable_dmv_reporting()
    {
        await using var backend = new FakeCleanupLoadBackend(deterministicOverlap: true, unavailableDmvs: true);
        var report = await CleanupLoadRunner.RunAsync(backend, CreateFastFakeOptions(oldRows: 30, purgeBatchSize: 10), requireConcurrentOverlap: true, minWarmupSends: 2, minSteadySends: 2);
        Assert.AreEqual(RunOutcome.Passed, report.Outcome, string.Join(" | ", report.Failures.Concat(report.InvalidReasons)));
        CollectionAssert.AreEqual(new[] { false, true, true, false }, report.Arms.Select(a => a.CleanupEnabled).ToArray());
        Assert.AreEqual(4, backend.PreparedArmCount); Assert.AreEqual(4, backend.ObserverStartedCount); Assert.AreEqual(4, backend.ObserverStoppedCount);
        foreach (var arm in report.Arms)
        {
            Assert.IsTrue(arm.Verification!.Passed, string.Join(" | ", arm.Verification.Failures));
            Assert.AreEqual(16, arm.Verification.SurvivorsChecked); Assert.IsTrue(arm.SteadyWindow.RowsSent >= 2);
            if (arm.CleanupEnabled)
            {
                Assert.IsNotNull(arm.Cleanup); Assert.IsNotNull(arm.DuringCleanup); Assert.IsTrue(arm.Verification.Point4Proven);
                Assert.AreEqual(32, arm.Cleanup.RowsDeleted); Assert.AreEqual(4, arm.Cleanup.Observation.BatchCount);
                Assert.AreEqual(0, arm.Verification.OldSentinelsRemaining); Assert.AreEqual(0L, arm.Verification.BulkOldRowsRemaining);
                Assert.IsNull(arm.ObserverData!.PeakLockCount); Assert.IsNull(arm.ObserverData.TableLockEscalationObserved); Assert.IsNull(arm.ObserverData.PeakLogSpaceUsedBytes);
            }
            else { Assert.IsNull(arm.Cleanup); Assert.AreEqual(2, arm.Verification.OldSentinelsRemaining); Assert.AreEqual(30L, arm.Verification.BulkOldRowsRemaining); }
        }
        var text = report.FormatText();
        StringAssert.Contains(text, "Outcome: PASSED | Point 4: PROVEN", StringComparison.Ordinal);
        StringAssert.Contains(text, "unknownLat=", StringComparison.Ordinal);
        StringAssert.Contains(text, "Sampler note: DMV polling sleeps 25 ms after each query", StringComparison.Ordinal);
        StringAssert.Contains(text, "Advisory cost marks", StringComparison.Ordinal);
        StringAssert.Contains(text, "Cleanup errors: 0 | Cleanup deadlocks: 0", StringComparison.Ordinal);
        StringAssert.Contains(text, "log space in use, highest seen=not available", StringComparison.Ordinal);
        StringAssert.Contains(text, "tableLockEscalation=not available", StringComparison.Ordinal);
        StringAssert.Contains(text, "too few to say", StringComparison.Ordinal);
        Assert.IsFalse(text.Contains("--", StringComparison.Ordinal), "Delta formatting must never produce double-minus.");
        StringAssert.Contains(CleanupLoadOptions.SerializeReport(report), "\"Outcome\": 0", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Harness_reports_partial_table_deletes_on_cleanup_error_and_marks_stale_or_hung_runs_invalid()
    {
        await using (var errBackend = new FakeCleanupLoadBackend(throwAfterFirstBatch: new InvalidOperationException("purge boom")))
        {
            var report = await CleanupLoadRunner.RunAsync(errBackend, CreateFastFakeOptions(25, 10), minSteadySends: 1);
            Assert.AreEqual(RunOutcome.Failed, report.Outcome);
            var w = report.Arms.First(a => a.CleanupEnabled);
            Assert.AreEqual(1, w.Cleanup!.CleanupErrors); Assert.AreEqual(0, w.Cleanup.CleanupDeadlocks); Assert.AreEqual(10, w.Cleanup.RowsDeleted);
            Assert.IsTrue(w.Cleanup.CountObservedFromTableAfterError); Assert.IsNull(w.Cleanup.RowsPerSecond); Assert.AreEqual(0, w.SteadyWindow.SendErrors);
            Assert.IsTrue(w.Cleanup.EndedTooSoonToIsolate); StringAssert.Contains(report.FormatText(), "WARNING: cleanup ended too soon", StringComparison.Ordinal);
        }
        await using (var stale = new FakeCleanupLoadBackend(boundaryAgeOffset: TimeSpan.FromSeconds(35))) { var r = await CleanupLoadRunner.RunAsync(stale, CreateFastFakeOptions(10, 10)); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(r.InvalidReasons.Any(x => x.Contains("Boundary sentinels were stamped", StringComparison.Ordinal))); }
        await using (var hung = new FakeCleanupLoadBackend(hangClaim: true)) { var r = await CleanupLoadRunner.RunAsync(hung, CreateFastFakeOptions(10, 10) with { ShutdownTimeout = TimeSpan.FromMilliseconds(150) }); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(hung.UnsafeToDrop); Assert.IsTrue(r.InvalidReasons.Any(x => x.Contains("dispatcher", StringComparison.Ordinal))); }
        await using (var limit = new FakeCleanupLoadBackend()) { var r = await CleanupLoadRunner.RunAsync(limit, CreateFastFakeOptions() with { MaxRunDuration = TimeSpan.FromMinutes(30) }); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.AreEqual(0, limit.PreparedArmCount); }
        using (var midLimit = new CancellationTokenSource()) await using (var exp = new FakeCleanupLoadBackend(onObserverStart: () => midLimit.Cancel())) { var r = await CleanupLoadRunner.RunAsync(exp, CreateFastFakeOptions() with { MeasuredDuration = TimeSpan.FromSeconds(30) }, runLimitOverride: midLimit); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(exp.UnsafeToDrop); Assert.IsNull(r.Arms.Single().Verification); }
        await using (var samplerTimeout = new FakeCleanupLoadBackend(firstObserverStopTimesOut: true)) { var r = await CleanupLoadRunner.RunAsync(samplerTimeout, CreateFastFakeOptions(10, 10)); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(samplerTimeout.UnsafeToDrop); Assert.AreEqual(1, samplerTimeout.ObserverStoppedCount); Assert.IsNull(r.Arms.Single().Verification); }
        await using (var hardCancelOnly = new FakeCleanupLoadBackend(hangClaimUntilHardCancel: true)) { var r = await CleanupLoadRunner.RunAsync(hardCancelOnly, CreateFastFakeOptions(10, 10) with { ShutdownTimeout = TimeSpan.FromMilliseconds(160) }); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(hardCancelOnly.UnsafeToDrop); Assert.IsNull(r.Arms.Single().Verification); }
        using (var lateLimit = new CancellationTokenSource()) await using (var lateExp = new FakeCleanupLoadBackend(deterministicOverlap: true, onCountWithPrefix: () => lateLimit.Cancel())) { var opts = CreateFastFakeOptions(10, 10); var r = await CleanupLoadRunner.RunSingleArmForShortCheckAsync(lateExp, await lateExp.InitializeAsync(opts, CancellationToken.None), opts, runLimitOverride: lateLimit); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(lateExp.UnsafeToDrop); Assert.IsNull(r.Arms.Single().Verification); }
        await using (var errUnclean = new FakeCleanupLoadBackend(throwAfterFirstBatch: new InvalidOperationException("purge boom"), hangClaimUntilHardCancel: true)) { var opts = CreateFastFakeOptions(25, 10) with { ShutdownTimeout = TimeSpan.FromMilliseconds(160) }; var r = await CleanupLoadRunner.RunSingleArmForShortCheckAsync(errUnclean, await errUnclean.InitializeAsync(opts, CancellationToken.None), opts); Assert.AreEqual(RunOutcome.Invalid, r.Outcome); Assert.IsTrue(errUnclean.UnsafeToDrop); Assert.IsNull(r.Arms.Single().Cleanup!.RowsDeleted); Assert.IsFalse(r.Arms.Single().Cleanup!.CountObservedFromTableAfterError); var errText = r.FormatText(); StringAssert.Contains(errText, "deleted=not available", StringComparison.Ordinal); Assert.IsFalse(errText.Contains("observed from table after error", StringComparison.Ordinal)); }
    }

    internal static CleanupLoadOptions CreateFastFakeOptions(int oldRows = 20, int purgeBatchSize = 10) =>
        new(oldRows, 1, TimeSpan.Zero, TimeSpan.Zero, purgeBatchSize, TimeSpan.FromHours(24), TimeSpan.Zero, TimeSpan.FromMilliseconds(2), 2, 10, 4, false, null, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5));

    private sealed class DirectFixture
    {
        public SentinelSet Sentinels { get; init; } = null!;
        public Dictionary<string, OutboxRowSnapshot> Before { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> After { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> PostCleanupInFlight { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxRowSnapshot> RemainingOldSentinels { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OutboxMessage> StoredLive { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long?> PreCleanupLiveSeq { get; } = new(StringComparer.Ordinal);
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
                if (g != SentinelGroup.DispatchedJustOutsideLimit)
                    foreach (var id in ids)
                    {
                        var snap = g == SentinelGroup.SentNotConfirmed ? Snap(id, by: "inflight", lease: DateTime.UtcNow.AddMinutes(20)) : Snap(id);
                        f.Before[id] = snap;
                        if (g == SentinelGroup.SentNotConfirmed) { f.PostCleanupInFlight[id] = snap; f.After[id] = snap with { DispatchedAtUtc = DateTime.UtcNow, LeaseUntilUtc = null }; } else f.After[id] = snap;
                    }
            var live1 = CleanupLoadRunner.CreateOutboxMessage("live-1", "ls1", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var live2 = CleanupLoadRunner.CreateOutboxMessage("live-2", "ls2", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var live3 = CleanupLoadRunner.CreateOutboxMessage("live-3", "ls3", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            f.StoredLive["live-1"] = live1; f.StoredLive["live-2"] = live2; f.StoredLive["live-3"] = live3; f.PreCleanupLiveSeq["live-1"] = 2; f.SentIds.Add("live-1"); f.ConfirmedIds.Add("live-1");
            f.LiveSnapshots["live-1"] = new(live1.Id, live1.MessageId!, live1.To, live1.EventTypeId, live1.SessionId, live1.CorrelationId, live1.Payload, 0, null, live1.CreatedAtUtc, DateTime.UtcNow, null, null, 2, null, null, null, null, null, "arm");
            f.LiveSnapshots["live-2"] = new(live2.Id, live2.MessageId!, live2.To, live2.EventTypeId, live2.SessionId, live2.CorrelationId, live2.Payload, 0, null, live2.CreatedAtUtc, null, null, null, 3, null, null, null, null, null, null);
            f.LiveSnapshots["live-3"] = new(live3.Id, live3.MessageId!, live3.To, live3.EventTypeId, live3.SessionId, live3.CorrelationId, live3.Payload, 0, null, live3.CreatedAtUtc, null, null, null, 4, null, null, null, null, null, null);
            return f;
        }
        public SentinelVerificationResult RunVerify(bool requireOverlap = true) => CleanupLoadRunner.VerifyArm(true, requireOverlap, Sentinels, Before, After, PostCleanupInFlight, RemainingOldSentinels, RemainingBulkOld, ReturnedDeleted, (Sentinels.OldRowCount - RemainingBulkOld) + (2 - RemainingOldSentinels.Count), StoredLive, PreCleanupLiveSeq, [["live-1", "live-2", "live-3"]], SentIds, ConfirmedIds, LiveSnapshots, OverlapStored, OverlapConfirmed);
    }

    internal sealed class FakeCleanupLoadBackend(bool deterministicOverlap = false, bool unavailableDmvs = false, Exception? throwAfterFirstBatch = null, TimeSpan? boundaryAgeOffset = null, bool hangClaim = false, bool firstObserverStopTimesOut = false, bool hangClaimUntilHardCancel = false, Action? onObserverStart = null, Action? onCountWithPrefix = null) : ICleanupLoadBackend
    {
        private readonly TaskCompletionSource _releaseHang = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PreparedArmCount { get; private set; }
        public int ObserverStartedCount { get; private set; }
        public int ObserverStoppedCount { get; private set; }
        public bool UnsafeToDrop { get; private set; }
        public string TargetDescription => "fake-schema";
        public void MarkUnsafeToDrop(string reason) => UnsafeToDrop = true;
        public Task<EnvironmentMetadata> InitializeAsync(CleanupLoadOptions options, CancellationToken ct) => Task.FromResult(CleanupLoadRunner.CreateEnvironmentMetadata("fake-in-memory", "FakeSqlServer", null, "in-memory"));
        public ValueTask DisposeAsync() { _releaseHang.TrySetResult(); return ValueTask.CompletedTask; }

        public Task<ArmContext> PrepareArmAsync(int armIndex, CleanupLoadOptions options, Action<EventKind> recordRetriedDeadlock, CancellationToken ct)
        {
            PreparedArmCount++;
            var claimEntered = hangClaim || hangClaimUntilHardCancel ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var store = new FakeOutboxStore(options.PurgeBatchSize, throwAfterFirstBatch, hangClaim ? _releaseHang : null, hangClaimUntilHardCancel, claimEntered);
            var sentinels = store.SeedArm(armIndex, options);
            var stampedTicks = Stopwatch.GetTimestamp() - (long)((boundaryAgeOffset?.TotalSeconds ?? 0) * Stopwatch.Frequency);
            var observer = new FakeObserver(store, unavailableDmvs, firstObserverStopTimesOut, claimEntered, () => { ObserverStartedCount++; onObserverStart?.Invoke(); }, () => ObserverStoppedCount++);
            Func<Func<CancellationToken, Task>, Func<CancellationToken, Task<int?>>, CancellationToken, Task<int?>>? overlapHook = deterministicOverlap ? (ov, purge, token) => store.RunPurgeWithPauseAsync(ov, purge, token) : null;
            return Task.FromResult(new ArmContext(store, store, store, observer, sentinels, stampedTicks, (ids, _) => Task.FromResult(store.ReadSnapshots(ids)), (p, _) => { onCountWithPrefix?.Invoke(); return Task.FromResult(store.CountWithPrefix(p)); }, overlapHook));
        }

        private sealed class FakeObserver(FakeOutboxStore store, bool unavailableDmvs, bool firstStopTimesOut, TaskCompletionSource? waitClaimEntered, Action onStart, Action onStop) : IArmObserver
        {
            private int _stops;
            public async Task StartAsync(CancellationToken ct) { if (waitClaimEntered is not null) await waitClaimEntered.Task.WaitAsync(ct); onStart(); }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task<CleanupObservation> StopAsync(TimeSpan shutdownTimeout, CancellationToken ct)
            {
                onStop();
                if (firstStopTimesOut && Interlocked.Increment(ref _stops) == 1) throw new TimeoutException("Task 'sampler' did not stop within timeout.");
                var b = store.PurgeBatchDurationsMs.ToArray();
                return Task.FromResult(unavailableDmvs ? new CleanupObservation(b.Length, b, LoadStats.ComputePercentiles(b), null, null, null, null, null, null, null, null, ["DMV permissions denied (simulated)"]) : new CleanupObservation(b.Length, b, LoadStats.ComputePercentiles(b), 0, 0, 0, 0, false, 0, 0, 0, []));
            }
        }

        private sealed class FakeOutboxStore(int purgeBatchSize, Exception? throwAfterFirstBatch, TaskCompletionSource? hangGate, bool hangUntilHardCancel, TaskCompletionSource? claimEntered) : IOutbox, IOutboxClaiming, IOutboxCleanup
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
                        Add(SentinelGroup.DispatchedJustInsideLimit, $"inside-{i}", $"sentinel-inside-{i}", cutoff.AddMinutes(-5), disp: cutoff.AddSeconds(60));
                        Add(SentinelGroup.DispatchedJustOutsideLimit, $"outside-{i}", $"sentinel-outside-{i}", cutoff.AddMinutes(-10), disp: cutoff.AddSeconds(-60));
                    }
                    return new SentinelSet(map, oldPrefix, options.OldRowCount);
                }
            }

            public async Task<int?> RunPurgeWithPauseAsync(Func<CancellationToken, Task> overlap, Func<CancellationToken, Task<int?>> purge, CancellationToken ct)
            {
                _pausedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously); _pauseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var purgeTask = Task.Run(() => purge(ct), ct);
                try { if (await Task.WhenAny(_pausedSignal.Task, purgeTask) == _pausedSignal.Task) await overlap(ct); }
                finally { _pauseGate.TrySetResult(); }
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
                if (hangGate is not null && claimantId.StartsWith("load-arm-", StringComparison.Ordinal)) { claimEntered?.TrySetResult(); return WaitHungClaimAsync(); }
                if (hangUntilHardCancel && claimantId.StartsWith("load-arm-", StringComparison.Ordinal)) { claimEntered?.TrySetResult(); return WaitHardCancelClaimAsync(ct); }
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
            private async Task<IReadOnlyList<OutboxMessage>> WaitHungClaimAsync() { await hangGate!.Task; return []; }
            private static async Task<IReadOnlyList<OutboxMessage>> WaitHardCancelClaimAsync(CancellationToken ct) { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return []; }
            public Task<IReadOnlyCollection<string>> MarkClaimedAsDispatchedAsync(string claimantId, IEnumerable<string> ids, CancellationToken ct = default) { lock (_gate) { var now = DateTime.UtcNow; var c = new List<string>(); foreach (var id in ids) if (_rows.TryGetValue(id, out var r) && string.Equals(r.ClaimedBy, claimantId, StringComparison.Ordinal)) { _rows[id] = r with { DispatchedAtUtc = r.DispatchedAtUtc ?? now, LeaseUntilUtc = null }; c.Add(id); } return Task.FromResult<IReadOnlyCollection<string>>(c); } }
            public async Task<int> PurgeDispatchedAsync(TimeSpan olderThan, CancellationToken ct = default)
            {
                var (cutoff, total, batchNum) = (DateTime.UtcNow - olderThan, 0, 0);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (batchNum == 1 && throwAfterFirstBatch is not null) throw throwAfterFirstBatch;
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
