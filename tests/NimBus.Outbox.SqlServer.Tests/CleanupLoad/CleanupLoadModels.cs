#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace NimBus.Outbox.SqlServer.Tests.CleanupLoad;

public enum RunOutcome { Passed, Failed, Invalid }

internal sealed record CleanupLoadOptions(
    int OldRowCount, int Rounds, TimeSpan MeasuredDuration, TimeSpan WarmupDuration,
    int PurgeBatchSize, TimeSpan RetentionPeriod, TimeSpan SenderLatency,
    TimeSpan ProduceInterval, int ProduceBatchSize, int DispatchBatchSize,
    int SessionCount, bool AllowAzure, string? JsonOutputPath,
    TimeSpan MaxRunDuration, TimeSpan ShutdownTimeout)
{
    public static readonly TimeSpan HeldSenderLeaseDuration = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxAllowedRunDuration = TimeSpan.FromMinutes(24);
    private const string Prefix = "NIMBUS_OUTBOX_CLEANUP_LOAD_";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static CleanupLoadOptions FromEnvironment() => new(
        ReadInt("ROWS", 200_000, 0), ReadInt("ROUNDS", 1, 1),
        TimeSpan.FromSeconds(ReadInt("MEASURED_SECONDS", ReadInt("ARM_SECONDS", 10, 1), 1)),
        TimeSpan.FromSeconds(ReadInt("WARMUP_SECONDS", 2, 0)),
        ReadInt("PURGE_BATCH", 1_000, 1), TimeSpan.FromHours(ReadInt("RETENTION_HOURS", 24, 1)),
        TimeSpan.FromMilliseconds(ReadInt("SENDER_MS", 5, 0)), TimeSpan.FromMilliseconds(ReadInt("PRODUCE_INTERVAL_MS", 50, 1)),
        ReadInt("PRODUCE_BATCH", 5, 1), ReadInt("DISPATCH_BATCH", 100, 1), ReadInt("SESSIONS", 16, 1),
        IsTruthy(Environment.GetEnvironmentVariable(Prefix + "ALLOW_AZURE")),
        NullIfBlank(Environment.GetEnvironmentVariable(Prefix + "JSON_PATH")),
        TimeSpan.FromMinutes(ReadInt("MAX_RUN_MINUTES", 20, 1)), TimeSpan.FromSeconds(ReadInt("SHUTDOWN_SECONDS", 15, 1)));

    public static bool IsLiveLoadEnabled() => IsTruthy(Environment.GetEnvironmentVariable("NIMBUS_OUTBOX_CLEANUP_LOAD"));
    public static bool IsTruthy(string? v) => string.Equals(v?.Trim(), "1", StringComparison.Ordinal) || string.Equals(v?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    public static string SerializeReport(CleanupLoadReport report) => JsonSerializer.Serialize(report, JsonOptions);
    private static int ReadInt(string suffix, int fallback, int min) => int.TryParse(Environment.GetEnvironmentVariable(Prefix + suffix), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min ? n : fallback;
    private static string? NullIfBlank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}

internal static class CleanupLoadGuard
{
    private static readonly string[] AzureSuffixes = [".database.windows.net", ".database.secure.windows.net", ".database.usgovcloudapi.net", ".database.chinacloudapi.cn", ".database.cloudapi.de", ".sql.azuresynapse.net"];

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
        if (string.IsNullOrWhiteSpace(host) || host.IndexOfAny([' ', '\t', ';', '\r', '\n']) >= 0) throw new InvalidOperationException($"Unparseable SQL Server {label} host '{raw}'.");
        if (!allowAzure && AzureSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException($"Refusing to run against Azure SQL {label} host '{host}'. Set NIMBUS_OUTBOX_CLEANUP_LOAD_ALLOW_AZURE=1 only for a dedicated disposable test database.");
    }

    public static string ExtractHost(string dataSource)
    {
        var span = dataSource.Trim();
        var colon = span.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && (span[..colon].Equals("tcp", StringComparison.OrdinalIgnoreCase) || span[..colon].Equals("np", StringComparison.OrdinalIgnoreCase) || span[..colon].Equals("lpc", StringComparison.OrdinalIgnoreCase))) span = span[(colon + 1)..].TrimStart();
        var comma = span.IndexOf(',', StringComparison.Ordinal); if (comma >= 0) span = span[..comma];
        var slash = span.IndexOf('\\', StringComparison.Ordinal); if (slash >= 0) span = span[..slash];
        span = span.Trim();
        return span.Length > 1 ? span.TrimEnd('.') : span; // Keep local-instance "." intact.
    }
}

public enum SentinelGroup { NotSent, ClaimedLiveLease, ClaimedExpiredLease, Parked, WaitingForRetry, SentNotConfirmed, DispatchedRecent, DispatchedJustInsideLimit, DispatchedJustOutsideLimit }
internal enum EventKind { Insert, Claim, EmptyClaim, Confirm, Send, RepeatSend, FailedSend, DispatchFailure, StoreError, StoreDeadlock, RetriedDeadlock, CleanupRetriedDeadlock }
internal sealed record ArmEvent(EventKind Kind, double StartSec, double EndSec, double? DurationMs, string? RowId = null);

internal sealed record OutboxRowSnapshot(
    string Id, string MessageId, string? To, string? EventTypeId, string? SessionId, string? CorrelationId,
    string Payload, int EnqueueDelayMinutes, DateTime? ScheduledEnqueueTimeUtc, DateTime CreatedAtUtc,
    DateTime? DispatchedAtUtc, string? TraceParent, string? TraceState, long? SequenceNumber,
    int? AttemptCount, DateTime? NextAttemptAtUtc, string? LastError, DateTime? ParkedAtUtc, DateTime? LeaseUntilUtc, string? ClaimedBy);

internal sealed record SentinelSet(IReadOnlyDictionary<SentinelGroup, IReadOnlyList<string>> IdsByGroup, string OldRowPrefix, int OldRowCount);
internal sealed record SentinelVerificationResult(bool Passed, IReadOnlyList<string> Failures, int SurvivorsChecked, int OldSentinelsRemaining, long BulkOldRowsRemaining, int ExpectedDeleted, int? ReturnedDeleted, long ObservedGone, int ConcurrentStoredChecked, int ConcurrentConfirmedChecked, bool Point4Proven);
internal sealed record LatencyPercentiles(double? P50Ms, double? P95Ms, double? P99Ms, double? MaxMs, int Count);
internal sealed record MedianSpread(double Median, double Min, double Max, double Iqr, int Samples);
internal sealed record WindowSendMetrics(string WindowName, double DurationSeconds, int RowsSent, double RowsPerSecond, LatencyPercentiles StoreToSentMs, int UnknownLatencySends, LatencyPercentiles ClaimMs, LatencyPercentiles ConfirmMs, LatencyPercentiles InsertMs, int SendErrors, int SendDeadlocks, int RetriedDeadlocks, int EmptyClaims, int DispatchFailuresRecorded, int FailedSends, int RepeatedSends);
internal sealed record CleanupObservation(int BatchCount, IReadOnlyList<double> BatchDurationsMs, LatencyPercentiles BatchDurationPercentiles, long? IndexLockPromotions, long? RowLockWaitMs, long? PageLockWaitMs, int? PeakLockCount, bool? TableLockEscalationObserved, int? BlockedWaitSamples, long? MaxObservedWaitMs, long? PeakLogSpaceUsedBytes, IReadOnlyList<string> Notes);
internal sealed record CleanupPhaseMetrics(double TotalDurationMs, long? RowsDeleted, double? RowsPerSecond, bool CountObservedFromTableAfterError, int CleanupErrors, int CleanupDeadlocks, int CleanupRetriedDeadlocks, string? CleanupErrorDetail, bool EndedTooSoonToIsolate, CleanupObservation Observation);
internal sealed record ArmResult(int ArmIndex, int Round, bool CleanupEnabled, double MeasuredDurationSeconds, double TotalArmSeconds, bool ExtendedForCleanup, WindowSendMetrics SteadyWindow, WindowSendMetrics? DuringCleanup, WindowSendMetrics? AfterCleanup, CleanupPhaseMetrics? Cleanup, CleanupObservation? ObserverData, SentinelVerificationResult? Verification, string? InvalidReason);
internal sealed record AdvisoryThresholds(double MaxThroughputDropPercent, double MaxP99LatencyMultiplier, long MaxObservedBlockingWaitMs) { public static AdvisoryThresholds Default { get; } = new(25.0, 2.0, 100); }
internal sealed record ComparisonSummary(MedianSpread WithoutMatchedRowsPerSecond, MedianSpread WithMatchedRowsPerSecond, MedianSpread WithAfterCleanupRowsPerSecond, MedianSpread WithoutMatchedP99Ms, MedianSpread WithMatchedP99Ms, double? MatchedThroughputChangePercent, double? MatchedP99Multiplier, bool TooFewToSay, IReadOnlyList<string> AdvisoryMarksTriggered);
internal sealed record EnvironmentMetadata(string Mode, string MachineName, string OsDescription, string DotNetVersion, string ServerVersion, bool? ReadCommittedSnapshotOn, string TargetScope, DateTimeOffset StartedAtUtc);

internal sealed record CleanupLoadReport(EnvironmentMetadata Environment, CleanupLoadOptions Settings, AdvisoryThresholds AdvisoryThresholds, IReadOnlyList<ArmResult> Arms, ComparisonSummary Comparison, RunOutcome Outcome, IReadOnlyList<string> Failures, IReadOnlyList<string> InvalidReasons)
{
    public string FormatText()
    {
        var sb = new StringBuilder();
        var cleanupArms = Arms.Where(static a => a.CleanupEnabled).ToArray();
        var point4 = cleanupArms.Length == 0 ? "N/A" : cleanupArms.All(static a => a.Verification?.Point4Proven == true) ? "PROVEN" : "NOT PROVEN";
        sb.AppendLine("=== Outbox Cleanup Load Report ===");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Outcome: {Outcome.ToString().ToUpperInvariant()} | Point 4: {point4} | Mode: {Environment.Mode} | Started: {Environment.StartedAtUtc:O}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Machine: {Environment.MachineName} ({Environment.OsDescription}, {Environment.DotNetVersion})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Server: {Environment.ServerVersion} | Scope: {Environment.TargetScope} | READ_COMMITTED_SNAPSHOT: {(Environment.ReadCommittedSnapshotOn.HasValue ? (Environment.ReadCommittedSnapshotOn.Value ? "ON" : "OFF") : "not available")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Settings: oldRows={Settings.OldRowCount}, rounds={Settings.Rounds} (ABBA={Settings.Rounds * 4} arms), measured={Settings.MeasuredDuration.TotalSeconds:F1}s, warmup={Settings.WarmupDuration.TotalSeconds:F1}s, purgeBatch={Settings.PurgeBatchSize}, senderMs={Settings.SenderLatency.TotalMilliseconds:F0}, retentionH={Settings.RetentionPeriod.TotalHours:F0}, maxRun={Settings.MaxRunDuration.TotalMinutes:F0}m");
        sb.AppendLine("Scope note: calls IOutboxCleanup.PurgeDispatchedAsync once per cleanup arm (timer, options and error handling are not tested here).");
        sb.AppendLine("Sampler note: DMV polling sleeps 25 ms after each query; locks or waits shorter than one poll cycle can be missed.");
        foreach (var arm in Arms)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"\nArm #{arm.ArmIndex} (round {arm.Round}, {(arm.CleanupEnabled ? "WITH" : "WITHOUT")} cleanup, measured={arm.MeasuredDurationSeconds:F2}s, total={arm.TotalArmSeconds:F2}s{(arm.ExtendedForCleanup ? ", extended" : "")}):");
            if (arm.InvalidReason is not null) sb.AppendLine(CultureInfo.InvariantCulture, $"  INVALID: {arm.InvalidReason}");
            AppendWindow(sb, arm.SteadyWindow);
            if (arm.DuringCleanup is not null) AppendWindow(sb, arm.DuringCleanup);
            if (arm.AfterCleanup is not null) AppendWindow(sb, arm.AfterCleanup);
            if (arm.Cleanup is { } c)
            {
                var rateText = c.RowsPerSecond.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{c.RowsPerSecond.Value:F0} rows/s") : "not available";
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Cleanup: deleted={Opt(c.RowsDeleted)}{(c.CountObservedFromTableAfterError ? " (observed from table after error)" : "")} in {c.TotalDurationMs:F1} ms ({rateText}), batches={c.Observation.BatchCount} (p50/p95/max={FmtP5095Max(c.Observation.BatchDurationPercentiles)})");
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Cleanup errors: {c.CleanupErrors} | Cleanup deadlocks: {c.CleanupDeadlocks} (retried: {c.CleanupRetriedDeadlocks}){(c.CleanupErrorDetail is null ? "" : $" ({c.CleanupErrorDetail})")}");
                if (c.EndedTooSoonToIsolate) sb.AppendLine("  WARNING: cleanup ended too soon to isolate steady-state during-cleanup sending cost reliably.");
            }
            if (arm.ObserverData is { } o)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Observer: grantedCleanupLocksPeak={Opt(o.PeakLockCount)}, tableLockEscalation={Opt(o.TableLockEscalationObserved)}, indexLockPromotions={Opt(o.IndexLockPromotions)}, rowWaitMs={Opt(o.RowLockWaitMs)}, pageWaitMs={Opt(o.PageLockWaitMs)}, cleanupBlockedSamples={Opt(o.BlockedWaitSamples)} (maxWaitMs={Opt(o.MaxObservedWaitMs)}), log space in use, highest seen={Opt(o.PeakLogSpaceUsedBytes)} bytes");
                foreach (var note in o.Notes) sb.AppendLine(CultureInfo.InvariantCulture, $"  Observer note: {note}");
            }
            if (arm.Verification is { } v)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Correctness: {(v.Passed ? "PASS" : "FAIL")} (survivors={v.SurvivorsChecked}, oldLeft={v.OldSentinelsRemaining}+{v.BulkOldRowsRemaining}, returned={Opt(v.ReturnedDeleted)}/gone={v.ObservedGone}/expected={v.ExpectedDeleted}, overlap={v.ConcurrentStoredChecked}/{v.ConcurrentConfirmedChecked}, point4Proven={v.Point4Proven})");
                if (arm.CleanupEnabled && !v.Point4Proven) sb.AppendLine("  Point 4 note: NOT proven in this arm (0 inserts and/or 0 confirmations started AND ended strictly inside cleanup).");
            }
        }
        sb.AppendLine("\nSummary (matched slice [mark, mark+L], L=shortest cleanup, median [min..max], IQR):");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  WITHOUT matched rows/s: {Fmt(Comparison.WithoutMatchedRowsPerSecond)} | WITH matched: {Fmt(Comparison.WithMatchedRowsPerSecond)} | WITH after-cleanup: {Fmt(Comparison.WithAfterCleanupRowsPerSecond)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  WITHOUT matched p99 ms: {Fmt(Comparison.WithoutMatchedP99Ms)} | WITH matched p99 ms: {Fmt(Comparison.WithMatchedP99Ms)}");
        sb.AppendLine(Comparison.TooFewToSay || !Comparison.MatchedThroughputChangePercent.HasValue ? "  Matched-window delta: too few to say" : string.Create(CultureInfo.InvariantCulture, $"  Matched-window delta: {Comparison.MatchedThroughputChangePercent.Value:+0.0;-0.0;0.0}% throughput | {Comparison.MatchedP99Multiplier:F2}x p99"));
        sb.AppendLine(CultureInfo.InvariantCulture, $"Advisory cost marks (reported only, never fail): throughput drop > {AdvisoryThresholds.MaxThroughputDropPercent:F0}%, p99 > {AdvisoryThresholds.MaxP99LatencyMultiplier:F1}x, blocking wait > {AdvisoryThresholds.MaxObservedBlockingWaitMs} ms, any table lock escalation, or any error/deadlock/retried-deadlock/duplicate.");
        sb.AppendLine(Comparison.AdvisoryMarksTriggered.Count == 0 ? "  Advisory marks triggered: none" : $"  Advisory marks triggered: {string.Join("; ", Comparison.AdvisoryMarksTriggered)}");
        foreach (var r in InvalidReasons) sb.AppendLine(CultureInfo.InvariantCulture, $"  INVALID: {r}");
        foreach (var f in Failures) sb.AppendLine(CultureInfo.InvariantCulture, $"  FAILURE: {f}");
        return sb.ToString();
    }

    private static void AppendWindow(StringBuilder sb, WindowSendMetrics w) => sb.AppendLine(CultureInfo.InvariantCulture, $"  [{w.WindowName}] {w.RowsSent} rows in {w.DurationSeconds:F2}s ({w.RowsPerSecond:F1} rows/s) | store->sent p50/p95/p99={FmtP509599(w.StoreToSentMs)} (unknownLat={w.UnknownLatencySends}) | claim/confirm/insert p50={FmtP50(w.ClaimMs)}/{FmtP50(w.ConfirmMs)}/{FmtP50(w.InsertMs)} | err={w.SendErrors}, dl={w.SendDeadlocks}(retried={w.RetriedDeadlocks}), emptyClaims={w.EmptyClaims}, dispFail={w.DispatchFailuresRecorded}, failSend={w.FailedSends}, repeat={w.RepeatedSends}");
    private static string FmtP509599(LatencyPercentiles p) => p.Count == 0 ? "not available" : string.Create(CultureInfo.InvariantCulture, $"{p.P50Ms:F1}/{p.P95Ms:F1}/{p.P99Ms:F1} ms");
    private static string FmtP5095Max(LatencyPercentiles p) => p.Count == 0 ? "not available" : string.Create(CultureInfo.InvariantCulture, $"{p.P50Ms:F1}/{p.P95Ms:F1}/{p.MaxMs:F1} ms");
    private static string FmtP50(LatencyPercentiles p) => p.Count == 0 ? "not available" : string.Create(CultureInfo.InvariantCulture, $"{p.P50Ms:F1} ms");
    private static string Opt<T>(T? v) where T : struct => v.HasValue ? Convert.ToString(v.Value, CultureInfo.InvariantCulture)! : "not available";
    private static string Fmt(MedianSpread s) => s.Samples == 0 ? "too few to say" : string.Create(CultureInfo.InvariantCulture, $"{s.Median:F1} [{s.Min:F1}..{s.Max:F1}], IQR={s.Iqr:F1} (n={s.Samples})");
}

internal static class LoadStats
{
    public static LatencyPercentiles ComputePercentiles(IReadOnlyList<double> values) { if (values.Count == 0) return new(null, null, null, null, 0); var s = values.OrderBy(static v => v).ToArray(); return new(Percentile(s, 0.50), Percentile(s, 0.95), Percentile(s, 0.99), s[^1], s.Length); }
    public static MedianSpread ComputeMedianSpread(IReadOnlyList<double> values) { if (values.Count == 0) return new(0, 0, 0, 0, 0); var s = values.OrderBy(static v => v).ToArray(); return new(Percentile(s, 0.50), s[0], s[^1], Percentile(s, 0.75) - Percentile(s, 0.25), s.Length); }
    public static double Percentile(double[] sorted, double p) { if (sorted.Length == 0) return 0; if (sorted.Length == 1) return sorted[0]; var rank = p * (sorted.Length - 1); var (lo, hi) = ((int)Math.Floor(rank), (int)Math.Ceiling(rank)); return lo == hi ? sorted[lo] : sorted[lo] + ((sorted[hi] - sorted[lo]) * (rank - lo)); }
}
