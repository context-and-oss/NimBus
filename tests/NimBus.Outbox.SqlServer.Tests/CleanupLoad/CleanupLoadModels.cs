#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

internal sealed record CleanupLoadOptions(
    int OldRowCount, int Rounds, TimeSpan ArmDuration, TimeSpan WarmupDuration,
    int PurgeBatchSize, TimeSpan RetentionPeriod, TimeSpan SenderLatency,
    TimeSpan ProduceInterval, int ProduceBatchSize, int DispatchBatchSize,
    int SessionCount, bool AllowAzure, string? JsonOutputPath)
{
    private const string Prefix = "NIMBUS_OUTBOX_CLEANUP_LOAD_";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static CleanupLoadOptions FromEnvironment() => new(
        ReadInt("ROWS", 200_000, 0), ReadInt("ROUNDS", 1, 1),
        TimeSpan.FromSeconds(ReadInt("ARM_SECONDS", 12, 1)), TimeSpan.FromSeconds(ReadInt("WARMUP_SECONDS", 2, 0)),
        ReadInt("PURGE_BATCH", 1_000, 1), TimeSpan.FromHours(ReadInt("RETENTION_HOURS", 24, 1)),
        TimeSpan.FromMilliseconds(ReadInt("SENDER_MS", 5, 0)), TimeSpan.FromMilliseconds(ReadInt("PRODUCE_INTERVAL_MS", 50, 1)),
        ReadInt("PRODUCE_BATCH", 5, 1), ReadInt("DISPATCH_BATCH", 100, 1), ReadInt("SESSIONS", 16, 1),
        IsTruthy(Environment.GetEnvironmentVariable(Prefix + "ALLOW_AZURE")),
        NullIfBlank(Environment.GetEnvironmentVariable(Prefix + "JSON_PATH")));

    public static bool IsLiveLoadEnabled() => IsTruthy(Environment.GetEnvironmentVariable("NIMBUS_OUTBOX_CLEANUP_LOAD"));
    public static bool IsTruthy(string? v) => string.Equals(v?.Trim(), "1", StringComparison.Ordinal) || string.Equals(v?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    public static string SerializeReport(CleanupLoadReport report) => JsonSerializer.Serialize(report, JsonOptions);
    private static int ReadInt(string suffix, int fallback, int min) =>
        int.TryParse(Environment.GetEnvironmentVariable(Prefix + suffix), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min ? n : fallback;
    private static string? NullIfBlank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}

internal static class CleanupLoadGuard
{
    private static readonly string[] AzureSuffixes =
    [
        ".database.windows.net", ".database.secure.windows.net", ".database.usgovcloudapi.net",
        ".database.chinacloudapi.cn", ".database.cloudapi.de", ".sql.azuresynapse.net",
    ];

    public static void EnsureSafeTarget(string connectionString, bool allowAzure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException ex) { throw new InvalidOperationException($"Unparseable SQL Server connection string: {ex.Message}", ex); }
        CheckEndpoint(builder.DataSource, "DataSource", required: true, allowAzure);
        CheckEndpoint(builder.FailoverPartner, "FailoverPartner", required: false, allowAzure);
    }

    private static void CheckEndpoint(string? raw, string label, bool required, bool allowAzure)
    {
        if (string.IsNullOrWhiteSpace(raw)) { if (required) throw new InvalidOperationException($"SQL Server {label} is missing or empty."); return; }
        var host = ExtractHost(raw);
        if (string.IsNullOrWhiteSpace(host) || host.IndexOfAny([' ', '\t', ';', '\r', '\n']) >= 0)
            throw new InvalidOperationException($"Unparseable SQL Server {label} host '{raw}'.");
        if (!allowAzure && AzureSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Refusing to run against Azure SQL {label} host '{host}'. Set NIMBUS_OUTBOX_CLEANUP_LOAD_ALLOW_AZURE=1 only for a dedicated disposable test database.");
    }

    public static string ExtractHost(string dataSource)
    {
        var span = dataSource.Trim();
        var colon = span.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && (span[..colon].Equals("tcp", StringComparison.OrdinalIgnoreCase) || span[..colon].Equals("np", StringComparison.OrdinalIgnoreCase) || span[..colon].Equals("lpc", StringComparison.OrdinalIgnoreCase)))
            span = span[(colon + 1)..].TrimStart();
        var comma = span.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0) span = span[..comma];
        var slash = span.IndexOf('\\', StringComparison.Ordinal);
        if (slash >= 0) span = span[..slash];
        return span.Trim().TrimEnd('.');
    }
}

