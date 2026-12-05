using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CrmErpDemo.Contracts.LoadTest;
using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Injection;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Pipeline;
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
    /// <summary>The <c>pipeline</c> path's messages and sink; unused on the round trip.</summary>
    public PipelineOptions Pipeline { get; init; } = PipelineOptions.Default;

    /// <summary>Refuses options that would hang or misdirect a run, before anything is contacted.</summary>
    public void Validate()
    {
        if (!ScenarioCatalog.Paths.Contains(Path))
            throw new LoadTestException($"Unknown path '{Path}'. Use one of: {string.Join(", ", ScenarioCatalog.Paths)}.");
        Pipeline.Validate();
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
    /// <summary>Creates the <c>pipeline</c> path's publisher and sink; null when the target has none.</summary>
    public Func<IPipelineTransport>? Pipeline { get; init; }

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
            profile.Name, crmLoad, new TargetApiClient(crmProbe, erpProbe), new MonitorFeedClient(opsHttp), ServiceBusBrokerObserver.Create(profile))
        {
            Pipeline = () => new ServiceBusPipelineTransport(profile),
        };
        return await RunAsync(options, target, stopSending, abort);
    }

    /// <summary>Runs the scenario against <paramref name="target"/>.</summary>
    public static async Task<int> RunAsync(RunOptions options, RunTarget target, CancellationToken stopSending, CancellationToken abort)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(target);
        options.Validate();
        var runId = options.RunId ?? NewRunId();
        var plan = ScenarioCatalog.Plan(options.Scenario, options.Path, options.Shape, options.Pipeline);
        var schedule = plan.Schedule;
        var pipelineRun = options.Path == "pipeline";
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
        // Azure Service Bus lowercases topic names in runtime properties while preserving subscription casing.
        if (pipelineRun && !brokerAtStart.Queues.Any(q => string.Equals(q.Topic, LoadSinkEndpoint.EndpointId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LoadTestException(
                $"The broker has no {LoadSinkEndpoint.EndpointId} topic. The provisioner creates the pipeline path's topics under the load-test switch: " +
                "restart the AppHost with NIMBUS_LOADTEST=true.");
        }

        AnsiConsole.MarkupLine(
            $"Run [bold]{runId}[/]: [bold]{options.Scenario}[/] on the {options.Path} path, {Markup.Escape(Describe(schedule))}; " +
            $"preset [bold]{Markup.Escape(info.Preset ?? "unknown")}[/], broker {Markup.Escape(brokerName)}, store {Markup.Escape(info.StoreProvider ?? "unknown")}.");
        if (pipelineRun) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(plan.Pipeline.Describe().Replace("\n", "; ", StringComparison.Ordinal))}[/]");

        var clock = new StopwatchClock();
        var log = new RequestLog();
        IPipelineTransport? transport = null;
        PipelineRecorder? recorder = null;
        RoundTripInjector? roundTrip = null;
#pragma warning disable CA1859 // The interface is the point: the two branches assign different injectors.
        ILoadInjector injector;
#pragma warning restore CA1859
        if (pipelineRun)
        {
            transport = (target.Pipeline ?? throw new LoadTestException($"The {profile} target has no pipeline path."))();
            recorder = new PipelineRecorder(runId, () => DateTimeOffset.UtcNow);
            var sinkRecorder = recorder;
            try
            {
                await Preflight("pipeline sink", async () =>
                {
                    await transport.StartAsync(
                        plan.Pipeline,
                        async (message, cancellationToken) =>
                        {
                            if (message.HandlerMs > 0) await Task.Delay(message.HandlerMs, cancellationToken);
                            sinkRecorder.OnHandled(message);
                        },
                        abort);
                    return true;
                });
            }
            catch
            {
                await transport.DisposeAsync();
                throw;
            }
            injector = new PipelineInjector(
                transport, runId, plan.Pipeline,
                schedule.Steps.Where(s => s.PayloadBytes is not null).ToDictionary(s => s.Index, s => s.PayloadBytes!.Value),
                clock, log, () => DateTimeOffset.UtcNow, options.Connections, options.RequestTimeout);
        }
        else
        {
            // A request waits for a free connection at most as long as it may then wait for its response.
            injector = roundTrip = new RoundTripInjector(
                crmLoad, runId, options.Countries, clock, log, options.Connections, options.RequestTimeout, plan.HotAccounts);
        }

        var scheduler = new OpenLoopScheduler(clock, options.LagTolerance);
        // Requests of steps the loop has not waited for; a step it has waited for keeps no task alive.
        var outstanding = new List<Task>();
        var dispatches = new List<(RateStep Step, StepDispatch Dispatch, StepVerdict? Verdict)>();
        // What the run planned and did not do. Any entry fails it.
        var incomplete = new List<string>();
        StepVerdict? failedStep = null;
        StormSummary? storm = null;
        var erpDelayOn = false;
        var stormOn = false;
        TimeSpan sendEnd;
        TimeSpan? drainedAt;
        DateTimeOffset startedAt, endedAt;
        IReadOnlyList<Sample> samples;
        IReadOnlyDictionary<string, string> observerErrors;

        try
        {
            if (plan.ErpDelayMs is { } delayMs)
            {
                // Marked before the request goes out: erp-api may apply it and the answer be lost.
                erpDelayOn = true;
                await Preflight("erp-api processing delay", async () =>
                {
                    await api.SetErpProcessingDelayAsync(true, delayMs, abort);
                    return true;
                });
            }

            await using var sampler = new Sampler(
                clock, options.SampleInterval, broker, api, monitor, log, PrintSample, recorder is null ? null : () => recorder.Handled);
            startedAt = DateTimeOffset.UtcNow;
            sampler.Start();
            long sequence = 0;
            foreach (var step in schedule.Steps)
            {
                sampler.SetSending(step.Index, step.Rate);
                AnsiConsole.MarkupLine($"[bold]Step {step.Index + 1}/{schedule.Steps.Count}[/]: {Markup.Escape(step.ToString())}");
                TimeSpan? stormFrom = null;
                if (plan.StormStep == step.Index)
                {
                    // Marked before the request goes out: erp-api may apply it and the answer be lost.
                    stormOn = true;
                    await api.SetErpErrorModeAsync(true, plan.FailureReason, plan.FailureRate, abort);
                    stormFrom = clock.Elapsed;
                }

                var stepRequests = new List<Task>();
                var dispatch = await scheduler.RunStepAsync(step, sequence, slot => stepRequests.Add(injector.Fire(slot, abort)), stopSending);
                sequence += dispatch.Issued;
                var awaited = false;

                if (stormFrom is { } from)
                {
                    await api.SetErpErrorModeAsync(false, null, null, abort);
                    stormOn = false;
                    storm = new StormSummary(from.TotalSeconds, clock.Elapsed.TotalSeconds, plan.FailureRate, plan.FailureReason);
                }

                StepVerdict? verdict = null;
                if (step.Judged && !step.IsBurst && !dispatch.Stopped)
                {
                    // No step is judged on requests that have no outcome yet: one still in flight may fail
                    // after the verdict. Every request ends within the admission and request timeouts.
                    await Task.WhenAll(stepRequests);
                    awaited = true;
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
                    outstanding.AddRange(stepRequests);
                    notes.Add($"Sending was stopped by hand during step {step.Index + 1}.");
                    break;
                }

                if (plan.StopsAtFirstFailedStep && verdict is { Sustained: false })
                {
                    failedStep = verdict;
                    break;
                }

                var last = step.Index == schedule.Steps.Count - 1;
                if (step.DrainAfter && !last)
                {
                    // The next step starts from empty queues, so what it measures is its own load.
                    await Task.WhenAll(stepRequests);
                    awaited = true;
                    var name = $"step {step.Index + 1} ({step.Label ?? step.ToString()})";
                    var skipped = $"step{(schedule.Steps.Count - step.Index > 2 ? "s" : "")} {step.Index + 2}{(schedule.Steps.Count - step.Index > 2 ? $" to {schedule.Steps.Count}" : "")} did not run";
                    if (step.AcceptedTarget is { } volume && log.Totals().Accepted < volume)
                    {
                        // The next step's label names this volume; measuring below it would mislabel the result.
                        incomplete.Add($"{name} ended with {log.Totals().Accepted} publishes accepted, short of {volume}; {skipped}");
                        break;
                    }

                    sampler.SetSettling();
                    AnsiConsole.MarkupLine($"[grey]Waiting for the queues to empty before the next step (timeout {options.DrainTimeout.TotalMinutes:0.#} min)…[/]");
                    var settled = await WaitForDrainAsync(sampler, clock, clock.Elapsed, options.DrainTimeout, SinkCaughtUp, abort);
                    if (settled is null)
                    {
                        incomplete.Add($"the queues did not empty within the drain timeout after {name}; {skipped}");
                        break;
                    }

                    if (plan.HotAccounts > 0 && await HotAccountsMissingAsync(api, runId, plan.HotAccounts, clock, options.DrainTimeout, abort) is { } missing)
                    {
                        incomplete.Add($"{missing} after {name}; {skipped}");
                        break;
                    }
                }

                if (!awaited) outstanding.AddRange(stepRequests);
            }

            sendEnd = clock.Elapsed;
            AnsiConsole.MarkupLine($"[grey]Sending done; waiting for {log.InFlight} {(pipelineRun ? "publishes" : "requests")} in flight…[/]");
            await Task.WhenAll(outstanding);

            // Drained is judged on samples taken from here on: one taken while a request was still on
            // its way shows queues that are empty only because the request had not arrived.
            sampler.SetDraining();
            AnsiConsole.MarkupLine($"[grey]Draining (timeout {options.DrainTimeout.TotalMinutes:0.#} min)…[/]");
            drainedAt = await WaitForDrainAsync(sampler, clock, clock.Elapsed, options.DrainTimeout, SinkCaughtUp, abort);

            // On the pipeline path a sample counts as drained only if the sink had, at that sample,
            // handled everything accepted: a message in a handler is on no queue.
            bool SinkCaughtUp(Sample sample) => recorder is null || sample.SinkHandled >= log.Totals().Accepted;
            await sampler.StopAsync();
            endedAt = DateTimeOffset.UtcNow;
            samples = sampler.Samples;
            observerErrors = sampler.ObserverErrors;
        }
        catch
        {
            // A run that ends here writes no report; the sink must still let go of its sessions.
            if (transport is not null) await transport.DisposeAsync();
            throw;
        }
        finally
        {
            // The demo's switches go back off whatever happened, so an aborted run does not leave
            // the ERP adapter failing or delaying messages.
            if (stormOn) await RestoreAsync("error mode", () => api.SetErpErrorModeAsync(false, null, null, CancellationToken.None), incomplete);
            if (erpDelayOn) await RestoreAsync("processing delay", () => api.SetErpProcessingDelayAsync(false, plan.ErpDelayMs!.Value, CancellationToken.None), incomplete);
            injector.Dispose();
        }

        // Read the run back once, now that it has drained.
        var totals = log.Totals();
        var records = log.Records;
        CrmRunReport? crmRun = null;
        ErpRunReport? erpRun = null;
        PipelineResult? pipelineResult = null;
        Dictionary<long, double> latencyBySequence;
        if (pipelineRun)
        {
            // The sink is stopped first, so no handler is still running when its counts are read.
            await transport!.DisposeAsync();
            latencyBySequence = recorder!.Latencies();
            pipelineResult = recorder.Result().ComparedWith(records.Where(r => r.Accepted).Select(r => r.Sequence), latencyBySequence.Keys);
            if (pipelineResult.Foreign > 0)
                notes.Add($"The sink received {pipelineResult.Foreign} messages of another run, left on its subscription; they are not counted.");
            foreach (var problem in transport.Problems) notes.Add($"The sink's host logged: {problem}");
        }
        else
        {
            crmRun = await Optional("crm-api run report", () => api.GetCrmRunAsync(runId, abort), notes, abort);
            erpRun = await Optional("erp-api run report", () => api.GetErpRunAsync(runId, abort, versions: plan.HotAccounts > 0), notes, abort);
            // An update moves the account's UpdatedAt, which the round-trip latency is measured to.
            latencyBySequence = plan.HotAccounts > 0 ? [] : crmRun?.Latencies.ToDictionary(l => l.Sequence, l => l.LatencyMs) ?? [];
            if (plan.HotAccounts > 0)
                notes.Add("hot-session on the round trip reports no latency: crm-api measures it to an account's last change, and every update is one.");
        }

        var statusAtEnd = await ReadFreshStatusAsync(monitor, target.MonitorRetryDelay, notes, abort);
        var metrics = await ReadMetricsAsync(monitor, endedAt, notes, abort);
        var brokerAtEnd = await Optional("broker", () => broker.ReadAsync(abort), notes, abort);
        // The outbox as it is now: erp-api's run report reads it, and failing that the final sample.
        // An earlier sample would not do; rows may have been parked since.
        var parkedAtEnd = erpRun?.Outbox.Parked ?? (samples is [.., var finalSample] ? finalSample.OutboxParked : null);
        if (dispatches.Where(d => d.Verdict is { MinimumLimitApplied: true }).Select(d => d.Step).ToList() is { Count: > 0 } coarse)
        {
            var window = StopRule.WindowForPlanPrecision(coarse[0].Rate, StopRuleOptions.Default);
            notes.Add(
                $"Steps at {string.Join(", ", coarse.Select(s => ReportWriter.Num(s.Rate)))}/s were judged against the one-message minimum, " +
                "which is looser than 5 seconds' worth of the rate. A longer judged window tightens it: " +
                $"at {ReportWriter.Num(coarse[0].Rate)}/s, {ReportWriter.Num(window.TotalMinutes)} minutes after the warm-up (--step-duration, --warmup).");
        }
        foreach (var (observer, error) in observerErrors)
            notes.Add($"The {observer} observer failed at least once; last error: {error}");
        if (storm is not null && statusAtEnd is not null &&
            CorrectnessChecks.NewOutcomes(statusAtStart.Endpoints, statusAtEnd.Endpoints, e => e.Failed) == 0)
        {
            notes.Add("The storm failed no message: the ERP adapter handled none while error mode was on, or the failure rate let every one through.");
        }

        var issued = dispatches.Sum(d => d.Dispatch.Issued);

        // Send lag is counted where a request was handed to a connection, so it includes the wait for
        // a free one. The scheduler's own share is what it issued late.
        var lagged = dispatches.Where(d => !d.Step.IsBurst).Sum(d => log.StatsFor(d.Step.Index, lagTolerance: options.LagTolerance).Lagged);
        var lagPercent = issued == 0 ? 0 : 100.0 * lagged / issued;
        var schedulerLagPercent = issued == 0 ? 0 : 100.0 * dispatches.Sum(d => d.Dispatch.Lagged) / issued;
        var sendSeconds = SendSeconds(dispatches, records);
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
                .ToList())
        {
            Pipeline = pipelineResult,
            ExpectedCreated = plan.HotAccounts > 0 ? roundTrip!.CreatesAccepted : null,
            FailuresInjected = plan.StormStep is not null,
            ExpectedFinalNames = roundTrip?.ExpectedFinalNames(),
            Incomplete = incomplete,
        });

        var lastSustained = dispatches.Where(d => d.Verdict is { Sustained: true }).Select(d => (double?)d.Step.Rate).LastOrDefault();
        // Each transaction's due time as sending time: the waits between the steps of a run that
        // settles in between are left out, so ten parts of the sending time each hold a tenth of it.
        var sendingTime = TimeSpan.Zero;
        var stepOffset = new Dictionary<int, TimeSpan>();
        foreach (var (step, dispatch, _) in dispatches)
        {
            stepOffset[step.Index] = sendingTime - dispatch.StartedAt;
            sendingTime += dispatch.EndedAt - dispatch.StartedAt;
        }

        var sentAfterBySequence = records.Where(r => stepOffset.ContainsKey(r.StepIndex)).ToDictionary(r => r.Sequence, r => r.Due + stepOffset[r.StepIndex]);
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
            Steps = dispatches.Select(d => StepSummary(d.Step, d.Dispatch, d.Verdict, log, records, latencyBySequence, options.LagTolerance, samples)).ToList(),
            PublishedPerTransaction = published,
            HandledPerTransaction = handled,
            RoundTripLatency = Percentiles.Summarize(latencyBySequence.Values),
            HttpLatency = Percentiles.Summarize(records.Where(r => r.Accepted).Select(r => r.DurationMs)),
            LatencyOverTime = RunAnalysis.LatencyOverTime(
                latencyBySequence.Where(l => sentAfterBySequence.ContainsKey(l.Key)).Select(l => (sentAfterBySequence[l.Key], l.Value)).ToList(),
                TimeSpan.Zero, sendingTime),
            PipelineMessages = pipelineRun ? plan.Pipeline.DescribeMessages() : null,
            PipelineSink = pipelineRun ? plan.Pipeline.DescribeSink() : null,
            Handled = pipelineResult?.Handled,
            Storm = storm,
            ErpDelayMs = plan.ErpDelayMs,
            PeakOutcomes = RunAnalysis.PeakOutcomes(samples, statusAtStart.Endpoints),
            Created = crmRun?.Created,
            Linked = crmRun?.Linked,
            Queues = RunAnalysis.Queues(samples, sendEnd),
            PeakOutbox = RunAnalysis.PeakOutbox(samples),
            Checks = checks,
            OutcomesAtEnd = statusAtEnd?.Endpoints ?? [],
            Notes = notes,
        };

        var directory = System.IO.Path.Combine(options.OutputDirectory, runId);
        await ReportWriter.WriteAsync(directory, summary, samples, CancellationToken.None);
        AnsiConsole.WriteLine();
        Console.Out.Write(ReportWriter.Markdown(summary));
        AnsiConsole.MarkupLine($"[grey]Wrote {Markup.Escape(System.IO.Path.GetFullPath(directory))}[/]");
        return summary.Valid && checks.All(c => c.Passed) ? 0 : ExitChecksFailed;
    }

    // A switch the run turned on is turned off again even when the run failed; if that fails too,
    // the run fails for it, because the demo is then left failing or delaying messages.
    private static async Task RestoreAsync(string what, Func<Task> restore, List<string> incomplete)
    {
        try
        {
            await restore();
        }
        catch (Exception exception) when (exception is HttpRequestException or LoadTestException or TaskCanceledException)
        {
            incomplete.Add($"erp-api's {what} could not be turned off again ({exception.Message}); turn it off in erp-web before the next run");
            AnsiConsole.MarkupLine($"[red]erp-api's {Markup.Escape(what)} could not be turned off again: {Markup.Escape(exception.Message)}[/]");
        }
    }

    private static StepSummary StepSummary(
        RateStep step, StepDispatch dispatch, StepVerdict? verdict, RequestLog log, IReadOnlyList<RequestRecord> records,
        Dictionary<long, double> latencyBySequence, TimeSpan lagTolerance, IReadOnlyList<Sample> samples)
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
        var own = samples.Where(s => s.StepIndex == step.Index).ToList();
        return new StepSummary(
            step.Index, step.Rate, stats.Issued, stats.Accepted, stats.Failed, stats.LagPercent,
            seconds > 0 ? stats.Accepted / seconds : 0, verdict, Percentiles.Summarize(latencies))
        {
            Label = step.Label,
            MonitorRead = Percentiles.Summarize(own.Where(s => s.MonitorReadMs is not null).Select(s => s.MonitorReadMs!.Value)),
            PeakBacklog = own.Where(s => s.TotalActive is not null).Select(s => s.TotalActive).Max(),
        };
    }

    private static double SendSeconds(
        List<(RateStep Step, StepDispatch Dispatch, StepVerdict? Verdict)> dispatches, IReadOnlyList<RequestRecord> records)
    {
        // Step by step, so the waits between the steps of a run that settles in between do not count
        // as sending. A burst's sending lasts until its last response.
        return dispatches.Sum(d =>
        {
            var end = d.Step.IsBurst
                ? records.Where(r => r.StepIndex == d.Step.Index).Select(r => r.Completed).DefaultIfEmpty(d.Dispatch.EndedAt).Max()
                : d.Dispatch.EndedAt;
            return (end - d.Dispatch.StartedAt).TotalSeconds;
        });
    }

    // Drained: two samples in a row after sending stopped with every subscription, every topic's
    // scheduled messages (retries waiting to be enqueued) and the outbox's pending rows empty.
    // Parked outbox rows never drain by themselves, so they do not hold the drain; the "no parked
    // outbox rows" check fails the run for them instead.
    // Each of the two samples must also satisfy pathDone, which on the pipeline path is the sink
    // having handled everything accepted by then.
    private static async Task<TimeSpan?> WaitForDrainAsync(
        Sampler sampler, StopwatchClock clock, TimeSpan from, TimeSpan timeout, Func<Sample, bool> pathDone, CancellationToken abort)
    {
        var deadline = clock.Elapsed + timeout;
        while (clock.Elapsed < deadline)
        {
            var drain = sampler.Samples.Where(s => s.Elapsed >= from).ToList();
            for (var i = 1; i < drain.Count; i++)
            {
                if (IsEmpty(drain[i - 1]) && IsEmpty(drain[i]) && pathDone(drain[i - 1]) && pathDone(drain[i]))
                    return drain[i - 1].Elapsed;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), abort);
        }

        return null;

        static bool IsEmpty(Sample sample) =>
            sample.TotalActive == 0 && sample.TotalScheduled == 0 && sample.OutboxPending == 0;
    }

    // hot-session on the round trip updates accounts, so each must exist and be linked before the
    // updates start. Empty queues say the messages are through; this asks crm-api for the result.
    // Returns what is missing, or null when every account is there.
    private static async Task<string?> HotAccountsMissingAsync(
        TargetApiClient api, string runId, int accounts, StopwatchClock clock, TimeSpan timeout, CancellationToken abort)
    {
        var deadline = clock.Elapsed + timeout;
        var seen = "crm-api's run report could not be read";
        do
        {
            try
            {
                var run = await api.GetCrmRunAsync(runId, abort);
                if (run.Created == accounts && run.Linked == accounts) return null;
                seen = $"crm-api has {run.Created} of the {accounts} accounts and {run.Linked} of them linked";
                // An account that was refused never arrives; waiting longer would not help.
                if (run.Created < accounts && run.Created == run.Linked) return seen;
            }
            catch (Exception exception) when (exception is HttpRequestException or LoadTestException or TaskCanceledException && !abort.IsCancellationRequested)
            {
                seen = $"crm-api's run report could not be read: {exception.Message}";
            }

            await Task.Delay(TimeSpan.FromSeconds(1), abort);
        }
        while (clock.Elapsed < deadline);

        return seen;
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
        "steps" when schedule.Steps.Any(s => s.Label is not null) => $"{schedule.Steps.Count} steps: {string.Join(", then ", schedule.Steps.Select(s => s.ToString()))}",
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
            $"{sample.Elapsed.TotalSeconds,7:0}s  {where,-16} sent {sample.Issued} ok {sample.Completed - sample.Failed} failed {sample.Failed} in flight {sample.Issued - sample.Completed}{(sample.SinkHandled is { } sunk ? $" handled {sunk}" : "")}  {backlog}  outbox {(sample.OutboxPending?.ToString(CultureInfo.InvariantCulture) ?? "?")}")));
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
