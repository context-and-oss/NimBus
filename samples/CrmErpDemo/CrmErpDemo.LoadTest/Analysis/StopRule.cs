using System.Globalization;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Analysis;

/// <summary>The thresholds of the ramp's stop rule (plan Decision 7).</summary>
/// <param name="GrowthSeconds">A series may grow by at most this many seconds' worth of the injected rate.</param>
/// <param name="MinimumGrowth">
/// The smallest limit a step is judged against, in messages (the plan's addendum of 2026-12-01).
/// Below 0.2/s, 5 seconds' worth is less than one message, and backlogs are whole messages: a single
/// message being handled at the end of the window would fail the step. The minimum makes the rule
/// looser at those rates, and <see cref="StepVerdict.MinimumLimitApplied"/> says when it did.
/// </param>
/// <param name="MaxFailedPercent">Requests that may fail, in percent.</param>
/// <param name="MaxSendLagPercent">Requests the tool may send late, in percent.</param>
/// <param name="MinimumCoverage">
/// The share of the judged window's samples in which the broker, and each backlog series, must have
/// been read for the step to be judged at all.
/// </param>
internal sealed record StopRuleOptions(
    double GrowthSeconds = 5, double MinimumGrowth = 1, double MaxFailedPercent = 0.1, double MaxSendLagPercent = 1,
    double MinimumCoverage = 0.8)
{
    /// <summary>The plan's thresholds.</summary>
    public static readonly StopRuleOptions Default = new();
}

/// <summary>Whether one step was sustained, and why not.</summary>
/// <param name="StepIndex">The step.</param>
/// <param name="Rate">Its injected rate.</param>
/// <param name="Sustained">True when no rule failed.</param>
/// <param name="GrowingSeries">The series that grew most (a subscription, or the outbox).</param>
/// <param name="Growth">How much it grew over the judged window, in messages.</param>
/// <param name="Threshold">The most any series could grow.</param>
/// <param name="FailedPercent">Failed requests of the judged window, percent.</param>
/// <param name="SendLagPercent">Requests of the judged window sent late, percent.</param>
/// <param name="SampleCount">Samples in the judged window.</param>
/// <param name="Reasons">Every rule that failed and every piece of evidence that was missing; empty when sustained.</param>
/// <param name="MinimumLimitApplied">
/// True when <paramref name="Threshold"/> is the one-message minimum, not 5 seconds' worth of the rate.
/// </param>
/// <param name="Inconclusive">
/// True when no rule failed but the step could not be judged, because observations or request
/// outcomes were missing. Such a step is not sustained, and it says nothing against the target.
/// </param>
internal sealed record StepVerdict(
    int StepIndex, double Rate, bool Sustained, string? GrowingSeries, double Growth, double Threshold,
    double FailedPercent, double SendLagPercent, int SampleCount, IReadOnlyList<string> Reasons,
    bool MinimumLimitApplied = false, bool Inconclusive = false);

/// <summary>
/// The ramp's stop rule. A step is sustained when, over the part after its warm-up, no
/// subscription's backlog and not the outbox grew by more than 5 seconds' worth of the injected rate,
/// fewer than 0.1% of requests failed, and send lag stayed under 1%. The growth limit is never less
/// than one message.
/// </summary>
/// <remarks>
/// Growth is the least-squares slope of the series over the judged window, times the window's
/// length: a trend, so a burst of messages caught in one sample does not decide the step.
/// </remarks>
internal static class StopRule
{
    /// <summary>The series name of erp-api's outbox.</summary>
    public const string OutboxSeries = "erp-api outbox";

    /// <summary>The fewest points a trend is computed from.</summary>
    public const int MinimumPoints = 3;

    /// <summary>The plan's judged window: a 3-minute step less its 1-minute warm-up.</summary>
    public const double PlanWindowSeconds = 120;