public enum SentinelGroup { NotSent, ClaimedLiveLease, ClaimedExpiredLease, Parked, WaitingForRetry, SentNotConfirmed, DispatchedRecent, DispatchedJustInsideLimit, DispatchedJustOutsideLimit }

internal sealed record OutboxRowSnapshot(
    string Id, string MessageId, string? To, string? EventTypeId, string? SessionId, string? CorrelationId,
    string Payload, int EnqueueDelayMinutes, DateTime? ScheduledEnqueueTimeUtc, DateTime CreatedAtUtc,
    DateTime? DispatchedAtUtc, string? TraceParent, string? TraceState, long? SequenceNumber,
    int? AttemptCount, DateTime? NextAttemptAtUtc, string? LastError, DateTime? ParkedAtUtc, DateTime? LeaseUntilUtc, string? ClaimedBy);

internal sealed record SentinelSet(IReadOnlyDictionary<SentinelGroup, IReadOnlyList<string>> IdsByGroup, string OldRowPrefix, int OldRowCount);
internal sealed record SentinelVerificationResult(bool Passed, IReadOnlyList<string> Failures, int SurvivorsChecked, int OldSentinelsRemaining, long BulkOldRowsRemaining, int ExpectedDeleted, int? ReturnedDeleted, int ConcurrentStoredChecked, int ConcurrentConfirmedChecked, bool Point4Proven);
internal sealed record LatencyPercentiles(double P50Ms, double P95Ms, double P99Ms, double MaxMs, int Count);
internal sealed record MedianSpread(double Median, double Min, double Max, double Iqr, int Samples);
internal sealed record WindowSendMetrics(string WindowName, double DurationSeconds, int RowsSent, double RowsPerSecond, LatencyPercentiles StoreToSentMs, LatencyPercentiles ClaimMs, LatencyPercentiles ConfirmMs, LatencyPercentiles InsertMs, int SendErrors, int SendDeadlocks, int RetriedDeadlocks, int EmptyClaims, int DispatchFailuresRecorded, int FailedSends, int RepeatedSends);
internal sealed record CleanupObservation(int BatchCount, IReadOnlyList<double> BatchDurationsMs, LatencyPercentiles BatchDurationPercentiles, long? IndexLockPromotions, long? RowLockWaitMs, long? PageLockWaitMs, int? PeakLockCount, bool? TableLockEscalationObserved, int? BlockedWaitSamples, long? MaxObservedWaitMs, long? PeakLogSpaceUsedBytes, IReadOnlyList<string> Notes);
internal sealed record CleanupPhaseMetrics(double TotalDurationMs, int RowsDeleted, double RowsPerSecond, int CleanupErrors, int CleanupDeadlocks, int CleanupRetriedDeadlocks, string? CleanupErrorDetail, bool EndedTooSoonToIsolate, CleanupObservation Observation);
internal sealed record ArmResult(int ArmIndex, int Round, bool CleanupEnabled, double ArmDurationSeconds, bool ExtendedForCleanup, WindowSendMetrics FullArm, WindowSendMetrics SteadyWindow, WindowSendMetrics? DuringCleanup, WindowSendMetrics? AfterCleanup, CleanupPhaseMetrics? Cleanup, CleanupObservation ObserverData, SentinelVerificationResult Verification);
internal sealed record AdvisoryThresholds(double MaxThroughputDropPercent, double MaxP99LatencyMultiplier, long MaxObservedBlockingWaitMs) { public static AdvisoryThresholds Default { get; } = new(25.0, 2.0, 100); }
internal sealed record ComparisonSummary(MedianSpread WithoutMatchedRowsPerSecond, MedianSpread WithoutSteadyRowsPerSecond, MedianSpread WithDuringCleanupRowsPerSecond, MedianSpread WithAfterCleanupRowsPerSecond, MedianSpread WithoutMatchedP99Ms, MedianSpread WithDuringCleanupP99Ms, double? DuringCleanupThroughputDropPercent, double? DuringCleanupP99Multiplier, bool TooFewToSay, IReadOnlyList<string> AdvisoryMarksTriggered);
internal sealed record EnvironmentMetadata(string Mode, string MachineName, string OsDescription, string DotNetVersion, string ServerVersion, bool? ReadCommittedSnapshotOn, string TargetScope, DateTimeOffset StartedAtUtc);

