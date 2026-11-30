using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Injection;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Reporting;
using CrmErpDemo.LoadTest.Scenarios;
using CrmErpDemo.LoadTest.Targets;
using Microsoft.Extensions.Configuration;
using Spectre.Console;

namespace CrmErpDemo.LoadTest;

/// <summary>Everything <c>run</c> takes from the command line.</summary>
internal sealed record RunOptions(
    string Profile,
    string Scenario,
    string Path,
    ScenarioOptions Shape,
    IReadOnlyList<string> Countries,
    int Connections,
    TimeSpan RequestTimeout,
    TimeSpan LagTolerance,
    TimeSpan SampleInterval,
    TimeSpan DrainTimeout,
    string OutputDirectory,
    string? RunId);

/// <summary>
/// Runs one scenario end to end: checks the target, sends on schedule while sampling, drains, reads
/// the run back from crm-api and erp-api, checks correctness and writes the report.
/// </summary>
internal static class LoadTestRunner
{
    /// <summary>Exit code of a run whose checks failed or that the tool itself limited.</summary>
    public const int ExitChecksFailed = 2;

    /// <summary>Loads the tool's configuration: user-secrets, then environment variables.</summary>
    public static IConfiguration LoadConfiguration() => new ConfigurationBuilder()
        .AddUserSecrets(typeof(LoadTestRunner).Assembly, optional: true)
        .AddEnvironmentVariables()
        .Build();

    /// <summary>A new run id: UTC time to the second and four random hex digits.</summary>
    public static string NewRunId() =>
        DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + RandomNumberGenerator.GetHexString(4, lowercase: true);