    /// <summary>
    /// Judges one dispatched step. <paramref name="requests"/> are the requests due in the judged
    /// window, after the warm-up, counted once every one of them has an outcome; the samples are
    /// those taken in the same window.
    /// </summary>
    /// <remarks>
    /// A step is only sustained on evidence. When the broker or the outbox went unread for too much
    /// of the window, or a request still has no outcome, and no rule failed on what was seen, the
    /// verdict is <see cref="StepVerdict.Inconclusive"/>: not sustained, and not a failure of the target.
    /// </remarks>
    public static StepVerdict Evaluate(
        RateStep step, StepDispatch dispatch, RequestStats requests, IReadOnlyList<Sample> samples, StopRuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(options);

        var from = dispatch.StartedAt + step.Warmup;
        var to = dispatch.EndedAt;
        var window = samples.Where(s => s.Elapsed >= from && s.Elapsed <= to).ToList();
        var windowSeconds = (to - from).TotalSeconds;
        var proportional = options.GrowthSeconds * step.Rate;
        var minimumApplies = proportional < options.MinimumGrowth;
        var threshold = minimumApplies ? options.MinimumGrowth : proportional;
        var failures = new List<string>();
        var missing = new List<string>();

        string? growingSeries = null;
        var maxGrowth = 0.0;
        if (window.Count < MinimumPoints)
        {
            missing.Add($"only {window.Count} samples in the judged window; at least {MinimumPoints} are needed");
        }
        else
        {
            // Every series must have been read in most of the window: a trend over the few samples
            // that happened to arrive says nothing about the rest.
            var needed = Math.Max(MinimumPoints, (int)Math.Ceiling(options.MinimumCoverage * window.Count));
            var brokerReads = window.Count(s => s.Broker is not null);
            if (brokerReads < needed)
                missing.Add($"the broker was read in only {brokerReads} of {window.Count} samples; at least {needed} are needed");

            foreach (var (name, points) in Series(window))
            {
                if (points.Count < needed)
                {
                    // Subscriptions come with the broker's snapshot, so an unread broker is reported once, above.
                    if (name == OutboxSeries || brokerReads >= needed)
                        missing.Add($"{name} was read in only {points.Count} of {window.Count} samples; at least {needed} are needed");
                    if (points.Count < MinimumPoints) continue;
                }

                var growth = Growth(points, windowSeconds);
                // Named only when something grew: a step whose every series is flat has no growing series.
                if (growth > maxGrowth)
                {
                    maxGrowth = growth;
                    growingSeries = name;
                }
            }

            if (maxGrowth > threshold)
                failures.Add($"{growingSeries} grew by {Format(maxGrowth)} messages; the limit is {Format(threshold)}");
        }

        if (requests.Unresolved > 0)
            missing.Add($"{requests.Unresolved} of {requests.Issued} requests had no outcome yet when the step was judged");
        if (requests.FailedPercent >= options.MaxFailedPercent)
            failures.Add($"{Format(requests.FailedPercent)}% of requests failed; the limit is under {Format(options.MaxFailedPercent)}%");
        if (requests.LagPercent >= options.MaxSendLagPercent)
            failures.Add($"{Format(requests.LagPercent)}% of requests were sent late; the limit is under {Format(options.MaxSendLagPercent)}%");

        return new StepVerdict(
            step.Index, step.Rate, failures.Count == 0 && missing.Count == 0, growingSeries, maxGrowth, threshold,
            requests.FailedPercent, requests.LagPercent, window.Count, [.. failures, .. missing], minimumApplies,
            Inconclusive: failures.Count == 0 && missing.Count > 0);
    }

    /// <summary>
    /// How long a step's judged window must be for the one-message minimum to be as strict as the
    /// plan's rule. The plan allows 5 seconds' worth of the rate over a 2-minute window, which lets a
    /// consumer run about 4% under the rate. The minimum allows one message per window, so the window
    /// has to hold 24 / rate seconds (8 minutes at 0.05/s) for that to be the same 4%.
    /// </summary>
    public static TimeSpan WindowForPlanPrecision(double rate, StopRuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return TimeSpan.FromSeconds(options.MinimumGrowth * PlanWindowSeconds / (options.GrowthSeconds * rate));
    }

    /// <summary>
    /// The trend of a series over a window: the least-squares slope (messages per second) times the
    /// window's length in seconds. Zero when the points share one time.
    /// </summary>
    public static double Growth(IReadOnlyList<(double Seconds, double Value)> points, double windowSeconds)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count < 2) return 0;
        var meanX = points.Average(p => p.Seconds);
        var meanY = points.Average(p => p.Value);
        double numerator = 0, denominator = 0;
        foreach (var (x, y) in points)
        {
            numerator += (x - meanX) * (y - meanY);
            denominator += (x - meanX) * (x - meanX);
        }

        return denominator == 0 ? 0 : numerator / denominator * windowSeconds;
    }

    /// <summary>Every backlog series in the samples: one per subscription, and the outbox.</summary>
    public static IEnumerable<(string Name, List<(double Seconds, double Value)> Points)> Series(IReadOnlyList<Sample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var queues = new SortedDictionary<string, List<(double, double)>>(StringComparer.Ordinal);
        var outbox = new List<(double, double)>();
        foreach (var sample in samples)
        {
            var seconds = sample.Elapsed.TotalSeconds;
            if (sample.Broker is { } broker)
            {
                foreach (var queue in broker.Queues)
                {
                    if (!queues.TryGetValue(queue.Key, out var points))
                        queues[queue.Key] = points = [];
                    points.Add((seconds, queue.Active));
                }
            }

            if (sample.OutboxPending is { } pending) outbox.Add((seconds, pending));
        }

        foreach (var (name, points) in queues) yield return (name, points);
        yield return (OutboxSeries, outbox);
    }

    private static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
