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
    string? RunId)
{
    /// <summary>Refuses options that would hang or misdirect a run, before anything is contacted.</summary>
    public void Validate()
    {
        if (Path != "roundtrip")
            throw new LoadTestException($"Path '{Path}': this version runs the roundtrip path; the pipeline path arrives with PR 2.");
        if (RunId is not null && !LoadTestSettings.IsValidRunId(RunId))
            throw new LoadTestException($"--run-id '{RunId}' is not usable. {LoadTestSettings.RunIdRule}");
        if (SampleInterval <= TimeSpan.Zero)
            throw new LoadTestException("--sample-interval must be longer than zero.");
    }
}

/// <summary>What a run talks to. <see cref="LoadTestRunner.RunAsync(RunOptions, CancellationToken, CancellationToken)"/> builds it from a profile; tests pass stand-ins.</summary>
/// <param name="Name">The profile's name, for the report.</param>
/// <param name="CrmLoad">The client the requests go out on, limited to the run's connections.</param>
/// <param name="Api">The load-test routes of crm-api and erp-api.</param>
/// <param name="Monitor">The nimbus-ops Monitor feed.</param>
/// <param name="Broker">The broker's runtime counts.</param>
internal sealed record RunTarget(string Name, HttpClient CrmLoad, TargetApiClient Api, MonitorFeedClient Monitor, IBrokerObserver Broker)
{
    /// <summary>How long to wait before asking a stale or unreachable Monitor feed again at the end of a run.</summary>
    public TimeSpan MonitorRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
}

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
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var profile = TargetProfile.Resolve(options.Profile, LoadConfiguration());

        using var crmLoad = TargetHttp.ForApi(profile.CrmApi, profile, options.Connections, options.RequestTimeout);
        using var crmProbe = TargetHttp.ForApi(profile.CrmApi, profile, 2, TimeSpan.FromMinutes(5));
        using var erpProbe = TargetHttp.ForApi(profile.ErpApi, profile, 4, TimeSpan.FromSeconds(30));
        using var opsHttp = TargetHttp.ForNimbusOps(profile);
        var target = new RunTarget(
            profile.Name, crmLoad, new TargetApiClient(crmProbe, erpProbe), new MonitorFeedClient(opsHttp), ServiceBusBrokerObserver.Create(profile));
        return await RunAsync(options, target, stopSending, abort);
    }

    /// <summary>Runs the scenario against <paramref name="target"/>.</summary>
    public static async Task<int> RunAsync(RunOptions options, RunTarget target, CancellationToken stopSending, CancellationToken abort)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(target);
        options.Validate();
        var runId = options.RunId ?? NewRunId();
        var schedule = ScenarioCatalog.Build(options.Scenario, options.Shape);
        var notes = new List<string>();
        var (profile, crmLoad, api, monitor, broker) = target;

        // Preflight: never production, the switch must be on, and every observer must answer once.
        AnsiConsole.MarkupLine($"[grey]Checking the [bold]{profile}[/] target…[/]");
        var statusAtStart = await Preflight("nimbus-ops Monitor feed", () => monitor.GetStatusAsync(abort));
        ProductionGuard.EnsureNotProduction(statusAtStart.Environment);
        if (statusAtStart.Stale)
        {
            throw new LoadTestException(
                "The nimbus-ops Monitor feed is stale: its own read of the message store failed, and it is serving an earlier value. " +
                "The run would have no baseline for its Failed and dead-letter checks. Check nimbus-ops and try again.");
        }
        var info = await api.EnsureEnabledAsync(abort);
        var brokerName = await Preflight("Service Bus administration", () => broker.DescribeAsync(abort));
        var brokerAtStart = await Preflight("Service Bus administration", () => broker.ReadAsync(abort));
        var outboxAtStart = await Preflight("erp-api outbox", () => api.GetOutboxAsync(abort));
        var waiting = brokerAtStart.Queues.Sum(q => q.Active);
        if (waiting > 0) notes.Add($"{waiting} messages were already waiting on the broker when the run started.");
        if (outboxAtStart.Pending > 0) notes.Add($"{outboxAtStart.Pending} outbox rows were already pending when the run started.");
        if (outboxAtStart.Parked > 0) notes.Add($"{outboxAtStart.Parked} outbox rows were already parked when the run started; the check counts only new ones.");
        if (statusAtStart.Endpoints.Sum(e => e.Failed + e.DeadLettered) is var unresolved and > 0)
            notes.Add($"{unresolved} Failed or dead-lettered messages were unresolved before the run; the checks count only new ones.");

        AnsiConsole.MarkupLine(
            $"Run [bold]{runId}[/]: [bold]{options.Scenario}[/] on the {options.Path} path, {Markup.Escape(Describe(schedule))}; " +
            $"preset [bold]{Markup.Escape(info.Preset ?? "unknown")}[/], broker {Markup.Escape(brokerName)}, store {Markup.Escape(info.StoreProvider ?? "unknown")}.");

        var clock = new StopwatchClock();
        var log = new RequestLog();
        // A request waits for a free connection at most as long as it may then wait for its response.
        using var injector = new RoundTripInjector(crmLoad, runId, options.Countries, clock, log, options.Connections, options.RequestTimeout);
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
            var stepRequests = new List<Task>();
            var dispatch = await scheduler.RunStepAsync(step, sequence, slot => stepRequests.Add(injector.Fire(slot, abort)), stopSending);
            sequence += dispatch.Issued;
            foreach (var request in stepRequests) requests.Add(request);

            StepVerdict? verdict = null;
            if (!step.IsBurst && !dispatch.Stopped)
            {
                // No step is judged on requests that have no outcome yet: one still in flight may fail
                // after the verdict. Every request ends within the admission and request timeouts.
                await Task.WhenAll(stepRequests);
                verdict = StopRule.Evaluate(
                    step, dispatch, log.StatsFor(step.Index, dispatch.StartedAt + step.Warmup, options.LagTolerance),
                    sampler.Samples, StopRuleOptions.Default);
                AnsiConsole.MarkupLine(verdict.Sustained
                    ? $"  [green]sustained[/] (largest growth {ReportWriter.Num(verdict.Growth)} in {Markup.Escape(verdict.GrowingSeries ?? "none")}, limit {ReportWriter.Num(verdict.Threshold)}{(verdict.MinimumLimitApplied ? ", the one-message minimum" : "")})"
                    : $"  [{(verdict.Inconclusive ? "yellow]could not be judged" : "red]not sustained")}[/]: {Markup.Escape(string.Join("; ", verdict.Reasons))}");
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
        var statusAtEnd = await ReadFreshStatusAsync(monitor, target.MonitorRetryDelay, notes, abort);
        var metrics = await ReadMetricsAsync(monitor, endedAt, notes, abort);
        var brokerAtEnd = await Optional("broker", () => broker.ReadAsync(abort), notes, abort);
        // The outbox as it is now: erp-api's run report reads it, and failing that the final sample.
        // An earlier sample would not do; rows may have been parked since.
        var parkedAtEnd = erpRun?.Outbox.Parked ?? (sampler.Samples is [.., var finalSample] ? finalSample.OutboxParked : null);
        if (dispatches.Where(d => d.Verdict is { MinimumLimitApplied: true }).Select(d => d.Step).ToList() is { Count: > 0 } coarse)
        {
            var window = StopRule.WindowForPlanPrecision(coarse[0].Rate, StopRuleOptions.Default);
            notes.Add(
                $"Steps at {string.Join(", ", coarse.Select(s => ReportWriter.Num(s.Rate)))}/s were judged against the one-message minimum, " +
                "which is looser than 5 seconds' worth of the rate. A longer judged window tightens it: " +
                $"at {ReportWriter.Num(coarse[0].Rate)}/s, {ReportWriter.Num(window.TotalMinutes)} minutes after the warm-up (--step-duration, --warmup).");
        }
        foreach (var (observer, error) in sampler.ObserverErrors)
            notes.Add($"The {observer} observer failed at least once; last error: {error}");

        var totals = log.Totals();
        var records = log.Records;
        var issued = dispatches.Sum(d => d.Dispatch.Issued);

        // Send lag is counted where a request was handed to a connection, so it includes the wait for
        // a free one. The scheduler's own share is what it issued late.
        var lagged = dispatches.Where(d => !d.Step.IsBurst).Sum(d => log.StatsFor(d.Step.Index, lagTolerance: options.LagTolerance).Lagged);
        var lagPercent = issued == 0 ? 0 : 100.0 * lagged / issued;
        var schedulerLagPercent = issued == 0 ? 0 : 100.0 * dispatches.Sum(d => d.Dispatch.Lagged) / issued;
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
            Drained: drainedAt is not null,
            NewParkedOutbox: CorrectnessChecks.NewParked(outboxAtStart.Parked, parkedAtEnd),
            FailedRequests: totals.Failed,
            EveryRequestMustBeAccepted: options.Scenario == "smoke",
            UnjudgedSteps: dispatches.Where(d => d.Verdict is { Inconclusive: true })
                .Select(d => $"step {d.Step.Index + 1} ({ReportWriter.Num(d.Step.Rate)}/s): {string.Join("; ", d.Verdict!.Reasons)}")
                .ToList()));

        var latencyBySequence = crmRun?.Latencies.ToDictionary(l => l.Sequence, l => l.LatencyMs) ?? [];
        var lastSustained = dispatches.Where(d => d.Verdict is { Sustained: true }).Select(d => (double?)d.Step.Rate).LastOrDefault();
        var summary = new RunSummary
        {
            RunId = runId,
            Scenario = options.Scenario,
            Path = options.Path,
            Profile = profile,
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
            SchedulerLagPercent = schedulerLagPercent,
            LagToleranceMs = options.LagTolerance.TotalMilliseconds,
            Valid = lagPercent < StopRuleOptions.Default.MaxSendLagPercent,
            AchievedRate = sendSeconds > 0 ? totals.Accepted / sendSeconds : 0,
            LastSustainedRate = options.Scenario == "ramp" ? lastSustained : null,
            StoppedAtRate = failedStep?.Rate,
            StoppedBy = failedStep?.GrowingSeries,
            StoppedWithoutVerdict = failedStep is { Inconclusive: true },
            StopReasons = failedStep?.Reasons ?? [],
            Steps = dispatches.Select(d => StepSummary(d.Step, d.Dispatch, d.Verdict, log, records, latencyBySequence, options.LagTolerance)).ToList(),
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
        Dictionary<long, double> latencyBySequence, TimeSpan lagTolerance)
    {
        var stats = log.StatsFor(step.Index, lagTolerance: step.IsBurst ? null : lagTolerance);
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
            step.Index, step.Rate, stats.Issued, stats.Accepted, stats.Failed, stats.LagPercent,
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
    // scheduled messages (retries waiting to be enqueued) and the outbox's pending rows empty.
    // Parked outbox rows never drain by themselves, so they do not hold the drain; the "no parked
    // outbox rows" check fails the run for them instead.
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
            sample.TotalActive == 0 && sample.TotalScheduled == 0 && sample.OutboxPending == 0;
    }

    // The outcome checks compare the feed at the start with the feed at the end, so the end read
    // must be current. A stale answer is the feed serving an earlier value because its latest read
    // failed; it is retried, and after that counted as no read at all.
    private static async Task<MonitorStatus?> ReadFreshStatusAsync(MonitorFeedClient monitor, TimeSpan retryDelay, List<string> notes, CancellationToken abort)
    {
        const int attempts = 4;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                var status = await monitor.GetStatusAsync(abort);
                if (!status.Stale) return status;
                if (attempt == attempts)
                    notes.Add("The Monitor feed was stale at the end of the run (its own read of the message store failed), so the Failed and dead-letter checks have no count to go on.");
            }
            catch (Exception exception) when (!abort.IsCancellationRequested)
            {
                if (attempt == attempts)
                    notes.Add($"The Monitor feed could not be read at the end of the run: {exception.Message}");
            }

            if (attempt < attempts) await Task.Delay(retryDelay, abort);
        }

        return null;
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
