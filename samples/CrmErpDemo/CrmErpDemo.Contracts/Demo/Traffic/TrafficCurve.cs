using System.Globalization;

namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>The rate a pattern asks for at one moment, and what the panel calls that moment.</summary>
/// <param name="PerMinute">Target actions per minute; 0 means wait.</param>
/// <param name="Phase">A short label, such as "10:24 Morning peak", "Burst" or "Importing 23/50".</param>
public readonly record struct TrafficRate(double PerMinute, string Phase);

/// <summary>
/// The usage patterns as pure functions of the time since the traffic started, so the
/// generator, the admin API's preview and the tests share one definition.
/// </summary>
public static class TrafficCurve
{
    // A working day as (hour, share of peak) points, joined by straight lines.
    private static readonly (double Hour, double Share)[] DayShape =
    [
        (0, 0.05), (6, 0.05), (8, 0.6), (10, 1.0), (11.5, 1.0), (12, 0.5), (13, 0.5),
        (13.5, 0.9), (16, 0.9), (18, 0.3), (20, 0.1), (22, 0.05), (24, 0.05),
    ];

    /// <summary>The length of one cycle of the pattern.</summary>
    public static TimeSpan CycleLength(TrafficSettings settings) => TimeSpan.FromMinutes(settings.Pattern switch
    {
        TrafficPattern.BusinessDay => settings.CycleMinutes,
        TrafficPattern.Bursts => settings.BurstEveryMinutes,
        _ => settings.BatchEveryMinutes,
    });

    /// <summary>Which cycle <paramref name="elapsed"/> falls in, counting from 0.</summary>
    public static long CycleIndex(TrafficSettings settings, TimeSpan elapsed) =>
        elapsed.Ticks / CycleLength(settings).Ticks;

    /// <summary>The rate the pattern asks for <paramref name="elapsed"/> after the traffic started.</summary>
    /// <param name="settings">The traffic settings (clamped).</param>
    /// <param name="elapsed">Time since the traffic started.</param>
    /// <param name="actionsThisCycle">Batch import: the creates already done in the current cycle.</param>
    public static TrafficRate RateAt(TrafficSettings settings, TimeSpan elapsed, int actionsThisCycle = 0)
    {
        var intoCycle = TimeSpan.FromTicks(elapsed.Ticks % CycleLength(settings).Ticks);
        switch (settings.Pattern)
        {
            case TrafficPattern.BusinessDay:
            {
                var hour = intoCycle / CycleLength(settings) * 24;
                var clock = TimeSpan.FromHours(hour).ToString(@"hh\:mm", CultureInfo.InvariantCulture);
                return new TrafficRate(settings.PeakPerMinute * DayShare(hour), $"{clock} {DayPhase(hour)}");
            }

            case TrafficPattern.Bursts:
                return intoCycle < TimeSpan.FromSeconds(settings.BurstSeconds)
                    ? new TrafficRate(settings.PeakPerMinute, "Burst")
                    : new TrafficRate(settings.PeakPerMinute * settings.BackgroundShare, "Background");

            default:
                return actionsThisCycle < settings.BatchSize
                    ? new TrafficRate(settings.PeakPerMinute, $"Importing {actionsThisCycle}/{settings.BatchSize}")
                    : new TrafficRate(0, "Waiting for next import");
        }
    }

    /// <summary>
    /// The pattern over one cycle as <paramref name="points"/> rates, for the panel's chart. Batch
    /// import assumes each batch runs at the peak rate until it is done.
    /// </summary>
    public static IReadOnlyList<double> Preview(TrafficSettings settings, int points = 48)
    {
        var cycle = CycleLength(settings);
        var batchLength = TimeSpan.FromMinutes((double)settings.BatchSize / settings.PeakPerMinute);
        var preview = new double[points];
        for (var i = 0; i < points; i++)
        {
            var at = cycle * i / points;
            preview[i] = settings.Pattern == TrafficPattern.BatchImport
                ? (at < batchLength ? settings.PeakPerMinute : 0)
                : RateAt(settings, at).PerMinute;
        }

        return preview;
    }

    private static double DayShare(double hour)
    {
        for (var i = 1; i < DayShape.Length; i++)
        {
            var (toHour, toShare) = DayShape[i];
            if (hour > toHour) continue;
            var (fromHour, fromShare) = DayShape[i - 1];
            return fromShare + (toShare - fromShare) * (hour - fromHour) / (toHour - fromHour);
        }

        return DayShape[^1].Share;
    }

    private static string DayPhase(double hour) => hour switch
    {
        < 6 => "Night",
        < 10 => "Morning ramp",
        < 11.5 => "Morning peak",
        < 13.5 => "Lunch",
        < 16 => "Afternoon peak",
        < 22 => "Evening",
        _ => "Night",
    };
}