    /// <summary>Runs the scenario. <paramref name="stopSending"/> ends sending early (first Ctrl+C) and still drains and reports.</summary>
    public static async Task<int> RunAsync(RunOptions options, CancellationToken stopSending, CancellationToken abort)
    {
        if (options.Path != "roundtrip")
            throw new LoadTestException($"Path '{options.Path}': this version runs the roundtrip path; the pipeline path arrives with PR 2.");
        var runId = options.RunId ?? NewRunId();
        if (!LoadTestSettings.IsValidRunId(runId))
            throw new LoadTestException("--run-id must be 1 to 32 letters or digits.");

        var schedule = ScenarioCatalog.Build(options.Scenario, options.Shape);
        var profile = TargetProfile.Resolve(options.Profile, LoadConfiguration());
        var notes = new List<string>();

        using var crmLoad = TargetHttp.ForApi(profile.CrmApi, profile, options.Connections, options.RequestTimeout);
        using var crmProbe = TargetHttp.ForApi(profile.CrmApi, profile, 2, TimeSpan.FromMinutes(5));
        using var erpProbe = TargetHttp.ForApi(profile.ErpApi, profile, 4, TimeSpan.FromSeconds(30));
        using var opsHttp = TargetHttp.ForNimbusOps(profile);
        var api = new TargetApiClient(crmProbe, erpProbe);
        var monitor = new MonitorFeedClient(opsHttp);
        var broker = ServiceBusBrokerObserver.Create(profile);

        // Preflight: never production, the switch must be on, and every observer must answer once.
        AnsiConsole.MarkupLine($"[grey]Checking the [bold]{profile.Name}[/] target…[/]");
        var statusAtStart = await Preflight("nimbus-ops Monitor feed", () => monitor.GetStatusAsync(abort));
        ProductionGuard.EnsureNotProduction(statusAtStart.Environment);
        var info = await api.EnsureEnabledAsync(abort);
        var brokerName = await Preflight("Service Bus administration", () => broker.DescribeAsync(abort));
        var brokerAtStart = await Preflight("Service Bus administration", () => broker.ReadAsync(abort));
        var outboxAtStart = await Preflight("erp-api outbox", () => api.GetOutboxAsync(abort));
        var waiting = brokerAtStart.Queues.Sum(q => q.Active);
        if (waiting > 0) notes.Add($"{waiting} messages were already waiting on the broker when the run started.");
        if (outboxAtStart.Pending > 0) notes.Add($"{outboxAtStart.Pending} outbox rows were already pending when the run started.");
        if (statusAtStart.Endpoints.Sum(e => e.Failed + e.DeadLettered) is var unresolved and > 0)
            notes.Add($"{unresolved} Failed or dead-lettered messages were unresolved before the run; the checks count only new ones.");

        AnsiConsole.MarkupLine(
            $"Run [bold]{runId}[/]: [bold]{options.Scenario}[/] on the {options.Path} path, {Markup.Escape(Describe(schedule))}; " +
            $"preset [bold]{Markup.Escape(info.Preset ?? "unknown")}[/], broker {Markup.Escape(brokerName)}, store {Markup.Escape(info.StoreProvider ?? "unknown")}.");

        var clock = new StopwatchClock();
        var log = new RequestLog();
        var injector = new RoundTripInjector(crmLoad, runId, options.Countries, clock, log);
        var scheduler = new OpenLoopScheduler(clock, options.LagTolerance);
        var requests = new ConcurrentBag<Task>();
        var dispatches = new List<(RateStep Step, StepDispatch Dispatch, StepVerdict? Verdict)>();
        StepVerdict? failedStep = null;

        await using var sampler = new Sampler(clock, options.SampleInterval, broker, api, monitor, log, PrintSample);
        var startedAt = DateTimeOffset.UtcNow;
        sampler.Start();
        long sequence = 0;
        foreach (var step in schedule.Steps)
        {
            sampler.SetSending(step.Index, step.Rate);
            AnsiConsole.MarkupLine($"[bold]Step {step.Index + 1}/{schedule.Steps.Count}[/]: {Markup.Escape(step.ToString())}");
            var dispatch = await scheduler.RunStepAsync(step, sequence, slot => requests.Add(injector.Fire(slot, abort)), stopSending);
            sequence += dispatch.Issued;

            StepVerdict? verdict = null;
            if (!step.IsBurst && !dispatch.Stopped)
            {
                verdict = StopRule.Evaluate(step, dispatch, log.StatsFor(step.Index), sampler.Samples, StopRuleOptions.Default);
                AnsiConsole.MarkupLine(verdict.Sustained
                    ? $"  [green]sustained[/] (largest growth {ReportWriter.Num(verdict.Growth)} in {Markup.Escape(verdict.GrowingSeries ?? "none")}, limit {ReportWriter.Num(verdict.Threshold)})"
                    : $"  [red]not sustained[/]: {Markup.Escape(string.Join("; ", verdict.Reasons))}");
            }

            dispatches.Add((step, dispatch, verdict));
            if (dispatch.Stopped)
            {
                notes.Add($"Sending was stopped by hand during step {step.Index + 1}.");
                break;
            }

            if (options.Scenario == "ramp" && verdict is { Sustained: false })
            {
                failedStep = verdict;
                break;
            }
        }

        var sendEnd = clock.Elapsed;
        AnsiConsole.MarkupLine($"[grey]Sending done; waiting for {log.InFlight} requests in flight…[/]");
        await Task.WhenAll(requests);

        sampler.SetDraining();
        AnsiConsole.MarkupLine($"[grey]Draining (timeout {options.DrainTimeout.TotalMinutes:0.#} min)…[/]");
        var drainedAt = await WaitForDrainAsync(sampler, clock, sendEnd, options.DrainTimeout, abort);
        await sampler.StopAsync();
        var endedAt = DateTimeOffset.UtcNow;

        // Read the run back once, now that it has drained.
        var crmRun = await Optional("crm-api run report", () => api.GetCrmRunAsync(runId, abort), notes, abort);
        var erpRun = await Optional("erp-api run report", () => api.GetErpRunAsync(runId, abort), notes, abort);
        var statusAtEnd = await Optional("Monitor feed", () => monitor.GetStatusAsync(abort), notes, abort);
        var metrics = await ReadMetricsAsync(monitor, endedAt, notes, abort);
        var brokerAtEnd = sampler.Samples.LastOrDefault(s => s.Broker is not null)?.Broker;
        foreach (var (observer, error) in sampler.ObserverErrors)
            notes.Add($"The {observer} observer failed at least once; last error: {error}");

        var totals = log.Totals();
        var records = log.Records;
        var issued = dispatches.Sum(d => d.Dispatch.Issued);
        var lagged = dispatches.Sum(d => d.Dispatch.Lagged);
        var lagPercent = issued == 0 ? 0 : 100.0 * lagged / issued;
        var sendSeconds = SendSeconds(dispatches, records, schedule);
        var (published, handled) = metrics is null ? (null, null) : RunAnalysis.PerTransaction(metrics, startedAt, endedAt, totals.Accepted);
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(
            totals.Accepted,
            crmRun,
            erpRun,
            CorrectnessChecks.NewDeadLetters(brokerAtStart, brokerAtEnd),
            CorrectnessChecks.NewOutcomes(statusAtStart.Endpoints, statusAtEnd?.Endpoints, e => e.DeadLettered),
            CorrectnessChecks.NewOutcomes(statusAtStart.Endpoints, statusAtEnd?.Endpoints, e => e.Failed),
            ExpectedFailed: 0,
            Drained: drainedAt is not null));

