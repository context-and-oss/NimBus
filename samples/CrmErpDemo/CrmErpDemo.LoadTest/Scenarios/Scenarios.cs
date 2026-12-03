using System.Globalization;
using CrmErpDemo.LoadTest.Engine;

namespace CrmErpDemo.LoadTest.Scenarios;

/// <summary>What the command line says about the load shape.</summary>
/// <param name="Rate">The <c>steady</c> rate.</param>
/// <param name="Duration">The <c>steady</c> duration.</param>
/// <param name="Rates">The <c>ramp</c> rates; null for the default ladder.</param>
/// <param name="StepDuration">How long each ramp step lasts.</param>
/// <param name="Warmup">The part of each ramp step the stop rule ignores.</param>
/// <param name="BurstCount">The <c>burst</c> size.</param>
internal sealed record ScenarioOptions(
    double? Rate, TimeSpan? Duration, IReadOnlyList<double>? Rates, TimeSpan StepDuration, TimeSpan Warmup, long BurstCount);

/// <summary>The scenarios PR 1 ships (plan Decision 7) and the schedule each one runs.</summary>
internal static class ScenarioCatalog
{
    /// <summary>The scenarios this version runs.</summary>
    public static readonly IReadOnlyList<string> Names = ["smoke", "steady", "ramp", "burst"];

    /// <summary>The scenarios the plan adds with the pipeline path (PR 2).</summary>
    public static readonly IReadOnlyList<string> Later = ["hot-session", "payload", "failure-storm", "slow-consumer", "soak", "data-volume"];

    /// <summary>The default ramp ladder, in transactions per second.</summary>
    public static readonly IReadOnlyList<double> DefaultRampRates = [1, 2, 4, 6, 8, 12, 16, 24, 32, 48, 64];

    /// <summary>The <c>smoke</c> shape: 1 per second for a minute.</summary>
    public static readonly (double Rate, TimeSpan Duration) Smoke = (1, TimeSpan.FromMinutes(1));

    /// <summary>The schedule of a scenario.</summary>
    public static RateSchedule Build(string scenario, ScenarioOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            return scenario switch
            {
                "smoke" => RateSchedule.Constant(Smoke.Rate, Smoke.Duration),
                "steady" => RateSchedule.Constant(
                    options.Rate ?? throw new LoadTestException("steady needs --rate."),
                    options.Duration ?? TimeSpan.FromMinutes(10)),
                "ramp" => RateSchedule.Ramp(options.Rates ?? DefaultRampRates, options.StepDuration, options.Warmup),
                "burst" => RateSchedule.Burst(options.BurstCount),
                _ when Later.Contains(scenario) => throw new LoadTestException(
                    $"'{scenario}' arrives with the pipeline path (PR 2 of the load-test plan). This version runs: {string.Join(", ", Names)}."),
                _ => throw new LoadTestException($"Unknown scenario '{scenario}'. Use one of: {string.Join(", ", Names)}."),
            };
        }
        catch (ArgumentException exception)
        {
            throw new LoadTestException(exception.Message, exception);
        }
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
