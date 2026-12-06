namespace CrmErpDemo.LoadTest.Engine;

/// <summary>Latency percentiles in milliseconds, computed exactly from every sample.</summary>
/// <param name="Count">Number of samples.</param>
/// <param name="P50">Median.</param>
/// <param name="P95">95th percentile.</param>
/// <param name="P99">99th percentile.</param>
/// <param name="Max">Largest sample.</param>
/// <param name="Mean">Arithmetic mean.</param>
internal sealed record LatencySummary(int Count, double P50, double P95, double P99, double Max, double Mean);

/// <summary>Exact percentiles by the nearest-rank method: no histogram buckets, no interpolation.</summary>
internal static class Percentiles
{
    /// <summary>Summarises <paramref name="values"/>; null when there are none.</summary>
    public static LatencySummary? Summarize(IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.ToArray();
        if (sorted.Length == 0) return null;
        Array.Sort(sorted);
        return new LatencySummary(
            sorted.Length,
            Of(sorted, 50),
            Of(sorted, 95),
            Of(sorted, 99),
            sorted[^1],
            sorted.Average());
    }

    /// <summary>
    /// The <paramref name="percentile"/>th percentile of an ascending array: the smallest value with
    /// at least that share of the samples at or below it (rank <c>ceil(p/100 × n)</c>).
    /// </summary>
    public static double Of(IReadOnlyList<double> sortedAscending, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedAscending);
        if (sortedAscending.Count == 0) throw new ArgumentException("No values.", nameof(sortedAscending));
        if (percentile is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percentile));
        var rank = (int)Math.Ceiling(percentile / 100.0 * sortedAscending.Count);
        return sortedAscending[Math.Clamp(rank, 1, sortedAscending.Count) - 1];
    }
}
