using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Reporting;

/// <summary>Writes a run's <c>summary.json</c>, <c>summary.md</c> and <c>samples.csv</c>, and reads them back.</summary>
internal static class ReportWriter
{
    /// <summary>The summary file names.</summary>
    public const string JsonFile = "summary.json";

    /// <summary>The Markdown summary.</summary>
    public const string MarkdownFile = "summary.md";

    /// <summary>The 5-second series.</summary>
    public const string SamplesFile = "samples.csv";

    /// <summary>JSON for the summary: camelCase, indented, infinity (a burst's rate) as a string.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Writes the three files into <paramref name="directory"/>, creating it.</summary>
    public static async Task WriteAsync(string directory, RunSummary summary, IReadOnlyList<Sample> samples, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, JsonFile), JsonSerializer.Serialize(summary, Json), cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, MarkdownFile), Markdown(summary), cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, SamplesFile), Csv(samples), cancellationToken);
    }

    /// <summary>Reads a run's <c>summary.json</c>.</summary>
    public static async Task<RunSummary> ReadAsync(string directory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, JsonFile);
        if (!File.Exists(path)) throw new LoadTestException($"No {JsonFile} in {directory}.");
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<RunSummary>(stream, Json, cancellationToken)
            ?? throw new LoadTestException($"{path} is empty.");
    }

    /// <summary>The Markdown summary.</summary>
    public static string Markdown(RunSummary s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var md = new StringBuilder();
        md.Append(Invariant, $"# Load test `{s.RunId}`\n\n");
        md.Append("| | |\n|---|---|\n");
        md.Append(Invariant, $"| Scenario | {s.Scenario} ({s.Path}) |\n");
        md.Append(Invariant, $"| Profile | {s.Profile} |\n");
        md.Append(Invariant, $"| Preset | {s.Preset ?? "unknown"} |\n");
        md.Append(Invariant, $"| Broker | {s.Broker ?? "unknown"} |\n");
        md.Append(Invariant, $"| Message store | {s.StoreProvider ?? "unknown"} |\n");
        md.Append(Invariant, $"| Commit | {s.GitCommit ?? "unknown"} |\n");
        md.Append(Invariant, $"| Started | {s.StartedAtUtc:yyyy-MM-dd HH:mm:ss} UTC |\n");
        md.Append(Invariant, $"| Host CPUs | {s.HostCpuCount} |\n");
        md.Append(Invariant, $"| Tool CPU time | {s.ToolCpuSeconds:0.0} s |\n\n");

        md.Append("## Result\n\n");
        md.Append(s.Valid
            ? "- **Valid run**: the tool kept to its schedule.\n"
            : $"- **Invalid run**: {Num(s.SendLagPercent)}% of requests were issued late (more than {Num(s.LagToleranceMs)} ms); the tool, not the target, was the limit.\n");
        md.Append(Invariant, $"- Sent {s.Issued} requests in {Num(s.SendSeconds)} s; crm-api accepted {s.Accepted} ({Num(s.AchievedRate)}/s), {s.FailedRequests} failed. Send lag {Num(s.SendLagPercent)}%.\n");
        if (s.Scenario == "ramp")
        {
            md.Append(s.LastSustainedRate is { } sustained
                ? $"- **Last sustained rate: {Num(sustained)} transactions/s.**\n"
                : "- **No step was sustained.**\n");
            if (s.StoppedAtRate is { } stoppedAt)
                md.Append(Invariant, $"- Stopped at {Num(stoppedAt)}/s; the series that grew most was `{s.StoppedBy ?? "none"}`: {string.Join("; ", s.StopReasons)}.\n");
            else
                md.Append("- Every step was sustained; the ramp ran out of steps before the target did.\n");
        }

        md.Append(s.DrainSeconds is { } drain
            ? $"- Drained in {Num(drain)} s after the last request.\n"
            : "- **Did not drain** before the timeout.\n");
        md.Append(s.HandledPerTransaction is { } handled
            ? $"- Messages per transaction (Monitor feed): {Num(s.PublishedPerTransaction ?? 0)} published, {Num(handled)} handled.\n"
            : "- Messages per transaction: not measured (Monitor feed unavailable, or the run is longer than its hour).\n");
        md.Append('\n');

        md.Append("## Latency (ms)\n\n| | Count | p50 | p95 | p99 | Max |\n|---|---:|---:|---:|---:|---:|\n");
        md.Append(LatencyRow("Round trip: account created → linked (crm-api clock)", s.RoundTripLatency));
        md.Append(LatencyRow("crm-api `POST /api/accounts` response", s.HttpLatency));
        md.Append('\n');

        if (s.Steps.Count > 1 || s.Scenario == "ramp")
        {
            md.Append("## Steps\n\n| Step | Rate/s | Issued | Accepted | Failed | Send lag % | Achieved/s | Round trip p95 ms | Verdict |\n");
            md.Append("|---:|---:|---:|---:|---:|---:|---:|---:|---|\n");
            foreach (var step in s.Steps)
            {
                var verdict = step.Verdict is null ? "n/a" : step.Verdict.Sustained ? "sustained" : "**failed**: " + string.Join("; ", step.Verdict.Reasons);
                md.Append(Invariant, $"| {step.Index + 1} | {Num(step.Rate)} | {step.Issued} | {step.Accepted} | {step.Failed} | {Num(step.SendLagPercent)} | {Num(step.AchievedRate)} | {(step.RoundTripLatency is { } l ? Num(l.P95) : "–")} | {verdict} |\n");
            }

            md.Append('\n');
        }

        md.Append("## Queues\n\n");
        if (s.Queues.Count == 0)
        {
            md.Append("No subscription held a message in any sample.\n");
        }
        else
        {
            md.Append("| Subscription | Peak backlog | Backlog at send end | Drain rate msg/s | Peak dead-letter |\n|---|---:|---:|---:|---:|\n");
            foreach (var queue in s.Queues)
                md.Append(Invariant, $"| `{queue.Queue}` | {queue.PeakActive} | {queue.ActiveAtSendEnd} | {(queue.DrainRate is { } rate ? Num(rate) : "–")} | {queue.PeakDeadLetter} |\n");
        }

        md.Append(Invariant, $"\nPeak erp-api outbox depth: {(s.PeakOutbox is { } outbox ? outbox.ToString(Invariant) : "not read")}.\n\n");

        md.Append("## Correctness\n\n| Check | Result | Detail |\n|---|---|---|\n");
        foreach (var check in s.Checks)
            md.Append(Invariant, $"| {check.Name} | {(check.Passed ? "pass" : "**FAIL**")} | {check.Detail} |\n");
        md.Append('\n');

        var unresolved = s.OutcomesAtEnd.Where(o => o.Failed + o.Deferred + o.Pending + o.DeadLettered > 0 || o.BlockedSessions > 0).ToList();
        if (unresolved.Count > 0)
        {
            md.Append("## Unresolved at the end (Monitor feed)\n\n| Endpoint | Failed | Deferred | Pending | Dead-lettered | Blocked sessions |\n|---|---:|---:|---:|---:|---:|\n");
            foreach (var o in unresolved)
                md.Append(Invariant, $"| {o.EndpointId} | {o.Failed} | {o.Deferred} | {o.Pending} | {o.DeadLettered} | {(o.BlockedSessions?.ToString(Invariant) ?? "–")} |\n");
            md.Append('\n');
        }

        if (s.RequestErrors.Count > 0)
        {
            md.Append("## Request errors\n\n| Error | Count |\n|---|---:|\n");
            foreach (var (error, count) in s.RequestErrors.OrderByDescending(e => e.Value))
                md.Append(Invariant, $"| {error.Replace("|", "\\|", StringComparison.Ordinal)} | {count} |\n");
            md.Append('\n');
        }

        md.Append("## Settings\n\n```text\n").Append(s.Settings?.TrimEnd() ?? "unknown").Append("\n```\n");

        if (s.Notes.Count > 0)
        {
            md.Append("\n## Notes\n\n");
            foreach (var note in s.Notes) md.Append("- ").Append(note).Append('\n');
        }

        return md.ToString();
    }

    /// <summary>
    /// The 5-second series: one row per sample, run counters first, then the active and dead-letter
    /// count of every subscription seen in any sample.
    /// </summary>
    public static string Csv(IReadOnlyList<Sample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var keys = samples.Where(s => s.Broker is not null).SelectMany(s => s.Broker!.Queues.Select(q => q.Key))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var csv = new StringBuilder();
        csv.Append("elapsed_s,phase,step,target_rate,issued,completed,failed,outbox_pending,total_active");
        foreach (var key in keys) csv.Append(',').Append(Field($"{key} active")).Append(',').Append(Field($"{key} dead-letter"));
        csv.Append('\n');
        foreach (var sample in samples)
        {
            var queues = sample.Broker?.Queues.ToDictionary(q => q.Key, StringComparer.Ordinal);
            csv.Append(Invariant, $"{sample.Elapsed.TotalSeconds:0.0},{sample.Phase},{(sample.StepIndex is { } step ? (step + 1).ToString(Invariant) : "")},{Num(sample.TargetRate)},{sample.Issued},{sample.Completed},{sample.Failed},{sample.OutboxPending?.ToString(Invariant)},{sample.TotalActive?.ToString(Invariant)}");
            foreach (var key in keys)
            {
                var queue = queues?.GetValueOrDefault(key);
                csv.Append(',').Append(queue?.Active.ToString(Invariant)).Append(',').Append(queue?.DeadLetter.ToString(Invariant));
            }

            csv.Append('\n');
        }

        return csv.ToString();
    }

    /// <summary>A number with at most two decimals; infinity as "burst".</summary>
    public static string Num(double value) =>
        double.IsPositiveInfinity(value) ? "burst" : value.ToString("0.##", Invariant);

    private static string LatencyRow(string label, LatencySummary? latency) => latency is null
        ? $"| {label} | 0 | – | – | – | – |\n"
        : string.Create(Invariant, $"| {label} | {latency.Count} | {Num(latency.P50)} | {Num(latency.P95)} | {Num(latency.P99)} | {Num(latency.Max)} |\n");

    private static string Field(string value) =>
        value.IndexOfAny([',', '"', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
}
