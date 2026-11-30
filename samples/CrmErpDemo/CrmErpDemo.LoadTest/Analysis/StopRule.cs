using System.Globalization;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Analysis;

/// <summary>The thresholds of the ramp's stop rule (plan Decision 7).</summary>
/// <param name="GrowthSeconds">A series may grow by at most this many seconds' worth of the injected rate.</param>
/// <param name="MinimumGrowth">
/// The smallest growth that fails a step, in messages. Below 0.2/s, 5 seconds' worth is less than one
/// message, and a single message being handled at the end of the window would fail the step.
/// </param>
/// <param name="MaxFailedPercent">Requests that may fail, in percent.</param>
/// <param name="MaxSendLagPercent">Requests the tool may issue late, in percent.</param>
internal sealed record StopRuleOptions(
    double GrowthSeconds = 5, double MinimumGrowth = 1, double MaxFailedPercent = 0.1, double MaxSendLagPercent = 1)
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
/// <param name="FailedPercent">Failed requests, percent.</param>
/// <param name="SendLagPercent">Late requests, percent.</param>
/// <param name="SampleCount">Samples in the judged window.</param>
/// <param name="Reasons">Every rule that failed; empty when sustained.</param>
internal sealed record StepVerdict(
    int StepIndex, double Rate, bool Sustained, string? GrowingSeries, double Growth, double Threshold,
    double FailedPercent, double SendLagPercent, int SampleCount, IReadOnlyList<string> Reasons);

/// <summary>
/// The ramp's stop rule. A step is sustained when, over the part after its warm-up, no
/// subscription's backlog and not the outbox grew by more than 5 seconds' worth of the injected rate,
/// fewer than 0.1% of requests failed, and send lag stayed under 1%.
/// </summary>
/// <remarks>
/// Growth is the least-squares slope of the series over the judged window, times the window's
/// length: a trend, so a burst of messages caught in one sample does not decide the step.
/// </remarks>
internal static class StopRule
{
    /// <summary>The series name of erp-api's outbox.</summary>
    public const string OutboxSeries = "erp-api outbox";

    /// <summary>Judges one dispatched step against the samples taken during it.</summary>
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
        var threshold = Math.Max(options.GrowthSeconds * step.Rate, options.MinimumGrowth);
        var reasons = new List<string>();

        string? growingSeries = null;
        var maxGrowth = 0.0;
        if (window.Count < 3)
        {
            reasons.Add($"only {window.Count} samples in the judged window; at least 3 are needed");
        }
        else
        {
            foreach (var (name, points) in Series(window))
            {
                if (points.Count < 3) continue;
                var growth = Growth(points, windowSeconds);
                if (growth > maxGrowth || growingSeries is null)
                {
                    maxGrowth = growth;
                    growingSeries = name;
                }
            }

            if (maxGrowth > threshold)
                reasons.Add($"{growingSeries} grew by {Format(maxGrowth)} messages; the limit is {Format(threshold)}");
        }

        if (requests.FailedPercent >= options.MaxFailedPercent)
            reasons.Add($"{Format(requests.FailedPercent)}% of requests failed; the limit is under {Format(options.MaxFailedPercent)}%");
        if (dispatch.LagPercent >= options.MaxSendLagPercent)
            reasons.Add($"{Format(dispatch.LagPercent)}% of requests were issued late; the limit is under {Format(options.MaxSendLagPercent)}%");

        return new StepVerdict(
            step.Index, step.Rate, reasons.Count == 0, growingSeries, maxGrowth, threshold,
            requests.FailedPercent, dispatch.LagPercent, window.Count, reasons);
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
