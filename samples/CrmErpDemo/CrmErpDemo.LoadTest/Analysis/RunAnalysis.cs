using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Analysis;

/// <summary>One subscription over a run.</summary>
/// <param name="Queue"><c>Topic/Subscription</c>.</param>
/// <param name="PeakActive">The largest backlog sampled.</param>
/// <param name="PeakDeadLetter">The largest dead-letter count sampled.</param>
/// <param name="ActiveAtSendEnd">The backlog when sending stopped.</param>
/// <param name="DrainRate">
/// The observed drain rate: how fast the backlog fell from its largest value after sending stopped,
/// in messages per second. It is net of whatever still arrived, so it is the subscription's ceiling
/// only when nothing upstream fed it any more, and a lower bound otherwise. Null when that largest
/// backlog was too small to measure.
/// </param>
internal sealed record QueueSummary(string Queue, long PeakActive, long PeakDeadLetter, long ActiveAtSendEnd, double? DrainRate);

/// <summary>Figures computed from a run's samples after it has finished.</summary>
internal static class RunAnalysis
{
    /// <summary>A drain rate needs a backlog of at least this many messages after sending stops.</summary>
    public const long MinimumDrainBacklog = 10;

    /// <summary>
    /// Every subscription that held a message at some point, with its peak and its drain rate,
    /// largest peak first. <paramref name="sendEnd"/> is when the last request was issued.
    /// </summary>
    public static IReadOnlyList<QueueSummary> Queues(IReadOnlyList<Sample> samples, TimeSpan sendEnd)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var series = new Dictionary<string, List<(TimeSpan At, QueueDepth Depth)>>(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            if (sample.Broker is null) continue;
            foreach (var queue in sample.Broker.Queues)
            {
                if (!series.TryGetValue(queue.Key, out var points))
                    series[queue.Key] = points = [];
                points.Add((sample.Elapsed, queue));
            }
        }