internal sealed record CleanupLoadReport(EnvironmentMetadata Environment, CleanupLoadOptions Settings, AdvisoryThresholds AdvisoryThresholds, IReadOnlyList<ArmResult> Arms, ComparisonSummary Comparison, bool CorrectnessPassed, IReadOnlyList<string> CorrectnessFailures)
{
    public string FormatText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Outbox Cleanup Load Report ===");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Mode: {Environment.Mode} | Started: {Environment.StartedAtUtc:O} | Machine: {Environment.MachineName} ({Environment.OsDescription}, {Environment.DotNetVersion})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Server: {Environment.ServerVersion} | Scope: {Environment.TargetScope} | READ_COMMITTED_SNAPSHOT: {(Environment.ReadCommittedSnapshotOn.HasValue ? (Environment.ReadCommittedSnapshotOn.Value ? "ON" : "OFF") : "not available")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Settings: oldRows={Settings.OldRowCount}, rounds={Settings.Rounds} (ABBA={Settings.Rounds * 4} arms), arm={Settings.ArmDuration.TotalSeconds:F1}s, warmup={Settings.WarmupDuration.TotalSeconds:F1}s, purgeBatch={Settings.PurgeBatchSize}, senderMs={Settings.SenderLatency.TotalMilliseconds:F0}, retentionH={Settings.RetentionPeriod.TotalHours:F0}");
        sb.AppendLine("Scope note: calls IOutboxCleanup.PurgeDispatchedAsync once per cleanup arm (timer, options and error handling are not tested here).");
        sb.AppendLine("Sampler note: lock and wait polling runs every 25 ms; locks or waits shorter than 25 ms can be missed by polling.");
        foreach (var arm in Arms)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"\nArm #{arm.ArmIndex} (round {arm.Round}, {(arm.CleanupEnabled ? "WITH" : "WITHOUT")} cleanup, {arm.ArmDurationSeconds:F2}s{(arm.ExtendedForCleanup ? ", extended" : "")}):");
            AppendWindow(sb, arm.SteadyWindow);
            if (arm.DuringCleanup is not null) AppendWindow(sb, arm.DuringCleanup);
            if (arm.AfterCleanup is not null) AppendWindow(sb, arm.AfterCleanup);
            if (arm.Cleanup is { } c)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Cleanup: deleted={c.RowsDeleted} in {c.TotalDurationMs:F1} ms ({c.RowsPerSecond:F0} rows/s), batches={c.Observation.BatchCount} (p50/p95/max={c.Observation.BatchDurationPercentiles.P50Ms:F1}/{c.Observation.BatchDurationPercentiles.P95Ms:F1}/{c.Observation.BatchDurationPercentiles.MaxMs:F1} ms)");
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Cleanup errors: {c.CleanupErrors} | Cleanup deadlocks: {c.CleanupDeadlocks} (retried: {c.CleanupRetriedDeadlocks}){(c.CleanupErrorDetail is null ? "" : $" ({c.CleanupErrorDetail})")}");
                if (c.EndedTooSoonToIsolate) sb.AppendLine("  WARNING: cleanup ended too soon to isolate steady-state during-cleanup sending cost reliably.");
            }

            var o = arm.ObserverData;
            sb.AppendLine(CultureInfo.InvariantCulture, $"  Observer: grantedCleanupLocksPeak={Opt(o.PeakLockCount)}, tableLockEscalation={Opt(o.TableLockEscalationObserved)}, indexLockPromotions={Opt(o.IndexLockPromotions)}, rowWaitMs={Opt(o.RowLockWaitMs)}, pageWaitMs={Opt(o.PageLockWaitMs)}, cleanupBlockedSamples={Opt(o.BlockedWaitSamples)} (maxWaitMs={Opt(o.MaxObservedWaitMs)}), log space in use, highest seen={Opt(o.PeakLogSpaceUsedBytes)} bytes");
            foreach (var note in o.Notes) sb.AppendLine(CultureInfo.InvariantCulture, $"  Observer note: {note}");
            var v = arm.Verification;
            sb.AppendLine(CultureInfo.InvariantCulture, $"  Correctness: {(v.Passed ? "PASS" : "FAIL")} (survivors={v.SurvivorsChecked}, oldLeft={v.OldSentinelsRemaining}+{v.BulkOldRowsRemaining}, returned={Opt(v.ReturnedDeleted)}/{v.ExpectedDeleted}, overlap={v.ConcurrentStoredChecked}/{v.ConcurrentConfirmedChecked}, point4Proven={v.Point4Proven})");
            if (arm.CleanupEnabled && !v.Point4Proven) sb.AppendLine("  Point 4 note: NOT proven in this arm (0 concurrent inserts and/or 0 confirmations overlapped cleanup).");
        }

        sb.AppendLine("\nSummary (median [min..max], IQR):");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  WITHOUT matched rows/s: {Fmt(Comparison.WithoutMatchedRowsPerSecond)} | steady: {Fmt(Comparison.WithoutSteadyRowsPerSecond)} | WITH during: {Fmt(Comparison.WithDuringCleanupRowsPerSecond)} | after: {Fmt(Comparison.WithAfterCleanupRowsPerSecond)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  WITHOUT matched p99 ms: {Fmt(Comparison.WithoutMatchedP99Ms)} | WITH during p99 ms: {Fmt(Comparison.WithDuringCleanupP99Ms)}");
        sb.AppendLine(Comparison.TooFewToSay || !Comparison.DuringCleanupThroughputDropPercent.HasValue ? "  During-cleanup delta: too few to say" : string.Create(CultureInfo.InvariantCulture, $"  During-cleanup delta: -{Comparison.DuringCleanupThroughputDropPercent.Value:F1}% throughput | {Comparison.DuringCleanupP99Multiplier:F2}x p99"));
        sb.AppendLine(CultureInfo.InvariantCulture, $"Advisory cost marks (reported only, never fail): throughput drop > {AdvisoryThresholds.MaxThroughputDropPercent:F0}%, p99 > {AdvisoryThresholds.MaxP99LatencyMultiplier:F1}x, blocking wait > {AdvisoryThresholds.MaxObservedBlockingWaitMs} ms, any table lock escalation, or any error/deadlock/duplicate.");
        sb.AppendLine(Comparison.AdvisoryMarksTriggered.Count == 0 ? "  Advisory marks triggered: none" : $"  Advisory marks triggered: {string.Join("; ", Comparison.AdvisoryMarksTriggered)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Overall correctness: {(CorrectnessPassed ? "PASS" : "FAIL")}");
        foreach (var f in CorrectnessFailures) sb.AppendLine(CultureInfo.InvariantCulture, $"  FAILURE: {f}");
        return sb.ToString();
    }

    private static void AppendWindow(StringBuilder sb, WindowSendMetrics w) => sb.AppendLine(CultureInfo.InvariantCulture, $"  [{w.WindowName}] {w.RowsSent} rows in {w.DurationSeconds:F2}s ({w.RowsPerSecond:F1} rows/s) | store->sent p50/p95/p99={w.StoreToSentMs.P50Ms:F1}/{w.StoreToSentMs.P95Ms:F1}/{w.StoreToSentMs.P99Ms:F1} ms | claim/confirm/insert p50={w.ClaimMs.P50Ms:F1}/{w.ConfirmMs.P50Ms:F1}/{w.InsertMs.P50Ms:F1} ms | err={w.SendErrors}, dl={w.SendDeadlocks}(retried={w.RetriedDeadlocks}), emptyClaims={w.EmptyClaims}, dispFail={w.DispatchFailuresRecorded}, failSend={w.FailedSends}, repeat={w.RepeatedSends}");
    private static string Opt<T>(T? v) where T : struct => v.HasValue ? Convert.ToString(v.Value, CultureInfo.InvariantCulture)! : "not available";
    private static string Fmt(MedianSpread s) => s.Samples == 0 ? "too few to say" : string.Create(CultureInfo.InvariantCulture, $"{s.Median:F1} [{s.Min:F1}..{s.Max:F1}], IQR={s.Iqr:F1} (n={s.Samples})");
}

internal static class LoadStats
{
    public static LatencyPercentiles ComputePercentiles(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return new LatencyPercentiles(0, 0, 0, 0, 0);
        var sorted = values.OrderBy(static v => v).ToArray();
        return new LatencyPercentiles(Percentile(sorted, 0.50), Percentile(sorted, 0.95), Percentile(sorted, 0.99), sorted[^1], sorted.Length);
    }

    public static MedianSpread ComputeMedianSpread(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return new MedianSpread(0, 0, 0, 0, 0);
        var sorted = values.OrderBy(static v => v).ToArray();
        return new MedianSpread(Percentile(sorted, 0.50), sorted[0], sorted[^1], Percentile(sorted, 0.75) - Percentile(sorted, 0.25), sorted.Length);
    }

    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var rank = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return lo == hi ? sorted[lo] : sorted[lo] + ((sorted[hi] - sorted[lo]) * (rank - lo));
    }
}