        var latencyBySequence = crmRun?.Latencies.ToDictionary(l => l.Sequence, l => l.LatencyMs) ?? [];
        var lastSustained = dispatches.Where(d => d.Verdict is { Sustained: true }).Select(d => (double?)d.Step.Rate).LastOrDefault();
        var summary = new RunSummary
        {
            RunId = runId,
            Scenario = options.Scenario,
            Path = options.Path,
            Profile = profile.Name,
            Preset = info.Preset,
            Settings = info.Settings,
            Broker = brokerName,
            StoreProvider = info.StoreProvider,
            GitCommit = GitCommit(),
            HostCpuCount = Environment.ProcessorCount,
            ToolCpuSeconds = Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds,
            StartedAtUtc = startedAt,
            SendSeconds = sendSeconds,
            DrainSeconds = drainedAt is { } drained ? (drained - sendEnd).TotalSeconds : null,
            Issued = issued,
            Accepted = totals.Accepted,
            FailedRequests = totals.Failed,
            RequestErrors = log.Errors,
            SendLagPercent = lagPercent,
            LagToleranceMs = options.LagTolerance.TotalMilliseconds,
            Valid = lagPercent < StopRuleOptions.Default.MaxSendLagPercent,
            AchievedRate = sendSeconds > 0 ? totals.Accepted / sendSeconds : 0,
            LastSustainedRate = options.Scenario == "ramp" ? lastSustained : null,
            StoppedAtRate = failedStep?.Rate,
            StoppedBy = failedStep?.GrowingSeries,
            StopReasons = failedStep?.Reasons ?? [],
            Steps = dispatches.Select(d => StepSummary(d.Step, d.Dispatch, d.Verdict, log, records, latencyBySequence)).ToList(),
            PublishedPerTransaction = published,
            HandledPerTransaction = handled,
            RoundTripLatency = Percentiles.Summarize(latencyBySequence.Values),
            HttpLatency = Percentiles.Summarize(records.Where(r => r.Accepted).Select(r => r.DurationMs)),
            Created = crmRun?.Created,
            Linked = crmRun?.Linked,
            Queues = RunAnalysis.Queues(sampler.Samples, sendEnd),
            PeakOutbox = RunAnalysis.PeakOutbox(sampler.Samples),
            Checks = checks,
            OutcomesAtEnd = statusAtEnd?.Endpoints ?? [],
            Notes = notes,
        };

