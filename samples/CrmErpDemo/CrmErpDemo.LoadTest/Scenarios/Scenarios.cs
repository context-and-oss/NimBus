using System.Globalization;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Pipeline;

namespace CrmErpDemo.LoadTest.Scenarios;

/// <summary>What the command line says about the load shape.</summary>
/// <param name="Rate">The rate of <c>steady</c> and of every scenario built on a constant rate.</param>
/// <param name="Duration">How long that rate is held.</param>
/// <param name="Rates">The <c>ramp</c> rates; null for the default ladder.</param>
/// <param name="StepDuration">How long each ramp step lasts.</param>
/// <param name="Warmup">The part of each ramp step the stop rule ignores.</param>
/// <param name="BurstCount">The <c>burst</c> size.</param>
internal sealed record ScenarioOptions(
    double? Rate, TimeSpan? Duration, IReadOnlyList<double>? Rates, TimeSpan StepDuration, TimeSpan Warmup, long BurstCount)
{
    /// <summary><c>payload</c>: the payload sizes in bytes, one step each; null for 1, 16, 64 and 200 KiB.</summary>
    public IReadOnlyList<int>? PayloadSizes { get; init; }

    /// <summary><c>data-volume</c>: the message counts to fill to, rising; each is followed by a measured step.</summary>
    public IReadOnlyList<long>? Volumes { get; init; }

    /// <summary><c>data-volume</c>: the rate of the fill steps.</summary>
    public double FillRate { get; init; } = 50;

    /// <summary><c>failure-storm</c>: the share of messages the ERP adapter fails while the storm is on.</summary>
    public double FailureRate { get; init; } = 1;

    /// <summary><c>failure-storm</c>: the failure reason erp-api's error mode uses; null for its default.</summary>
    public string? FailureReason { get; init; }

    /// <summary><c>slow-consumer</c>: the handler delay in milliseconds; null for the scenario's default.</summary>
    public int? DelayMs { get; init; }
}

/// <summary>A scenario ready to run: its schedule, and what the runner does around the steps.</summary>
/// <param name="Scenario">The scenario's name.</param>
/// <param name="Schedule">The steps.</param>
/// <param name="Pipeline">The <c>pipeline</c> path's options with the scenario's defaults applied.</param>
internal sealed record ScenarioPlan(string Scenario, RateSchedule Schedule, PipelineOptions Pipeline)
{
    /// <summary>True for <c>ramp</c>, which ends at the first step that is not sustained.</summary>
    public bool StopsAtFirstFailedStep { get; init; }

    /// <summary><c>failure-storm</c>: the step during which erp-api's error mode is on.</summary>
    public int? StormStep { get; init; }

    /// <summary><c>failure-storm</c>: the share of messages that fail during the storm.</summary>
    public double FailureRate { get; init; } = 1;

    /// <summary><c>failure-storm</c>: the failure reason; null for erp-api's default.</summary>
    public string? FailureReason { get; init; }

    /// <summary><c>slow-consumer</c> on the round trip: the delay erp-api's processing-delay switch is set to for the run.</summary>
    public int? ErpDelayMs { get; init; }

    /// <summary>
    /// <c>hot-session</c> on the round trip: the number of accounts the run creates first and then
    /// updates in turn. Zero for every other run, where each request creates an account.
    /// </summary>
    public int HotAccounts { get; init; }
}

/// <summary>The scenarios (plan Decision 7) and the schedule each one runs.</summary>
internal static class ScenarioCatalog
{
    /// <summary>The scenarios this version runs.</summary>
    public static readonly IReadOnlyList<string> Names =
        ["smoke", "steady", "ramp", "burst", "soak", "hot-session", "slow-consumer", "payload", "failure-storm", "data-volume"];

    /// <summary>The load paths.</summary>
    public static readonly IReadOnlyList<string> Paths = ["roundtrip", "pipeline"];