        return series
            .Select(pair =>
            {
                var points = pair.Value;
                var drain = points.Where(p => p.At >= sendEnd).ToList();
                var atSendEnd = drain.Count > 0 ? drain[0].Depth.Active : points[^1].Depth.Active;
                return new QueueSummary(
                    pair.Key,
                    points.Max(p => p.Depth.Active),
                    points.Max(p => p.Depth.DeadLetter),
                    atSendEnd,
                    DrainRate(drain.Select(p => (p.At, p.Depth.Active)).ToList()));
            })
            .Where(q => q.PeakActive > 0 || q.PeakDeadLetter > 0)
            .OrderByDescending(q => q.PeakActive)
            .ThenBy(q => q.Queue, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Messages per second a backlog fell from its largest drain sample to the first empty one after
    /// it (or the last sample, if it never emptied). Null below <see cref="MinimumDrainBacklog"/>,
    /// and zero for a backlog that was still at its largest when sampling ended.
    /// </summary>
    /// <remarks>
    /// The largest sample, not the first: a subscription fed by another consumer is still empty when a
    /// burst's sending stops, and fills afterwards.
    /// </remarks>
    public static double? DrainRate(IReadOnlyList<(TimeSpan At, long Active)> drain)
    {
        ArgumentNullException.ThrowIfNull(drain);
        if (drain.Count < 2) return null;
        var peak = 0;
        for (var i = 1; i < drain.Count; i++)
        {
            if (drain[i].Active > drain[peak].Active) peak = i;
        }

        var start = drain[peak];
        if (start.Active < MinimumDrainBacklog) return null;
        if (peak == drain.Count - 1) return 0; // Still at its largest when sampling ended: it never fell.
        var end = drain.Skip(peak + 1).FirstOrDefault(p => p.Active == 0);
        if (end == default) end = drain[^1];
        var seconds = (end.At - start.At).TotalSeconds;
        return seconds <= 0 ? null : Math.Max(0, start.Active - end.Active) / seconds;
    }

    /// <summary>
    /// The latency of the transactions due in each of <paramref name="parts"/> equal parts of the
    /// sending time. A run that slows down as it goes shows it here, where the overall percentiles
    /// hide it.
    /// </summary>
    /// <param name="due">Each transaction's due time on the run clock and its latency in milliseconds.</param>
    /// <param name="sendStart">When sending began.</param>
    /// <param name="sendEnd">When it ended.</param>
    /// <param name="parts">The number of parts.</param>
    public static IReadOnlyList<Reporting.LatencyWindow> LatencyOverTime(
        IReadOnlyList<(TimeSpan Due, double LatencyMs)> due, TimeSpan sendStart, TimeSpan sendEnd, int parts = 10)
    {
        ArgumentNullException.ThrowIfNull(due);
        ArgumentOutOfRangeException.ThrowIfLessThan(parts, 1);
        var length = (sendEnd - sendStart).TotalSeconds / parts;
        if (!(length > 0)) return [];
        var buckets = Enumerable.Range(0, parts).Select(_ => new List<double>()).ToArray();
        foreach (var (at, latency) in due)
        {
            var index = (int)Math.Floor((at - sendStart).TotalSeconds / length);
            buckets[Math.Clamp(index, 0, parts - 1)].Add(latency);
        }

        return buckets
            .Select((values, i) => new Reporting.LatencyWindow(
                Math.Round(i * length, 1), Math.Round((i + 1) * length, 1), Engine.Percentiles.Summarize(values)))
            .ToList();
    }

    /// <summary>
    /// Per endpoint, the largest of each Monitor feed count any sample saw, less what was already
    /// there at the start (<paramref name="baseline"/>): what the run itself added at its worst.
    /// </summary>
    public static IReadOnlyList<EndpointOutcome> PeakOutcomes(IReadOnlyList<Sample> samples, IReadOnlyList<EndpointOutcome>? baseline = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var before = (baseline ?? []).ToDictionary(e => e.EndpointId, StringComparer.Ordinal);
        return samples
            .Where(s => s.Endpoints is not null)
            .SelectMany(s => s.Endpoints!)
            .GroupBy(e => e.EndpointId, StringComparer.Ordinal)
            .Select(g =>
            {
                var start = before.GetValueOrDefault(g.Key);
                return new EndpointOutcome(
                    g.Key,
                    Math.Max(0, g.Max(e => e.Failed) - (start?.Failed ?? 0)),
                    Math.Max(0, g.Max(e => e.Deferred) - (start?.Deferred ?? 0)),
                    Math.Max(0, g.Max(e => e.Pending) - (start?.Pending ?? 0)),
                    Math.Max(0, g.Max(e => e.DeadLettered) - (start?.DeadLettered ?? 0)),
                    g.Max(e => e.BlockedSessions) is { } blocked ? Math.Max(0, blocked - (start?.BlockedSessions ?? 0)) : null);
            })
            .OrderBy(e => e.EndpointId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The largest pending outbox depth sampled, or null when the outbox was never read.</summary>
    public static long? PeakOutbox(IReadOnlyList<Sample> samples) =>
        samples.Where(s => s.OutboxPending is not null).Select(s => s.OutboxPending!.Value).DefaultIfEmpty(-1).Max() is var peak && peak >= 0
            ? peak
            : null;

    /// <summary>
    /// An estimate of the messages NimBus published and handled per accepted transaction, from the
    /// Monitor feed's per-minute series: every minute from the one the run started in to the one it
    /// ended in, counted whole. It is not an exact count: it includes whatever else ran in those
    /// minutes (which is why the switch turns partner leads off), and the feed does not attribute
    /// messages to a run. Null when the run began more than the feed's hour ago, or nothing was
    /// accepted.
    /// </summary>
    public static (double? Published, double? Handled) PerTransaction(
        IReadOnlyList<MonitorMinute> lastHour, DateTimeOffset runStart, DateTimeOffset runEnd, long accepted)
    {
        ArgumentNullException.ThrowIfNull(lastHour);
        if (accepted <= 0 || lastHour.Count == 0) return (null, null);
        var firstMinute = new DateTimeOffset(runStart.UtcDateTime.Ticks - (runStart.UtcDateTime.Ticks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
        if (lastHour.Min(m => m.Timestamp) > firstMinute) return (null, null);
        var minutes = lastHour.Where(m => m.Timestamp >= firstMinute && m.Timestamp <= runEnd).ToList();
        return ((double)minutes.Sum(m => m.Published) / accepted, (double)minutes.Sum(m => m.Handled) / accepted);
    }
}
