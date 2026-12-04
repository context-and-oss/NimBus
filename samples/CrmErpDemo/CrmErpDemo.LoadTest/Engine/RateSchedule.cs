using System.Globalization;

namespace CrmErpDemo.LoadTest.Engine;

/// <summary>
/// One step of a schedule: a constant rate for a duration, or (a burst) a fixed number of requests
/// issued as fast as possible. The first <see cref="Warmup"/> of a step is not judged by the stop rule.
/// </summary>
/// <param name="Index">Zero-based position in the schedule.</param>
/// <param name="Rate">Requests per second; <see cref="double.PositiveInfinity"/> for a burst.</param>
/// <param name="Duration">How long the step lasts; zero for a burst.</param>
/// <param name="Warmup">The leading part of the step the stop rule ignores.</param>
/// <param name="BurstCount">The number of requests in a burst; null for a rate step.</param>
internal sealed record RateStep(int Index, double Rate, TimeSpan Duration, TimeSpan Warmup, long? BurstCount = null)
{
    /// <summary>True for a burst step.</summary>
    public bool IsBurst => BurstCount is not null;

    /// <summary>What the step is for, when a scenario's steps differ in more than their rate: <c>storm</c>, <c>fill to 100000</c>.</summary>
    public string? Label { get; init; }

    /// <summary>The payload size of the step's messages, when a scenario varies it per step (<c>payload</c>); null for the run's size.</summary>
    public int? PayloadBytes { get; init; }

    /// <summary>True when the run waits for every queue to empty after this step, before the next one starts.</summary>
    public bool DrainAfter { get; init; }

    /// <summary>False for a step that only prepares the next one (a fill), which the stop rule does not judge.</summary>
    public bool Judged { get; init; } = true;

    /// <summary>
    /// An exact number of requests for a rate step, when the count matters more than the duration (a
    /// fill). Null for <c>floor(rate × duration)</c>, which can come out one short of a count the
    /// duration was derived from.
    /// </summary>
    public long? Count { get; init; }

    /// <summary>
    /// How many publishes the run must have had accepted when this step ends, for the next step's
    /// label to be true (a fill "to 10000"). Null when the step promises nothing.
    /// </summary>
    public long? AcceptedTarget { get; init; }

    /// <summary>How many requests the step issues: the burst count, the exact count, or <c>floor(rate × duration)</c>.</summary>
    public long RequestCount => BurstCount ?? Count ?? (long)Math.Floor((Rate * Duration.TotalSeconds) + 1e-9);

    /// <summary>When request <paramref name="i"/> of the step is due, from the step's start.</summary>
    public TimeSpan DueOffset(long i) => IsBurst ? TimeSpan.Zero : TimeSpan.FromSeconds(i / Rate);

    /// <inheritdoc />
    public override string ToString() =>
        (IsBurst
            ? $"burst of {BurstCount}"
            : $"{Rate.ToString("0.###", CultureInfo.InvariantCulture)}/s for {Duration.TotalSeconds:0}s")
        + (Label is null ? "" : $" ({Label})");
}

/// <summary>The rate a run injects over time: constant, rising steps, or a burst.</summary>
internal sealed class RateSchedule
{
    private RateSchedule(string shape, IReadOnlyList<RateStep> steps)
    {
        Shape = shape;
        Steps = steps;
    }

    /// <summary><c>constant</c>, <c>steps</c> or <c>burst</c>.</summary>
    public string Shape { get; }

    /// <summary>The steps, in order.</summary>
    public IReadOnlyList<RateStep> Steps { get; }

    /// <summary>The number of requests the whole schedule issues if no step stops it.</summary>
    public long TotalRequests => Steps.Sum(s => s.RequestCount);

    /// <summary>One rate for one duration. The whole step is judged (no warm-up).</summary>
    public static RateSchedule Constant(double rate, TimeSpan duration, TimeSpan? warmup = null)
    {
        ValidateRate(rate);
        ValidateDuration(duration, warmup ?? TimeSpan.Zero);
        return new RateSchedule("constant", [new RateStep(0, rate, duration, warmup ?? TimeSpan.Zero)]);
    }

    /// <summary>Rising rates, each held for <paramref name="stepDuration"/>; the ramp scenario.</summary>
    public static RateSchedule Ramp(IReadOnlyList<double> rates, TimeSpan stepDuration, TimeSpan warmup)
    {
        ArgumentNullException.ThrowIfNull(rates);
        if (rates.Count == 0) throw new ArgumentException("A ramp needs at least one rate.", nameof(rates));
        ValidateDuration(stepDuration, warmup);
        for (var i = 0; i < rates.Count; i++)
        {
            ValidateRate(rates[i]);
            if (i > 0 && rates[i] <= rates[i - 1])
                throw new ArgumentException($"Ramp rates must rise; {rates[i]} follows {rates[i - 1]}.", nameof(rates));
        }

        return new RateSchedule("steps", rates.Select((rate, i) => new RateStep(i, rate, stepDuration, warmup)).ToList());
    }

    /// <summary><paramref name="count"/> requests issued as fast as the tool can.</summary>
    public static RateSchedule Burst(long count)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count), count, "A burst needs at least one request.");
        return new RateSchedule("burst", [new RateStep(0, double.PositiveInfinity, TimeSpan.Zero, TimeSpan.Zero, count)]);
    }

    /// <summary>
    /// Steps a scenario put together itself (<c>payload</c>, <c>failure-storm</c>, <c>data-volume</c>).
    /// Each rate step is validated like a ramp's; the rates need not rise.
    /// </summary>
    public static RateSchedule Sequence(IReadOnlyList<RateStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0) throw new ArgumentException("A schedule needs at least one step.", nameof(steps));
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.Index != i) throw new ArgumentException($"Step {i} carries index {step.Index}.", nameof(steps));
            if (step.IsBurst)
            {
                if (step.BurstCount < 1) throw new ArgumentOutOfRangeException(nameof(steps), step.BurstCount, "A burst needs at least one request.");
                continue;
            }

            ValidateRate(step.Rate);
            ValidateDuration(step.Duration, step.Warmup);
        }

        return new RateSchedule("steps", steps);
    }

    private static void ValidateRate(double rate)
    {
        if (!(rate > 0) || double.IsInfinity(rate))
            throw new ArgumentOutOfRangeException(nameof(rate), rate, "A rate must be a positive number of requests per second.");
    }

    private static void ValidateDuration(TimeSpan duration, TimeSpan warmup)
    {
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "A step must last longer than zero.");
        if (warmup < TimeSpan.Zero || warmup >= duration)
            throw new ArgumentOutOfRangeException(nameof(warmup), warmup, "The warm-up must be shorter than the step.");
    }
}
