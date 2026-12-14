using System.Collections.Concurrent;
using System.Diagnostics;

namespace NimBus.Core.Diagnostics;

/// <summary>
/// Canonical names of NimBus background jobs used to tag and selectively enable
/// distributed tracing under <c>NimBus:Telemetry:TraceBackgroundJobs</c>.
/// </summary>
public static class NimBusBackgroundJobs
{
    /// <summary>Platform heartbeat scheduler (<c>HeartbeatBackgroundService</c>).</summary>
    public const string Heartbeat = "Heartbeat";

    /// <summary>Approval request background worker (<c>ApprovalRequestWorker</c>).</summary>
    public const string Approvals = "Approvals";

    /// <summary>Alert rule evaluator scheduler (<c>AlertRuleEvaluatorService</c>).</summary>
    public const string AlertRules = "AlertRules";

    /// <summary>SQL Server retention cleanup service (<c>SqlServerRetentionService</c>).</summary>
    public const string SqlServerRetention = "SqlServerRetention";

    /// <summary>Integration Intelligence classification retention worker (<c>ClassificationRetentionWorker</c>).</summary>
    public const string ClassificationRetention = "ClassificationRetention";

    /// <summary>Operator MCP operation journal reconciler (<c>OperatorOperationReconciler</c>).</summary>
    public const string OperationReconciler = "OperationReconciler";

    /// <summary>All built-in background job names.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        Heartbeat,
        Approvals,
        AlertRules,
        SqlServerRetention,
        ClassificationRetention,
        OperationReconciler,
    ];
}

/// <summary>
/// Marks the ambient execution flow of a background job tick so OpenTelemetry span processors
/// can suppress dependency spans (SQL, HTTP, Service Bus, Cosmos) without silencing
/// <see cref="Microsoft.Extensions.Logging.ILogger"/> output or metrics, and optionally start
/// a root <see cref="Activity"/> when tracing is enabled for that job.
/// </summary>
public static class NimBusBackgroundJobTelemetry
{
    /// <summary>Prefix for per-job <see cref="ActivitySource"/> names.</summary>
    public const string ActivitySourceNamePrefix = "NimBus.BackgroundJobs";

    private static readonly AsyncLocal<string?> CurrentJobName = new();
    private static readonly ConcurrentDictionary<string, ActivitySource> Sources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The background job currently executing on this async flow, or <see langword="null"/>
    /// outside a background tick.
    /// </summary>
    public static string? CurrentJob => CurrentJobName.Value;

    /// <summary>
    /// Returns the <see cref="ActivitySource"/> name for <paramref name="jobName"/>.
    /// </summary>
    /// <param name="jobName">The background job name (see <see cref="NimBusBackgroundJobs"/>).</param>
    public static string GetActivitySourceName(string jobName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        return $"{ActivitySourceNamePrefix}.{jobName}";
    }

    /// <summary>
    /// Returns the cached <see cref="ActivitySource"/> for <paramref name="jobName"/>.
    /// </summary>
    /// <param name="jobName">The background job name (see <see cref="NimBusBackgroundJobs"/>).</param>
    public static ActivitySource GetActivitySource(string jobName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        return Sources.GetOrAdd(jobName, static name => new ActivitySource(GetActivitySourceName(name)));
    }

    /// <summary>
    /// Enters a background job tick scope for <paramref name="jobName"/>.
    /// Detaches any ambient <see cref="Activity.Current"/> so the tick never attaches to an
    /// unrelated startup or caller trace, and starts a root <see cref="Activity"/> only when
    /// a listener is subscribed to this job's <see cref="ActivitySource"/>.
    /// </summary>
    /// <param name="jobName">The background job name (see <see cref="NimBusBackgroundJobs"/>).</param>
    /// <returns>A disposable scope that restores the prior ambient state.</returns>
    public static IDisposable BeginTick(string jobName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);

        var previousJob = CurrentJobName.Value;
        var previousActivity = Activity.Current;

        CurrentJobName.Value = jobName;
        Activity.Current = null;

        var activity = GetActivitySource(jobName).StartActivity(
            $"NimBus.BackgroundJob.{jobName}",
            ActivityKind.Internal);
        activity?.SetTag("nimbus.background_job", jobName);

        return new TickScope(previousJob, previousActivity, activity);
    }

    private sealed class TickScope(string? previousJob, Activity? previousActivity, Activity? activity) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            activity?.Dispose();
            Activity.Current = previousActivity;
            CurrentJobName.Value = previousJob;
        }
    }
}
