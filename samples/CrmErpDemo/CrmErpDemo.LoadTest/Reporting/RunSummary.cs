using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Reporting;

/// <summary>Everything a run reports, written as <c>summary.json</c> and rendered as <c>summary.md</c>.</summary>
internal sealed class RunSummary
{
    /// <summary>The run id; account names start with <c>lt-{RunId}-</c>.</summary>
    public required string RunId { get; init; }

    /// <summary>The scenario: smoke, steady, ramp or burst.</summary>
    public required string Scenario { get; init; }

    /// <summary>The load path: roundtrip (pipeline arrives with PR 2).</summary>
    public required string Path { get; init; }

    /// <summary>The target profile.</summary>
    public required string Profile { get; init; }

    /// <summary>The AppHost preset the target reported.</summary>
    public string? Preset { get; init; }

    /// <summary>The receiver and outbox settings the target reported, one line per host.</summary>
    public string? Settings { get; init; }

    /// <summary>The broker: emulator, or the Service Bus tier.</summary>
    public string? Broker { get; init; }

    /// <summary>The NimBus message store provider the target reported.</summary>
    public string? StoreProvider { get; init; }

    /// <summary>The git commit the tool ran from, when it could be read.</summary>
    public string? GitCommit { get; init; }

    /// <summary>Logical CPUs on the machine running the tool.</summary>
    public int HostCpuCount { get; init; }

    /// <summary>CPU time the tool used.</summary>
    public double ToolCpuSeconds { get; init; }

    /// <summary>When sending began.</summary>
    public DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>How long sending lasted.</summary>
    public double SendSeconds { get; init; }

    /// <summary>From the last request to every queue and the outbox being empty; null when they never emptied.</summary>
    public double? DrainSeconds { get; init; }

    /// <summary>Requests issued.</summary>
    public long Issued { get; init; }

    /// <summary>Requests crm-api accepted.</summary>
    public long Accepted { get; init; }

    /// <summary>Requests that failed or timed out.</summary>
    public long FailedRequests { get; init; }

    /// <summary>Why requests failed, and how often.</summary>
    public IReadOnlyDictionary<string, int> RequestErrors { get; init; } = new Dictionary<string, int>();

    /// <summary>
    /// Requests sent later than the tolerance after their due time, percent of issued. A request is
    /// sent when it is handed to a connection, so this includes the wait for a free one.
    /// </summary>
    public double SendLagPercent { get; init; }

    /// <summary>The part of <see cref="SendLagPercent"/> the scheduler caused: requests it issued late.</summary>
    public double SchedulerLagPercent { get; init; }

    /// <summary>The lag tolerance in milliseconds.</summary>
    public double LagToleranceMs { get; init; }

    /// <summary>False when the scheduled rate was not offered (send lag of 1% or more).</summary>
    public bool Valid { get; init; }

    /// <summary>Accepted requests per second of sending.</summary>
    public double AchievedRate { get; init; }

    /// <summary>The ramp's highest sustained rate; null for other scenarios or when the first step failed.</summary>
    public double? LastSustainedRate { get; init; }

    /// <summary>The ramp step that failed; null when none did.</summary>
    public double? StoppedAtRate { get; init; }

    /// <summary>The series that grew most in the failing step.</summary>
    public string? StoppedBy { get; init; }

    /// <summary>
    /// True when the ramp stopped at a step it could not judge, for want of observations, and not at
    /// one the target failed.
    /// </summary>
    public bool StoppedWithoutVerdict { get; init; }

    /// <summary>Why the failing step failed.</summary>
    public IReadOnlyList<string> StopReasons { get; init; } = [];

    /// <summary>Per step.</summary>
    public IReadOnlyList<StepSummary> Steps { get; init; } = [];

    /// <summary>
    /// An estimate of NimBus messages published per accepted transaction: the Monitor feed's
    /// per-minute totals over the run's minutes, so it includes any other traffic in those minutes.
    /// Null when the feed did not cover the run.
    /// </summary>
    public double? PublishedPerTransaction { get; init; }

    /// <summary>The same estimate for messages handled per accepted transaction.</summary>
    public double? HandledPerTransaction { get; init; }

    /// <summary>crm-api's insert to ERP link, per account, both on crm-api's clock.</summary>
    public LatencySummary? RoundTripLatency { get; init; }

    /// <summary>crm-api's response time to <c>POST /api/accounts</c>, measured by the tool.</summary>
    public LatencySummary? HttpLatency { get; init; }

    /// <summary>Accounts crm-api created for the run.</summary>
    public int? Created { get; init; }

    /// <summary>Accounts that came back linked.</summary>
    public int? Linked { get; init; }

    /// <summary>Every subscription that held a message.</summary>
    public IReadOnlyList<QueueSummary> Queues { get; init; } = [];

    /// <summary>The largest pending outbox depth sampled.</summary>
    public long? PeakOutbox { get; init; }

    /// <summary>The correctness checks.</summary>
    public IReadOnlyList<CheckResult> Checks { get; init; } = [];

    /// <summary>Endpoints with unresolved messages at the end, from the Monitor feed.</summary>
    public IReadOnlyList<EndpointOutcome> OutcomesAtEnd { get; init; } = [];

    /// <summary>Things the reader should know: a busy target at the start, an unreadable observer, a stopped run.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>One step of a run.</summary>
/// <param name="Index">The step.</param>
/// <param name="Rate">Its target rate (infinity for a burst).</param>
/// <param name="Issued">Requests issued.</param>
/// <param name="Accepted">Requests accepted.</param>
/// <param name="Failed">Requests failed.</param>
/// <param name="SendLagPercent">Late requests, percent.</param>
/// <param name="AchievedRate">Accepted requests per second of the step.</param>
/// <param name="Verdict">The stop rule's verdict; null for a burst.</param>
/// <param name="RoundTripLatency">The round trip of the transactions this step issued.</param>
internal sealed record StepSummary(
    int Index, double Rate, long Issued, long Accepted, long Failed, double SendLagPercent, double AchievedRate,
    StepVerdict? Verdict, LatencySummary? RoundTripLatency);
