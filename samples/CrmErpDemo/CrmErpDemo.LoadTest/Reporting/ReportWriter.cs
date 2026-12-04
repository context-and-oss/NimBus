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
        if (s.PipelineMessages is { } messages) md.Append(Invariant, $"| Messages | {messages} |\n");
        if (s.PipelineSink is { } sink) md.Append(Invariant, $"| Sink | {sink} |\n");

        if (s.ErpDelayMs is { } erpDelay) md.Append(Invariant, $"| ERP processing delay | {erpDelay} ms per message |\n");
        md.Append(Invariant, $"| Commit | {s.GitCommit ?? "unknown"} |\n");
        md.Append(Invariant, $"| Started | {s.StartedAtUtc:yyyy-MM-dd HH:mm:ss} UTC |\n");
        md.Append(Invariant, $"| Host CPUs | {s.HostCpuCount} |\n");
        md.Append(Invariant, $"| Tool CPU time | {s.ToolCpuSeconds:0.0} s |\n\n");

        md.Append("## Result\n\n");
        md.Append(s.Valid
            ? "- **Valid run**: the tool kept to its schedule.\n"
            : $"- **Invalid run**: {Num(s.SendLagPercent)}% of requests were sent late (more than {Num(s.LagToleranceMs)} ms after they were due), so the scheduled rate was not offered. {LagCause(s)}\n");
        var pipeline = s.Path == "pipeline";
        md.Append(pipeline
            ? string.Create(Invariant, $"- Published {s.Issued} messages in {Num(s.SendSeconds)} s; the broker accepted {s.Accepted} ({Num(s.AchievedRate)}/s), {s.FailedRequests} failed; the sink handled {s.Handled?.ToString(Invariant) ?? "an unknown number"}. Send lag {Num(s.SendLagPercent)}%: {Num(s.SchedulerLagPercent)}% issued late by the scheduler, the rest waiting for a publish slot or for an earlier publish of their session.\n")
            : string.Create(Invariant, $"- Sent {s.Issued} requests in {Num(s.SendSeconds)} s; crm-api accepted {s.Accepted} ({Num(s.AchievedRate)}/s), {s.FailedRequests} failed. Send lag {Num(s.SendLagPercent)}%: {Num(s.SchedulerLagPercent)}% issued late by the scheduler, the rest waiting for a free connection.\n"));
        if (s.Storm is { } storm)
            md.Append(Invariant, $"- **Storm**: ERP error mode was on from {Num(storm.FromSeconds)} s to {Num(storm.ToSeconds)} s, failing {Num(storm.FailureRate * 100)}% of the messages the ERP adapter handled (reason: {storm.Reason ?? "erp-api's default"}).\n");
        if (s.Scenario == "ramp")
        {
            md.Append(s.LastSustainedRate is { } sustained
                ? $"- **Last sustained rate: {Num(sustained)} transactions/s.**\n"
                : "- **No step was sustained.**\n");
            if (s.StoppedAtRate is { } unjudgedAt && s.StoppedWithoutVerdict)
                md.Append(Invariant, $"- **Stopped at {Num(unjudgedAt)}/s without a verdict**: the step could not be judged ({string.Join("; ", s.StopReasons)}). The target did not fail it; the last sustained rate is only the highest rate this run could confirm.\n");
            else if (s.StoppedAtRate is { } stoppedAt)
                md.Append(Invariant, $"- Stopped at {Num(stoppedAt)}/s; the series that grew most was `{s.StoppedBy ?? "none"}`: {string.Join("; ", s.StopReasons)}.\n");
            else
                md.Append("- Every step was sustained; the ramp ran out of steps before the target did.\n");
        }

        // A run of one measured step has no steps table, so its verdict is said here.
        if (s.Scenario != "ramp" && s.Steps is [{ Verdict: { } only }])
        {
            md.Append(only switch
            {
                { Sustained: true } => "- The rate was sustained: no backlog grew beyond its limit.\n",
                { Inconclusive: true } => $"- **The rate could not be judged**: {string.Join("; ", only.Reasons)}.\n",
                _ => $"- **The rate was not sustained**: {string.Join("; ", only.Reasons)}.\n",
            });
        }

        md.Append(s.DrainSeconds is { } drain
            ? $"- Drained in {Num(drain)} s after the last {(pipeline ? "publish" : "request")}.\n"
            : "- **Did not drain** before the timeout.\n");
        md.Append(s.HandledPerTransaction is { } handled
            ? $"- Messages per transaction, estimated: {Num(s.PublishedPerTransaction ?? 0)} published, {Num(handled)} handled. " +
              "From the Monitor feed's per-minute totals over the run's minutes, so it includes any other traffic in those minutes.\n"
            : "- Messages per transaction: not estimated (Monitor feed unavailable, or the run is longer than its hour).\n");
        md.Append('\n');

        md.Append("## Latency (ms)\n\n| | Count | p50 | p95 | p99 | Max |\n|---|---:|---:|---:|---:|---:|\n");
        md.Append(LatencyRow(pipeline ? "End to end: published → handled by the sink (tool clock)" : "Round trip: account created → linked (crm-api clock)", s.RoundTripLatency));
        md.Append(LatencyRow(pipeline ? "Publish call" : "crm-api request response", s.HttpLatency));
        md.Append('\n');

        var latencyName = pipeline ? "End to end" : "Round trip";
        if (s.LatencyOverTime.Count(w => w.Latency is not null) > 1 && s.SendSeconds >= 120)
        {
            md.Append(Invariant, $"### {latencyName} over the run\n\nBy when each transaction was due. A value that keeps rising is drift.\n\n");
            md.Append("| Due between (s) | Count | p50 | p95 | Max |\n|---|---:|---:|---:|---:|\n");
            foreach (var window in s.LatencyOverTime)
            {
                md.Append(window.Latency is { } w
                    ? string.Create(Invariant, $"| {Num(window.FromSeconds)} to {Num(window.ToSeconds)} | {w.Count} | {Num(w.P50)} | {Num(w.P95)} | {Num(w.Max)} |\n")
                    : string.Create(Invariant, $"| {Num(window.FromSeconds)} to {Num(window.ToSeconds)} | 0 | – | – | – |\n"));
            }

            md.Append('\n');
        }

        if (s.Steps.Count > 1 || s.Scenario == "ramp")
        {
            var monitorTimed = s.Steps.Any(step => step.MonitorRead is not null) && s.Scenario == "data-volume";
            md.Append(Invariant, $"## Steps\n\n| Step | Rate/s | Issued | Accepted | Failed | Send lag % | Achieved/s | {latencyName} p50 ms | {latencyName} p95 ms | Peak backlog |{(monitorTimed ? " Monitor feed read p50 / max ms |" : "")} Verdict |\n");
            md.Append(Invariant, $"|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|{(monitorTimed ? "---:|" : "")}---|\n");
            foreach (var step in s.Steps)
            {
                var verdict = step.Verdict switch
                {
                    null => "n/a",
                    { Sustained: true } => "sustained",
                    { Inconclusive: true } => "**not judged**: " + string.Join("; ", step.Verdict.Reasons),
                    _ => "**failed**: " + string.Join("; ", step.Verdict.Reasons),
                };
                if (step.Verdict is { MinimumLimitApplied: true }) verdict += " (one-message minimum limit)";
                var monitorCell = monitorTimed ? step.MonitorRead is { } m ? $" {Num(m.P50)} / {Num(m.Max)} |" : " – |" : "";
                md.Append(Invariant, $"| {step.Index + 1}{(step.Label is null ? "" : ": " + step.Label)} | {Num(step.Rate)} | {step.Issued} | {step.Accepted} | {step.Failed} | {Num(step.SendLagPercent)} | {Num(step.AchievedRate)} | {(step.RoundTripLatency is { } l ? Num(l.P50) : "–")} | {(step.RoundTripLatency is { } l95 ? Num(l95.P95) : "–")} | {step.PeakBacklog?.ToString(Invariant) ?? "–"} |{monitorCell} {verdict} |\n");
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
            md.Append("| Subscription | Peak backlog | Backlog at send end | Observed drain rate msg/s | Peak dead-letter |\n|---|---:|---:|---:|---:|\n");
            foreach (var queue in s.Queues)
                md.Append(Invariant, $"| `{queue.Queue}` | {queue.PeakActive} | {queue.ActiveAtSendEnd} | {(queue.DrainRate is { } rate ? Rate(rate) : "–")} | {queue.PeakDeadLetter} |\n");
            md.Append(Invariant, $"\nThe observed drain rate is how fast the backlog fell from its largest value after sending stopped. It is the subscription's ceiling only when nothing upstream still fed it; otherwise it is a lower bound. A dash means fewer than {Analysis.RunAnalysis.MinimumDrainBacklog} messages were waiting, too few to measure.\n");
        }

        md.Append(pipeline
            ? "\n"
            : string.Create(Invariant, $"\nPeak erp-api outbox depth: {(s.PeakOutbox is { } outbox ? outbox.ToString(Invariant) : "not read")}.\n\n"));

        var peaks = s.PeakOutcomes.Where(o => o.Failed + o.Deferred + o.Pending + o.DeadLettered > 0 || o.BlockedSessions > 0).ToList();
        if (peaks.Count > 0)
        {
            md.Append("## Peak unresolved during the run (Monitor feed)\n\nThe largest count any sample saw, per endpoint, less what was there before the run.\n\n");
            md.Append("| Endpoint | Failed | Deferred | Pending | Dead-lettered | Blocked sessions |\n|---|---:|---:|---:|---:|---:|\n");
            foreach (var o in peaks)
                md.Append(Invariant, $"| {o.EndpointId} | {o.Failed} | {o.Deferred} | {o.Pending} | {o.DeadLettered} | {(o.BlockedSessions?.ToString(Invariant) ?? "–")} |\n");
            md.Append('\n');
        }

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

        md.Append("## Settings\n\n```text\n").Append(s.Settings?.TrimEnd() ?? "unknown");
        if (s.PipelineMessages is { } settingsMessages) md.Append("\nMessages: ").Append(settingsMessages);
        if (s.PipelineSink is { } settingsSink) md.Append("\nSink: ").Append(settingsSink);
        md.Append("\n```\n");

        if (s.Notes.Count > 0)
        {
            md.Append("\n## Notes\n\n");
            foreach (var note in s.Notes) md.Append("- ").Append(note).Append('\n');
        }

        return md.ToString();
    }

    /// <summary>The columns every row of <c>samples.csv</c> starts with.</summary>
    public const string CsvFixedColumns =
        "elapsed_s,phase,step,target_rate,issued,completed,failed,outbox_pending,outbox_parked,total_active,total_scheduled";

    /// <summary>
    /// The 5-second series: one row per sample. Run counters and totals first, then for every
    /// subscription seen in any sample its active and dead-letter count, for every topic its
    /// scheduled count (Service Bus counts scheduled messages per topic, not per subscription), and
    /// for every endpoint the Monitor feed's Failed, Deferred, Pending, dead-lettered and
    /// blocked-session counts. A cell is empty when that observer gave no answer for the sample.
    /// </summary>
    public static string Csv(IReadOnlyList<Sample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var keys = samples.Where(s => s.Broker is not null).SelectMany(s => s.Broker!.Queues.Select(q => q.Key))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var topics = samples.Where(s => s.Broker is not null).SelectMany(s => s.Broker!.ScheduledByTopic.Keys)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var endpoints = samples.Where(s => s.Endpoints is not null).SelectMany(s => s.Endpoints!.Select(e => e.EndpointId))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        // Two columns newer than the recorded series: written only when a sample has them, so a
        // series read back from an older file is written out as it was.
        var monitorTimed = samples.Any(s => s.MonitorReadMs is not null);
        var sink = samples.Any(s => s.SinkHandled is not null);
        var csv = new StringBuilder();
        csv.Append(CsvFixedColumns);
        foreach (var key in keys) csv.Append(',').Append(Field($"{key} active")).Append(',').Append(Field($"{key} dead-letter"));
        foreach (var topic in topics) csv.Append(',').Append(Field($"{topic} scheduled"));
        foreach (var endpoint in endpoints)
        {
            foreach (var column in MonitorColumns) csv.Append(',').Append(Field($"{endpoint} {column}"));
        }

        if (monitorTimed) csv.Append(",monitor_read_ms");
        if (sink) csv.Append(",sink_handled");
        csv.Append('\n');
        foreach (var sample in samples)
        {
            var queues = sample.Broker?.Queues.ToDictionary(q => q.Key, StringComparer.Ordinal);
            var outcomes = sample.Endpoints?.ToDictionary(e => e.EndpointId, StringComparer.Ordinal);
            csv.Append(Invariant, $"{sample.Elapsed.TotalSeconds:0.0},{sample.Phase},{(sample.StepIndex is { } step ? (step + 1).ToString(Invariant) : "")},{Num(sample.TargetRate)},{sample.Issued},{sample.Completed},{sample.Failed},{sample.OutboxPending?.ToString(Invariant)},{sample.OutboxParked?.ToString(Invariant)},{sample.TotalActive?.ToString(Invariant)},{sample.TotalScheduled?.ToString(Invariant)}");
            foreach (var key in keys)
            {
                var queue = queues?.GetValueOrDefault(key);
                csv.Append(',').Append(queue?.Active.ToString(Invariant)).Append(',').Append(queue?.DeadLetter.ToString(Invariant));
            }

            foreach (var topic in topics)
                csv.Append(',').Append(sample.Broker is { } broker && broker.ScheduledByTopic.TryGetValue(topic, out var scheduled) ? scheduled.ToString(Invariant) : "");

            foreach (var endpoint in endpoints)
            {
                var o = outcomes?.GetValueOrDefault(endpoint);
                csv.Append(',').Append(o?.Failed.ToString(Invariant)).Append(',').Append(o?.Deferred.ToString(Invariant))
                    .Append(',').Append(o?.Pending.ToString(Invariant)).Append(',').Append(o?.DeadLettered.ToString(Invariant))
                    .Append(',').Append(o?.BlockedSessions?.ToString(Invariant));
            }

            if (monitorTimed) csv.Append(',').Append(sample.MonitorReadMs?.ToString("0.#", Invariant));
            if (sink) csv.Append(',').Append(sample.SinkHandled?.ToString(Invariant));
            csv.Append('\n');
        }

        return csv.ToString();
    }

    /// <summary>The per-endpoint Monitor feed columns of <c>samples.csv</c>, in order.</summary>
    public static readonly IReadOnlyList<string> MonitorColumns = ["failed", "deferred", "pending", "dead-lettered", "blocked-sessions"];

    /// <summary>A number with at most two decimals; infinity as "burst".</summary>
    public static string Num(double value) =>
        double.IsPositiveInfinity(value) ? "burst" : value.ToString("0.##", Invariant);

    /// <summary>
    /// A rate for a table. Below one per second it keeps two significant digits, so a slow
    /// consumer's 0.025 msg/s is not rounded to 0.03.
    /// </summary>
    public static string Rate(double value) =>
        value is > 0 and < 1 ? value.ToString("G2", Invariant) : Num(value);

    // Which half of the lag was larger decides what to tell the reader to do about it.
    private static string LagCause(RunSummary s) => s.SchedulerLagPercent * 2 >= s.SendLagPercent
        ? "The tool, not the target, was the limit: the scheduler itself issued most of them late."
        : s.Path == "pipeline"
            ? "Most of them waited for a publish slot, or for an earlier publish of their session to finish: publishes took longer than the schedule allowed, so they, not the schedule, set the rate. Raise --connections, or with a fixed number of sessions spread the rate over more of them (--sessions)."
            : s.Scenario == "hot-session"
                ? "Most of them waited for a free connection to crm-api, or for an earlier request of their account to be answered: one account's requests go out one after another, so an account takes at most one request per response time. Lower --rate or spread it over more accounts (--sessions)."
                : "Most of them waited for a free connection to crm-api: every connection was busy with a slow response, so the responses, not the schedule, set the rate. Raise --connections to keep offering the load.";

    private static string LatencyRow(string label, LatencySummary? latency) => latency is null
        ? $"| {label} | 0 | – | – | – | – |\n"
        : string.Create(Invariant, $"| {label} | {latency.Count} | {Num(latency.P50)} | {Num(latency.P95)} | {Num(latency.P99)} | {Num(latency.Max)} |\n");

    private static string Field(string value) =>
        value.IndexOfAny([',', '"', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
}