        var directory = System.IO.Path.Combine(options.OutputDirectory, runId);
        await ReportWriter.WriteAsync(directory, summary, sampler.Samples, CancellationToken.None);
        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Text(ReportWriter.Markdown(summary)));
        AnsiConsole.MarkupLine($"[grey]Wrote {Markup.Escape(System.IO.Path.GetFullPath(directory))}[/]");
        return summary.Valid && checks.All(c => c.Passed) ? 0 : ExitChecksFailed;
    }

    private static StepSummary StepSummary(
        RateStep step, StepDispatch dispatch, StepVerdict? verdict, RequestLog log, IReadOnlyList<RequestRecord> records,
        Dictionary<long, double> latencyBySequence)
    {
        var stats = log.StatsFor(step.Index);
        double seconds;
        if (step.IsBurst)
        {
            // A burst's intake: from its start to the last response.
            var last = records.Where(r => r.StepIndex == step.Index).Select(r => r.Completed).DefaultIfEmpty(dispatch.EndedAt).Max();
            seconds = (last - dispatch.StartedAt).TotalSeconds;
        }
        else
        {
            seconds = (dispatch.EndedAt - dispatch.StartedAt).TotalSeconds;
        }

        var latencies = Enumerable.Range(0, (int)dispatch.Issued)
            .Select(i => dispatch.FirstSequence + i)
            .Where(latencyBySequence.ContainsKey)
            .Select(s => latencyBySequence[s]);
        return new StepSummary(
            step.Index, step.Rate, stats.Issued, stats.Accepted, stats.Failed, dispatch.LagPercent,
            seconds > 0 ? stats.Accepted / seconds : 0, verdict, Percentiles.Summarize(latencies));
    }

    private static double SendSeconds(
        List<(RateStep Step, StepDispatch Dispatch, StepVerdict? Verdict)> dispatches, IReadOnlyList<RequestRecord> records, RateSchedule schedule)
    {
        if (dispatches.Count == 0) return 0;
        var start = dispatches[0].Dispatch.StartedAt;
        var end = schedule.Shape == "burst"
            ? records.Select(r => r.Completed).DefaultIfEmpty(dispatches[^1].Dispatch.EndedAt).Max()
            : dispatches[^1].Dispatch.EndedAt;
        return (end - start).TotalSeconds;
    }

    // Drained: two samples in a row after sending stopped with every subscription, every topic's
    // scheduled messages (retries waiting to be enqueued) and the outbox empty.
    private static async Task<TimeSpan?> WaitForDrainAsync(Sampler sampler, StopwatchClock clock, TimeSpan sendEnd, TimeSpan timeout, CancellationToken abort)
    {
        var deadline = clock.Elapsed + timeout;
        while (clock.Elapsed < deadline)
        {
            var drain = sampler.Samples.Where(s => s.Elapsed >= sendEnd).ToList();
            for (var i = 1; i < drain.Count; i++)
            {
                if (IsEmpty(drain[i - 1]) && IsEmpty(drain[i]))
                    return drain[i - 1].Elapsed;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), abort);
        }

        return null;

        static bool IsEmpty(Sample sample) =>
            sample.TotalActive == 0 && sample.Broker!.ScheduledByTopic.Values.Sum() == 0 && sample.OutboxPending == 0;
    }

    // The Monitor feed recomputes its metrics every 30 s or so; wait once for a read taken after the run.
    private static async Task<IReadOnlyList<MonitorMinute>?> ReadMetricsAsync(MonitorFeedClient monitor, DateTimeOffset endedAt, List<string> notes, CancellationToken abort)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var (generatedAt, lastHour) = await monitor.GetMetricsAsync(abort);
                if (generatedAt >= endedAt || attempt == 1) return lastHour;
            }
            catch (Exception exception) when (exception is HttpRequestException or LoadTestException or TaskCanceledException)
            {
                notes.Add($"The Monitor feed metrics could not be read: {exception.Message}");
                return null;
            }

            await Task.Delay(TimeSpan.FromSeconds(35), abort);
        }

        return null;
    }

    private static async Task<T> Preflight<T>(string what, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (LoadTestException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new LoadTestException($"The {what} did not answer: {exception.Message}", exception);
        }
    }

    // A read that fails or times out (HttpClient reports a timeout as a cancellation) becomes a note,
    // so the run still writes its report; only an abort ends it.
    private static async Task<T?> Optional<T>(string what, Func<Task<T>> read, List<string> notes, CancellationToken abort)
        where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception exception) when (!abort.IsCancellationRequested)
        {
            notes.Add($"The {what} could not be read: {exception.Message}");
            return null;
        }
    }

    private static string Describe(RateSchedule schedule) => schedule.Shape switch
    {
        "steps" => $"{schedule.Steps.Count} steps of {schedule.Steps[0].Duration.TotalSeconds:0} s from {ReportWriter.Num(schedule.Steps[0].Rate)}/s to {ReportWriter.Num(schedule.Steps[^1].Rate)}/s",
        _ => schedule.Steps[0].ToString(),
    };

    private static void PrintSample(Sample sample)
    {
        var largest = sample.Broker?.Queues.OrderByDescending(q => q.Active).FirstOrDefault(q => q.Active > 0);
        var backlog = sample.TotalActive is { } total
            ? total == 0 ? "backlog 0" : $"backlog {total} (largest {largest?.Key} {largest?.Active})"
            : "backlog ?";
        var where = sample.StepIndex is { } step ? $"step {step + 1} {ReportWriter.Num(sample.TargetRate)}/s" : sample.Phase;
        AnsiConsole.MarkupLine(Markup.Escape(string.Create(
            CultureInfo.InvariantCulture,
            $"{sample.Elapsed.TotalSeconds,7:0}s  {where,-16} sent {sample.Issued} ok {sample.Completed - sample.Failed} failed {sample.Failed} in flight {sample.Issued - sample.Completed}  {backlog}  outbox {(sample.OutboxPending?.ToString(CultureInfo.InvariantCulture) ?? "?")}")));
    }

    private static string? GitCommit()
    {
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", "rev-parse --short HEAD")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (git is null) return null;
            var output = git.StandardOutput.ReadToEnd().Trim();
            return git.WaitForExit(5000) && git.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
