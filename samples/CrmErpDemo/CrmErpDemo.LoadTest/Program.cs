using System.Globalization;
using CrmErpDemo.LoadTest;
using CrmErpDemo.LoadTest.Injection;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Reporting;
using CrmErpDemo.LoadTest.Scenarios;
using CrmErpDemo.LoadTest.Targets;
using McMaster.Extensions.CommandLineUtils;
using Spectre.Console;

// Load and stress tests for the CrmErpDemo sample. See samples/CrmErpDemo/docs/load-testing.md.
//   dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -- run --profile local --scenario smoke
using var app = new CommandLineApplication
{
    Name = "crmerp-loadtest",
    Description = "Load and stress tests for the CrmErpDemo sample. Start the AppHost with NIMBUS_LOADTEST=true first.",
};
app.HelpOption(inherited: true);

app.Command("run", run =>
{
    run.Description = "Run a scenario and write summary.json, summary.md and samples.csv.";
    var profile = run.Option("--profile <NAME>", "Target profile: local (default) or azure.", CommandOptionType.SingleValue);
    var scenario = run.Option("--scenario <NAME>", $"One of: {string.Join(", ", ScenarioCatalog.Names)} (default smoke).", CommandOptionType.SingleValue);
    var path = run.Option("--path <PATH>", "Load path: roundtrip (default).", CommandOptionType.SingleValue);
    var rate = run.Option("--rate <PER_SECOND>", "steady: transactions per second.", CommandOptionType.SingleValue);
    var duration = run.Option("--duration <DURATION>", "steady: how long (default 10m).", CommandOptionType.SingleValue);
    var rates = run.Option("--rates <LIST>", $"ramp: rising rates, comma-separated (default {string.Join(",", ScenarioCatalog.DefaultRampRates)}).", CommandOptionType.SingleValue);
    var stepDuration = run.Option("--step-duration <DURATION>", "ramp: length of each step (default 3m).", CommandOptionType.SingleValue);
    var warmup = run.Option("--warmup <DURATION>", "ramp: part of each step the stop rule ignores (default 1m).", CommandOptionType.SingleValue);
    var count = run.Option("--count <N>", "burst: number of transactions (default 500).", CommandOptionType.SingleValue);
    var countries = run.Option("--countries <LIST>", "Countries to rotate over (default the seven the regional hubs claim).", CommandOptionType.SingleValue);
    var connections = run.Option("--connections <N>", "Most requests in flight to crm-api at once, one connection each (default 64).", CommandOptionType.SingleValue);
    var lagTolerance = run.Option("--lag-tolerance <DURATION>", "How late a request may be issued and still be on time (default 50ms).", CommandOptionType.SingleValue);
    var sampleInterval = run.Option("--sample-interval <DURATION>", "Time between samples (default 5s).", CommandOptionType.SingleValue);
    var drainTimeout = run.Option("--drain-timeout <DURATION>", "How long to wait for queues to empty after sending (default 15m).", CommandOptionType.SingleValue);
    var output = run.Option("--output <DIR>", "Results directory (default loadtest-results).", CommandOptionType.SingleValue);
    var runId = run.Option("--run-id <ID>", "Run id, 1 to 32 lowercase letters or digits (default: time and random digits).", CommandOptionType.SingleValue);

    run.OnExecuteAsync(async cancellationToken =>
    {
        var options = new RunOptions(
            profile.Value() ?? "local",
            scenario.Value() ?? "smoke",
            path.Value() ?? "roundtrip",
            new ScenarioOptions(
                rate.HasValue() ? Number(rate.Value()!, "--rate") : null,
                duration.HasValue() ? DurationParser.Parse(duration.Value()!) : null,
                rates.HasValue() ? ScenarioCatalog.ParseRates(rates.Value()!) : null,
                DurationParser.Parse(stepDuration.Value() ?? "3m"),
                DurationParser.Parse(warmup.Value() ?? "1m"),
                count.HasValue() ? (long)Number(count.Value()!, "--count") : 500),
            countries.HasValue()
                ? countries.Value()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c => c.ToUpperInvariant()).ToList()
                : RoundTripInjector.RoutedCountries,
            connections.HasValue() ? (int)Number(connections.Value()!, "--connections") : 64,
            TimeSpan.FromSeconds(30),
            DurationParser.Parse(lagTolerance.Value() ?? "50ms"),
            DurationParser.Parse(sampleInterval.Value() ?? "5s"),
            DurationParser.Parse(drainTimeout.Value() ?? "15m"),
            output.Value() ?? "loadtest-results",
            runId.Value());

        // First Ctrl+C stops sending and still drains and reports; a second one aborts.
        using var stopSending = new CancellationTokenSource();
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (stopSending.IsCancellationRequested) return;
            e.Cancel = true;
            AnsiConsole.MarkupLine("[yellow]Stopping: no more requests; draining and reporting. Ctrl+C again to abort.[/]");
            stopSending.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await LoadTestRunner.RunAsync(options, stopSending.Token, abort.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    });
});

