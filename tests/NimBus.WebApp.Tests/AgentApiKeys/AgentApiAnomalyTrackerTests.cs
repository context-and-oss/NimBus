#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Services.AgentApiKeys;

namespace NimBus.WebApp.Tests.AgentApiKeys;

[TestClass]
public class AgentApiAnomalyTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Below_warning_threshold_is_not_reported()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 2; i++)
            tracker.Record("key1", "enrichment-agent", "wrong-agent", AgentApiAnomalyReasons.AgentIdMismatch, 403);
        for (int i = 0; i < 9; i++)
            tracker.Record(null, null, null, AgentApiAnomalyReasons.UnknownKey, 401);
        for (int i = 0; i < 4; i++)
            tracker.Record("key2", "billing-agent", null, AgentApiAnomalyReasons.RateLimited, 429);

        var snapshot = tracker.GetSnapshot();
        Assert.AreEqual(5, snapshot.WindowMinutes);
        Assert.IsFalse(snapshot.HasCritical);
        Assert.AreEqual(0, snapshot.Anomalies.Count);
    }

    [TestMethod]
    [DataRow(AgentApiAnomalyReasons.AgentIdMismatch, 403)]
    [DataRow(AgentApiAnomalyReasons.RevokedKey, 401)]
    [DataRow(AgentApiAnomalyReasons.ExpiredKey, 401)]
    public void Deterministic_config_errors_warn_at_3_and_escalate_to_critical_at_15(string reason, int status)
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 3; i++)
            tracker.Record("k123", "enrichment-agent", reason == AgentApiAnomalyReasons.AgentIdMismatch ? "other-agent" : null, reason, status);

        var warn = tracker.GetSnapshot();
        Assert.IsFalse(warn.HasCritical);
        Assert.AreEqual(1, warn.Anomalies.Count);
        Assert.AreEqual(AgentApiAnomalySeverity.Warning, warn.Anomalies[0].Severity);
        Assert.AreEqual(3, warn.Anomalies[0].CountInWindow);

        for (int i = 0; i < 12; i++)
            tracker.Record("k123", "enrichment-agent", reason == AgentApiAnomalyReasons.AgentIdMismatch ? "other-agent" : null, reason, status);

        var crit = tracker.GetSnapshot();
        Assert.IsTrue(crit.HasCritical);
        Assert.AreEqual(AgentApiAnomalySeverity.Critical, crit.Anomalies[0].Severity);
        Assert.AreEqual(15, crit.Anomalies[0].CountInWindow);
        Assert.AreEqual(3.0, crit.Anomalies[0].RatePerMinute);
    }

    [TestMethod]
    public void Rate_limited_escalates_to_critical_at_5()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 5; i++)
            tracker.Record("k-rate", "enrichment-agent", null, AgentApiAnomalyReasons.RateLimited, 429);

        var snapshot = tracker.GetSnapshot();
        Assert.IsTrue(snapshot.HasCritical);
        Assert.AreEqual(1, snapshot.Anomalies.Count);
        Assert.AreEqual(AgentApiAnomalySeverity.Critical, snapshot.Anomalies[0].Severity);
        Assert.AreEqual(429, snapshot.Anomalies[0].HttpStatus);
    }

    [TestMethod]
    public void General_reasons_warn_at_10_and_escalate_to_critical_at_60()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 10; i++)
            tracker.Record(null, null, null, AgentApiAnomalyReasons.MalformedKey, 401);

        var warn = tracker.GetSnapshot();
        Assert.IsFalse(warn.HasCritical);
        Assert.AreEqual(AgentApiAnomalySeverity.Warning, warn.Anomalies.Single().Severity);

        for (int i = 0; i < 50; i++)
            tracker.Record(null, null, null, AgentApiAnomalyReasons.MalformedKey, 401);

        var crit = tracker.GetSnapshot();
        Assert.IsTrue(crit.HasCritical);
        Assert.AreEqual(AgentApiAnomalySeverity.Critical, crit.Anomalies.Single().Severity);
        Assert.AreEqual(12.0, crit.Anomalies.Single().RatePerMinute);
    }

    [TestMethod]
    public void Sliding_window_drops_buckets_older_than_5_minutes()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 8; i++)
            tracker.Record("k1", "enrichment-agent", null, AgentApiAnomalyReasons.UnknownKey, 401);

        time.Advance(TimeSpan.FromMinutes(3));
        for (int i = 0; i < 4; i++)
            tracker.Record("k1", "enrichment-agent", null, AgentApiAnomalyReasons.UnknownKey, 401);

        // At minute 3, window covers minutes [0..3] => 8 + 4 = 12 => warning.
        var active = tracker.GetSnapshot();
        Assert.AreEqual(1, active.Anomalies.Count);
        Assert.AreEqual(12, active.Anomalies[0].CountInWindow);
        Assert.AreEqual(Start, active.Anomalies[0].FirstSeenUtc);
        Assert.AreEqual(Start.AddMinutes(3), active.Anomalies[0].LastSeenUtc);

        // At minute 5, window covers minutes [1..5] => minute 0 expired, only 4 remain => below threshold.
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.AreEqual(0, tracker.GetSnapshot().Anomalies.Count);

        // At minute 8, everything expired.
        time.Advance(TimeSpan.FromMinutes(3));
        Assert.AreEqual(0, tracker.GetSnapshot().Anomalies.Count);
    }

    [TestMethod]
    public void Bounded_cardinality_evicts_lowest_activity_entries_and_preserves_top_offender()
    {
        var time = new FakeTimeProvider(Start);
        var opts = Options.Create(new AgentApiAnomalyOptions { MaxEntries = 4 });
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance, opts);

        // Heavy offender on key-hot
        for (int i = 0; i < 20; i++)
            tracker.Record("key-hot", "enrichment-agent", "wrong", AgentApiAnomalyReasons.AgentIdMismatch, 403);

        // Flood with 100 distinct low-activity keys
        for (int i = 0; i < 100; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            tracker.Record($"flood-{i}", $"agent-{i}", "x", AgentApiAnomalyReasons.AgentIdMismatch, 403);
        }

        var snapshot = tracker.GetSnapshot();
        Assert.IsTrue(snapshot.Anomalies.Count <= 4);
        Assert.AreEqual("key-hot", snapshot.Anomalies.Single().KeyId);
        Assert.AreEqual(20, snapshot.Anomalies.Single().CountInWindow);
    }

    [TestMethod]
    public void Claimed_agent_id_is_sanitized_and_truncated()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        var dirty = "  evil\r\nagent\t" + new string('a', 100);
        for (int i = 0; i < 3; i++)
            tracker.Record("k1", "enrichment-agent", dirty, AgentApiAnomalyReasons.AgentIdMismatch, 403);

        var entry = tracker.GetSnapshot().Anomalies.Single();
        Assert.IsNotNull(entry.ClaimedAgentId);
        Assert.IsFalse(entry.ClaimedAgentId.Contains('\r', StringComparison.Ordinal));
        Assert.IsFalse(entry.ClaimedAgentId.Contains('\n', StringComparison.Ordinal));
        Assert.IsFalse(entry.ClaimedAgentId.Contains('\t', StringComparison.Ordinal));
        Assert.AreEqual(64, entry.ClaimedAgentId.Length);
        StringAssert.StartsWith(entry.ClaimedAgentId, @"evil\u000D\u000Aagent\u0009aaa", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_trailing_newline_in_an_agent_id_stays_visible()
    {
        // Regression: a key stored as "enrichment-agent\n" was refused for X-Agent-Id
        // "enrichment-agent", and stripping the newline showed the mismatch as "x ≠ x".
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 3; i++)
            tracker.Record("k1", "enrichment-agent\n", "enrichment-agent", AgentApiAnomalyReasons.AgentIdMismatch, 403);

        var entry = tracker.GetSnapshot().Anomalies.Single();
        Assert.AreEqual(@"enrichment-agent\u000A", entry.AgentId);
        Assert.AreEqual("enrichment-agent", entry.ClaimedAgentId);
    }

    [TestMethod]
    public void Truncation_never_splits_an_escape()
    {
        var time = new FakeTimeProvider(Start);
        var opts = Options.Create(new AgentApiAnomalyOptions { MaxClaimedAgentIdLength = 10 });
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance, opts);

        for (int i = 0; i < 3; i++)
            tracker.Record("k1", "enrichment-agent", "abcdef\nxyz", AgentApiAnomalyReasons.AgentIdMismatch, 403);

        Assert.AreEqual("abcdef", tracker.GetSnapshot().Anomalies.Single().ClaimedAgentId);
    }

    [TestMethod]
    public void Empty_receives_ignore_normal_long_polling_and_flag_tight_spin_loops()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        // Normal healthy 5-second long polling: 12 empty polls/min for 5 minutes (60 total) must NOT alert.
        for (int minute = 0; minute < 5; minute++)
        {
            for (int poll = 0; poll < 12; poll++)
            {
                tracker.RecordEmptyReceive("healthy-key", "healthy-agent", waitSeconds: 5);
                time.Advance(TimeSpan.FromSeconds(5));
            }
        }

        Assert.AreEqual(0, tracker.GetSnapshot().Anomalies.Count, "Normal 5s long-polling must never trigger rapid_empty_polls.");

        // Tight waitSeconds=0 spin loop: 10 empty polls -> warning, 60 -> critical.
        for (int i = 0; i < 10; i++)
            tracker.RecordEmptyReceive("spin-key", "spin-agent", waitSeconds: 0);

        var warn = tracker.GetSnapshot();
        Assert.AreEqual(1, warn.Anomalies.Count);
        Assert.AreEqual("spin-key", warn.Anomalies[0].KeyId);
        Assert.AreEqual(AgentApiAnomalyReasons.RapidEmptyPolls, warn.Anomalies[0].Reason);
        Assert.AreEqual(204, warn.Anomalies[0].HttpStatus);
        Assert.AreEqual(AgentApiAnomalySeverity.Warning, warn.Anomalies[0].Severity);

        // High-frequency multi-worker empty polls (> 30/min even with waitSeconds=5) also trigger.
        for (int i = 0; i < 45; i++)
            tracker.RecordEmptyReceive("burst-key", "burst-agent", waitSeconds: 5);

        var burst = tracker.GetSnapshot().Anomalies.Single(a => a.KeyId == "burst-key");
        Assert.AreEqual(AgentApiAnomalyReasons.RapidEmptyPolls, burst.Reason);
        Assert.AreEqual(15, burst.CountInWindow); // 45 - 30 excess polls recorded
    }

    [TestMethod]
    public void Emits_otel_counter_and_rate_limits_warning_logs_to_once_per_window()
    {
        var time = new FakeTimeProvider(Start);
        var logger = new CountingWarningLogger();
        var tracker = new AgentApiAnomalyTracker(time, logger);

        long observedMetricHits = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentApiAnomalyTelemetry.Name && instrument.Name == "nimbus.agent_api.anomalies")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => observedMetricHits += measurement);
        listener.Start();

        // First 2 hits: below threshold -> no log, no counter increment.
        tracker.Record("k-log", "enrichment-agent", "wrong", AgentApiAnomalyReasons.AgentIdMismatch, 403);
        tracker.Record("k-log", "enrichment-agent", "wrong", AgentApiAnomalyReasons.AgentIdMismatch, 403);
        Assert.AreEqual(0, logger.WarningCount);
        Assert.AreEqual(0, observedMetricHits);

        // Hits 3..20 within same 5-minute window: counter increments 18 times, warning logged only ONCE.
        for (int i = 0; i < 18; i++)
            tracker.Record("k-log", "enrichment-agent", "wrong", AgentApiAnomalyReasons.AgentIdMismatch, 403);

        Assert.AreEqual(1, logger.WarningCount, "Warning log must be rate-limited to once per (key, reason) per 5 minutes.");
        Assert.AreEqual(18, observedMetricHits);

        // Advance 4 minutes: still within 5-minute log cooldown.
        time.Advance(TimeSpan.FromMinutes(4));
        tracker.Record("k-log", "enrichment-agent", "wrong", AgentApiAnomalyReasons.AgentIdMismatch, 403);
        Assert.AreEqual(1, logger.WarningCount);

        // Advance 1 more minute (5 minutes elapsed since first warning): logs once more.
        time.Advance(TimeSpan.FromMinutes(1));
        for (int i = 0; i < 3; i++)
            tracker.Record("k-log", "enrichment-agent", "wrong", AgentApiAnomalyReasons.AgentIdMismatch, 403);
        Assert.AreEqual(2, logger.WarningCount);
    }

    [TestMethod]
    public void Snapshot_sorts_critical_before_warning_and_higher_count_first()
    {
        var time = new FakeTimeProvider(Start);
        var tracker = new AgentApiAnomalyTracker(time, NullLogger<AgentApiAnomalyTracker>.Instance);

        for (int i = 0; i < 4; i++)
            tracker.Record("k-warn", "warn-agent", null, AgentApiAnomalyReasons.RevokedKey, 401);
        for (int i = 0; i < 16; i++)
            tracker.Record("k-crit-low", "crit-low-agent", null, AgentApiAnomalyReasons.RevokedKey, 401);
        for (int i = 0; i < 30; i++)
            tracker.Record("k-crit-high", "crit-high-agent", null, AgentApiAnomalyReasons.ExpiredKey, 401);

        var ids = tracker.GetSnapshot().Anomalies.Select(a => a.KeyId).ToArray();
        CollectionAssert.AreEqual(new[] { "k-crit-high", "k-crit-low", "k-warn" }, ids);
    }

    private sealed class CountingWarningLogger : ILogger<AgentApiAnomalyTracker>
    {
        public int WarningCount { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                WarningCount++;
        }
    }
}