    /// <summary>The scenarios that run on one path only, and the path.</summary>
    public static readonly IReadOnlyDictionary<string, string> OnlyOn = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["payload"] = "pipeline",
        ["data-volume"] = "pipeline",
        ["failure-storm"] = "roundtrip",
    };

    /// <summary>The default ramp ladder, in transactions per second.</summary>
    public static readonly IReadOnlyList<double> DefaultRampRates = [1, 2, 4, 6, 8, 12, 16, 24, 32, 48, 64];

    /// <summary>The <c>payload</c> scenario's default sizes: 1, 16, 64 and 200 KiB.</summary>
    public static readonly IReadOnlyList<int> DefaultPayloadSizes = [1024, 16 * 1024, 64 * 1024, 200 * 1024];

    /// <summary>The <c>smoke</c> shape: 1 per second for a minute.</summary>
    public static readonly (double Rate, TimeSpan Duration) Smoke = (1, TimeSpan.FromMinutes(1));

    /// <summary>The session keys <c>hot-session</c> spreads its messages over when <c>--sessions</c> is not given.</summary>
    public const int DefaultHotSessions = 4;

    /// <summary>The handler delay of <c>slow-consumer</c> when <c>--handler-ms</c> is not given.</summary>
    public const int DefaultSlowHandlerMs = 2000;

    /// <summary>The schedule of a scenario on the <c>roundtrip</c> path with default pipeline options.</summary>
    public static RateSchedule Build(string scenario, ScenarioOptions options) =>
        Plan(scenario, OnlyOn.GetValueOrDefault(scenario, "roundtrip"), options, PipelineOptions.Default).Schedule;

    /// <summary>The plan of a scenario on a path.</summary>
    public static ScenarioPlan Plan(string scenario, string path, ScenarioOptions options, PipelineOptions pipeline)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pipeline);
        if (!Paths.Contains(path))
            throw new LoadTestException($"Unknown path '{path}'. Use one of: {string.Join(", ", Paths)}.");
        if (!Names.Contains(scenario))
            throw new LoadTestException($"Unknown scenario '{scenario}'. Use one of: {string.Join(", ", Names)}.");
        if (OnlyOn.TryGetValue(scenario, out var only) && only != path)
            throw new LoadTestException($"'{scenario}' runs on the {only} path only (--path {only}).");

        try
        {
            switch (scenario)
            {
                case "smoke":
                    return new(scenario, RateSchedule.Constant(Smoke.Rate, Smoke.Duration), pipeline);
                case "steady":
                    return new(scenario, RateSchedule.Constant(
                        options.Rate ?? throw new LoadTestException("steady needs --rate."),
                        options.Duration ?? TimeSpan.FromMinutes(10)), pipeline);
                case "ramp":
                    return new(scenario, RateSchedule.Ramp(options.Rates ?? DefaultRampRates, options.StepDuration, options.Warmup), pipeline)
                    {
                        StopsAtFirstFailedStep = true,
                    };
                case "burst":
                    return new(scenario, RateSchedule.Burst(options.BurstCount), pipeline);
                case "soak":
                    return new(scenario, RateSchedule.Constant(options.Rate ?? 5, options.Duration ?? TimeSpan.FromHours(2)), pipeline);
                case "hot-session":
                {
                    var sessions = pipeline.Sessions > 0 ? pipeline.Sessions : DefaultHotSessions;
                    var rate = options.Rate ?? 20;
                    var duration = options.Duration ?? TimeSpan.FromMinutes(3);
                    if (path == "pipeline")
                        return new(scenario, RateSchedule.Constant(rate, duration), pipeline with { Sessions = sessions });

                    // The accounts are created first and left to link, so the measured step holds
                    // updates only and no update waits for its account to exist.
                    return new(scenario,
                        RateSchedule.Sequence(
                        [
                            new RateStep(0, double.PositiveInfinity, TimeSpan.Zero, TimeSpan.Zero, sessions)
                            {
                                Label = "create the accounts", DrainAfter = true, Judged = false,
                            },
                            new RateStep(1, rate, duration, TimeSpan.Zero) { Label = "update them in turn" },
                        ]),
                        pipeline with { Sessions = sessions })
                    {
                        HotAccounts = sessions,
                    };
                }

                case "slow-consumer":
                {
                    var delay = options.DelayMs ?? (pipeline.HandlerMs > 0 ? pipeline.HandlerMs : DefaultSlowHandlerMs);
                    var schedule = RateSchedule.Constant(options.Rate ?? 5, options.Duration ?? TimeSpan.FromMinutes(3));
                    return path == "pipeline"
                        ? new(scenario, schedule, pipeline with { HandlerMs = delay })
                        : new(scenario, schedule, pipeline) { ErpDelayMs = delay };
                }

                case "payload":
                    return new(scenario, PayloadSteps(options), pipeline);
                case "failure-storm":
                    return new(scenario, StormSteps(options), pipeline)
                    {
                        StormStep = 1,
                        FailureRate = options.FailureRate,
                        FailureReason = options.FailureReason,
                    };
                default:
                    return new(scenario, VolumeSteps(options), pipeline);
            }
        }
        catch (ArgumentException exception)
        {
            throw new LoadTestException(exception.Message, exception);
        }
    }

    // One step per payload size, all at one rate, so the sizes can be compared.
    private static RateSchedule PayloadSteps(ScenarioOptions options)
    {
        var sizes = options.PayloadSizes ?? DefaultPayloadSizes;
        if (sizes.Count == 0) throw new LoadTestException("payload needs at least one size (--payload-sizes).");
        foreach (var size in sizes)
        {
            if (size is < 1 or > PipelineOptions.MaxPayloadBytes)
                throw new LoadTestException($"Payload size {size} is outside 1 to {PipelineOptions.MaxPayloadBytes} bytes (200 KiB).");
        }

        var duration = options.Duration ?? TimeSpan.FromMinutes(2);
        var warmup = options.Warmup < duration ? options.Warmup : TimeSpan.Zero;
        return RateSchedule.Sequence(sizes
            .Select((size, i) => new RateStep(i, options.Rate ?? 10, duration, warmup) { PayloadBytes = size, Label = Size(size) })
            .ToList());
    }

    // Three equal parts at one rate: before the storm, the storm, and after it.
    private static RateSchedule StormSteps(ScenarioOptions options)
    {
        if (options.FailureRate is not (> 0 and <= 1))
            throw new LoadTestException("--failure-rate must be more than 0 and at most 1.");
        var part = (options.Duration ?? TimeSpan.FromMinutes(6)) / 3;
        var rate = options.Rate ?? 2;
        return RateSchedule.Sequence(
        [
            new RateStep(0, rate, part, TimeSpan.Zero) { Label = "before the storm" },
            new RateStep(1, rate, part, TimeSpan.Zero) { Label = "storm: ERP error mode on" },
            new RateStep(2, rate, part, TimeSpan.Zero) { Label = "after the storm" },
        ]);
    }

    // For each volume: fill to it at the fill rate, let the queues empty, then measure at the run's rate.
    private static RateSchedule VolumeSteps(ScenarioOptions options)
    {
        var volumes = options.Volumes;
        if (volumes is null || volumes.Count == 0)
            throw new LoadTestException("data-volume needs --volumes: the message counts to fill to, such as 100000,1000000.");
        if (!(options.FillRate > 0)) throw new LoadTestException("--fill-rate must be more than 0.");
        var rate = options.Rate ?? 10;
        var duration = options.Duration ?? TimeSpan.FromMinutes(2);
        var warmup = options.Warmup < duration ? options.Warmup : TimeSpan.Zero;
        var steps = new List<RateStep>();
        long published = 0;
        foreach (var volume in volumes)
        {
            var fill = volume - published;
            if (fill < 1)
            {
                throw new LoadTestException(
                    $"Volume {volume} is not above the {published} messages the run has published by then. Volumes must rise by more than a measured step sends.");
            }

            // The count is exact: derived back from the duration it could come out one short.
            var fillStep = new RateStep(steps.Count, options.FillRate, TimeSpan.FromSeconds(fill / options.FillRate), TimeSpan.Zero)
            {
                Label = string.Create(CultureInfo.InvariantCulture, $"fill to {volume}"),
                Count = fill,
                AcceptedTarget = volume,
                DrainAfter = true,
                Judged = false,
            };
            steps.Add(fillStep);
            var measure = new RateStep(steps.Count, rate, duration, warmup)
            {
                Label = string.Create(CultureInfo.InvariantCulture, $"measure at {volume}"),
                DrainAfter = true,
            };
            steps.Add(measure);
            published += fillStep.RequestCount + measure.RequestCount;
        }

        return RateSchedule.Sequence(steps);
    }

    private static string Size(int bytes) => bytes % 1024 == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024} KiB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes");

    /// <summary>Parses a comma-separated list of whole numbers, such as <c>100000,1000000</c>.</summary>
    public static IReadOnlyList<long> ParseCounts(string value, string option)
    {
        ArgumentNullException.ThrowIfNull(value);
        var counts = new List<long>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                throw new LoadTestException($"'{part}' in {option} is not a whole number.");
            counts.Add(count);
        }

        return counts;
    }

    /// <summary>Parses a comma-separated list of rates, such as <c>0.5,1,2,4</c>.</summary>
    public static IReadOnlyList<double> ParseRates(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var rates = new List<double>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate))
                throw new LoadTestException($"'{part}' in --rates is not a number.");
            rates.Add(rate);
        }

        return rates;
    }
}

/// <summary>Durations on the command line: <c>90s</c>, <c>3m</c>, <c>1h</c>, <c>500ms</c>, a number of seconds, or <c>hh:mm:ss</c>.</summary>
internal static class DurationParser
{
    /// <summary>Parses a duration.</summary>
    public static TimeSpan Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = value.Trim();
        (string Suffix, double Seconds)[] units = [("ms", 0.001), ("s", 1), ("m", 60), ("h", 3600)];
        foreach (var (suffix, seconds) in units)
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(text[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount >= 0)
                return TimeSpan.FromSeconds(amount * seconds);
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain) && plain >= 0)
            return TimeSpan.FromSeconds(plain);
        if (text.Contains(':', StringComparison.Ordinal) && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) && span >= TimeSpan.Zero)
            return span;
        throw new LoadTestException($"'{value}' is not a duration. Use 90s, 3m, 1h, 500ms or hh:mm:ss.");
    }
}