app.Command("report", report =>
{
    report.Description = "Print a run's summary, or compare two runs.";
    var run = report.Argument("run", "A run directory, or a run id under --output.");
    var compare = report.Option("--compare <A> <B>", "Compare two runs side by side (pass the option twice or two values).", CommandOptionType.MultipleValue);
    var output = report.Option("--output <DIR>", "Results directory (default loadtest-results).", CommandOptionType.SingleValue);
    report.OnExecuteAsync(async cancellationToken =>
    {
        var root = output.Value() ?? "loadtest-results";
        var compared = compare.Values.OfType<string>().Concat(compare.HasValue() && run.Value is not null ? [run.Value] : []).ToList();
        if (compare.HasValue())
        {
            if (compared.Count != 2) throw new LoadTestException("--compare takes two runs: report --compare <A> <B>.");
            var a = await ReportWriter.ReadAsync(RunDirectory(root, compared[0]), cancellationToken);
            var b = await ReportWriter.ReadAsync(RunDirectory(root, compared[1]), cancellationToken);
            // Plain output: the console library wraps at the terminal's width, which breaks a
            // Markdown table row when the report is piped or redirected.
            await Console.Out.WriteAsync(ReportComparer.Markdown(a, b));
            return 0;
        }

        if (run.Value is null) throw new LoadTestException("Name a run: report <run>, or report --compare <A> <B>.");
        await Console.Out.WriteAsync(ReportWriter.Markdown(await ReportWriter.ReadAsync(RunDirectory(root, run.Value), cancellationToken)));
        return 0;
    });
});

app.Command("reset", reset =>
{
    reset.Description = "Delete every CRM and ERP business row (DELETE /api/admin/data on both APIs). The message store is not touched.";
    var profile = reset.Option("--profile <NAME>", "Target profile: local (default) or azure.", CommandOptionType.SingleValue);
    var yes = reset.Option("--yes", "Confirm the deletion.", CommandOptionType.NoValue);
    reset.OnExecuteAsync(async cancellationToken =>
    {
        var target = TargetProfile.Resolve(profile.Value() ?? "local", LoadTestRunner.LoadConfiguration());
        if (!yes.HasValue())
        {
            AnsiConsole.MarkupLine(
                $"This deletes every account, contact, customer and audit row in crm-api ({Markup.Escape(target.CrmApi.ToString())}) " +
                $"and erp-api ({Markup.Escape(target.ErpApi.ToString())}). Run again with [bold]--yes[/] to confirm.");
            return 1;
        }

        using var crm = TargetHttp.ForApi(target.CrmApi, target, 2, TimeSpan.FromMinutes(2));
        using var erp = TargetHttp.ForApi(target.ErpApi, target, 2, TimeSpan.FromMinutes(2));
        using var ops = TargetHttp.ForNimbusOps(target);
        ProductionGuard.EnsureNotProduction((await new MonitorFeedClient(ops).GetStatusAsync(cancellationToken)).Environment);
        var api = new TargetApiClient(crm, erp);
        await api.EnsureEnabledAsync(cancellationToken);
        var (crmResult, erpResult) = await api.ResetAsync(cancellationToken);
        AnsiConsole.MarkupLine($"crm-api: {Markup.Escape(crmResult)}");
        AnsiConsole.MarkupLine($"erp-api: {Markup.Escape(erpResult)}");
        return 0;
    });
});

app.OnExecute(() =>
{
    app.ShowHelp();
    return 1;
});

try
{
    return await app.ExecuteAsync(args);
}
catch (LoadTestException exception)
{
    AnsiConsole.MarkupLine($"[red]{Markup.Escape(exception.Message)}[/]");
    return 1;
}
catch (CommandParsingException exception)
{
    AnsiConsole.MarkupLine($"[red]{Markup.Escape(exception.Message)}[/]");
    return 1;
}
catch (OperationCanceledException)
{
    AnsiConsole.MarkupLine("[yellow]Aborted.[/]");
    return 1;
}
#pragma warning disable CA1031 // The tool's last resort: one line instead of a stack trace.
catch (Exception exception)
#pragma warning restore CA1031
{
    AnsiConsole.MarkupLine($"[red]Failed ({Markup.Escape(exception.GetType().Name)}): {Markup.Escape(exception.Message)}[/]");
    return 1;
}

static double Number(string value, string option) =>
    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0
        ? number
        : throw new LoadTestException($"{option} must be a positive number; got '{value}'.");

static string RunDirectory(string root, string run) =>
    Directory.Exists(run) ? run : Path.Combine(root, run);
