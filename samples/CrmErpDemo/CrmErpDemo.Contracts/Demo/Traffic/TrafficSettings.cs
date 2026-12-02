using System.Text.Json.Serialization;

namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>
/// How simulated users drive a demo API: the shape of their activity over time.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrafficPattern>))]
public enum TrafficPattern
{
    /// <summary>A working day compressed into a short cycle: quiet night, morning peak, lunch dip, afternoon peak.</summary>
    BusinessDay,

    /// <summary>A low background rate with a burst at the peak rate at the start of every cycle.</summary>
    Bursts,

    /// <summary>A batch of creates at the peak rate at the start of every cycle, then nothing.</summary>
    BatchImport,
}

/// <summary>
/// The settings of the simulated traffic one demo API generates (crm-api and erp-api each hold
/// their own). Only the fields of the selected pattern matter.
/// </summary>
public sealed record TrafficSettings
{
    /// <summary>The lowest selectable peak rate.</summary>
    public const int MinPeakPerMinute = 10;

    /// <summary>
    /// The highest selectable peak rate. Every action is a real HTTP round-trip and SQL write;
    /// the Azure demo's Basic (5 DTU) databases don't sustain much more.
    /// </summary>
    public const int MaxPeakPerMinute = 300;

    /// <summary>The usage pattern.</summary>
    public TrafficPattern Pattern { get; init; } = TrafficPattern.BusinessDay;

    /// <summary>The highest rate the pattern reaches, in actions per minute.</summary>
    public int PeakPerMinute { get; init; } = 60;

    /// <summary>Business day: the real minutes one simulated 24-hour day takes.</summary>
    public int CycleMinutes { get; init; } = 10;

    /// <summary>Bursts: the minutes from one burst to the next.</summary>
    public int BurstEveryMinutes { get; init; } = 5;

    /// <summary>Bursts: how long each burst lasts, in seconds.</summary>
    public int BurstSeconds { get; init; } = 30;

    /// <summary>Bursts: the rate between bursts, as a share of the peak (0 to 1).</summary>
    public double BackgroundShare { get; init; } = 0.1;

    /// <summary>Batch import: the records each import creates.</summary>
    public int BatchSize { get; init; } = 50;

    /// <summary>Batch import: the minutes from one import to the next.</summary>
    public int BatchEveryMinutes { get; init; } = 10;

    /// <summary>
    /// CRM only: whether some simulated accounts get a mistyped country that ERP rejects.
    /// </summary>
    public bool Sloppy { get; init; }

    /// <summary>These settings with every field within the range the demo supports.</summary>
    public TrafficSettings Clamped()
    {
        var burstEvery = Math.Clamp(BurstEveryMinutes, 1, 60);
        return this with
        {
            PeakPerMinute = Math.Clamp(PeakPerMinute, MinPeakPerMinute, MaxPeakPerMinute),
            CycleMinutes = Math.Clamp(CycleMinutes, 1, 24 * 60),
            BurstEveryMinutes = burstEvery,
            BurstSeconds = Math.Clamp(BurstSeconds, 5, burstEvery * 60),
            BackgroundShare = double.IsFinite(BackgroundShare) ? Math.Clamp(BackgroundShare, 0, 1) : 0.1,
            BatchSize = Math.Clamp(BatchSize, 1, 1000),
            BatchEveryMinutes = Math.Clamp(BatchEveryMinutes, 1, 120),
        };
    }
}
