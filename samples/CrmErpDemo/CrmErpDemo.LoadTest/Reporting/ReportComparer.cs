using System.Globalization;
using System.Text;
using CrmErpDemo.LoadTest.Engine;

namespace CrmErpDemo.LoadTest.Reporting;

/// <summary>One line of a comparison.</summary>
/// <param name="Metric">What is compared.</param>
/// <param name="A">The first run's value.</param>
/// <param name="B">The second run's value.</param>
/// <param name="Change">B against A, in percent, for numbers both runs have.</param>
internal sealed record ComparisonRow(string Metric, string A, string B, string Change);

/// <summary><c>report --compare A B</c>: two runs side by side.</summary>
internal static class ReportComparer
{
    /// <summary>The rows of the comparison.</summary>
    public static IReadOnlyList<ComparisonRow> Compare(RunSummary a, RunSummary b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return
        [
            Text("Run", a.RunId, b.RunId),
            Text("Scenario", $"{a.Scenario} ({a.Path})", $"{b.Scenario} ({b.Path})"),
            Text("Preset", a.Preset, b.Preset),
            Text("Broker", a.Broker, b.Broker),
            Text("Message store", a.StoreProvider, b.StoreProvider),
            Text("Commit", a.GitCommit, b.GitCommit),
            Text("Valid", a.Valid ? "yes" : "no", b.Valid ? "yes" : "no"),
            Number("Achieved rate /s", a.AchievedRate, b.AchievedRate),
            Number("Last sustained rate /s", a.LastSustainedRate, b.LastSustainedRate),
            Text("Stopped by", a.StoppedBy, b.StoppedBy),
            Number("Round trip p50 ms", a.RoundTripLatency?.P50, b.RoundTripLatency?.P50),
            Number("Round trip p95 ms", a.RoundTripLatency?.P95, b.RoundTripLatency?.P95),
            Number("Round trip p99 ms", a.RoundTripLatency?.P99, b.RoundTripLatency?.P99),
            Number("HTTP p95 ms", a.HttpLatency?.P95, b.HttpLatency?.P95),
            Number("Drain s", a.DrainSeconds, b.DrainSeconds),
            Number("Peak outbox", a.PeakOutbox, b.PeakOutbox),
            Number("Peak backlog (largest subscription)", a.Queues.Select(q => (double?)q.PeakActive).Max(), b.Queues.Select(q => (double?)q.PeakActive).Max()),
            Number("Messages handled per transaction (estimate)", a.HandledPerTransaction, b.HandledPerTransaction),
            Number("Send lag %", a.SendLagPercent, b.SendLagPercent),
            Text("Checks passed", Checks(a), Checks(b)),
        ];
    }

    /// <summary>The comparison as a Markdown table.</summary>
    public static string Markdown(RunSummary a, RunSummary b)
    {
        var md = new StringBuilder("| | A | B | B vs A |\n|---|---|---|---:|\n");
        foreach (var row in Compare(a, b))
            md.Append(CultureInfo.InvariantCulture, $"| {row.Metric} | {row.A} | {row.B} | {row.Change} |\n");
        return md.ToString();
    }

    private static string Checks(RunSummary s) =>
        string.Create(CultureInfo.InvariantCulture, $"{s.Checks.Count(c => c.Passed)}/{s.Checks.Count}");

    private static ComparisonRow Text(string metric, string? a, string? b) => new(metric, a ?? "–", b ?? "–", "");

    private static ComparisonRow Number(string metric, double? a, double? b)
    {
        var change = a is { } x && b is { } y && x != 0
            ? ((y - x) / x * 100).ToString("+0.#;-0.#;0", CultureInfo.InvariantCulture) + "%"
            : "";
        return new ComparisonRow(metric, a is { } va ? ReportWriter.Num(va) : "–", b is { } vb ? ReportWriter.Num(vb) : "–", change);
    }

    private static ComparisonRow Number(string metric, long? a, long? b) => Number(metric, (double?)a, (double?)b);
}
