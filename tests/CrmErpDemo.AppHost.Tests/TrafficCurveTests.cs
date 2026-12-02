#pragma warning disable CA1707, CA2007
using CrmErpDemo.Contracts.Demo.Traffic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The usage patterns behind simulated CRM and ERP traffic: how many actions a minute each
/// pattern asks for at a point in its cycle, and what the panel calls that moment.
/// </summary>
[TestClass]
public sealed class TrafficCurveTests
{
    private static readonly TrafficSettings Day = new() { Pattern = TrafficPattern.BusinessDay, PeakPerMinute = 100, CycleMinutes = 24 };

    // A 24-minute cycle makes one simulated hour one real minute.
    private static TimeSpan Hour(double hour) => TimeSpan.FromMinutes(hour);

    [TestMethod]
    public void Business_day_is_quiet_at_night()
    {
        var rate = TrafficCurve.RateAt(Day, Hour(3));

        Assert.AreEqual(5, rate.PerMinute, 0.01);
        StringAssert.Contains(rate.Phase, "Night", StringComparison.Ordinal);
        StringAssert.StartsWith(rate.Phase, "03:00", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Business_day_peaks_mid_morning_and_dips_at_lunch()
    {
        Assert.AreEqual(100, TrafficCurve.RateAt(Day, Hour(10.5)).PerMinute, 0.01);
        Assert.AreEqual(50, TrafficCurve.RateAt(Day, Hour(12.5)).PerMinute, 0.01);
        Assert.AreEqual(90, TrafficCurve.RateAt(Day, Hour(15)).PerMinute, 0.01);
        StringAssert.Contains(TrafficCurve.RateAt(Day, Hour(12.5)).Phase, "Lunch", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Business_day_ramps_between_its_points()
    {
        var early = TrafficCurve.RateAt(Day, Hour(7)).PerMinute;
        var later = TrafficCurve.RateAt(Day, Hour(9)).PerMinute;

        Assert.IsTrue(early > 5 && early < later && later < 100, $"{early} then {later}");
    }

    [TestMethod]
    public void Business_day_repeats_every_cycle()
    {
        Assert.AreEqual(
            TrafficCurve.RateAt(Day, Hour(10.5)).PerMinute,
            TrafficCurve.RateAt(Day, Hour(24 + 10.5)).PerMinute,
            0.001);
    }

    [TestMethod]
    public void Bursts_hit_the_peak_at_the_start_of_each_cycle_and_idle_at_the_background_share()
    {
        var settings = new TrafficSettings
        {
            Pattern = TrafficPattern.Bursts, PeakPerMinute = 200, BurstEveryMinutes = 5, BurstSeconds = 30, BackgroundShare = 0.1,
        };

        Assert.AreEqual(200, TrafficCurve.RateAt(settings, TimeSpan.FromSeconds(0)).PerMinute, 0.01);
        Assert.AreEqual(200, TrafficCurve.RateAt(settings, TimeSpan.FromSeconds(29)).PerMinute, 0.01);
        Assert.AreEqual(20, TrafficCurve.RateAt(settings, TimeSpan.FromSeconds(30)).PerMinute, 0.01);
        Assert.AreEqual(200, TrafficCurve.RateAt(settings, TimeSpan.FromMinutes(5)).PerMinute, 0.01);
        Assert.AreEqual("Burst", TrafficCurve.RateAt(settings, TimeSpan.FromSeconds(10)).Phase);
        Assert.AreEqual("Background", TrafficCurve.RateAt(settings, TimeSpan.FromMinutes(2)).Phase);
    }

    [TestMethod]
    public void Batch_import_runs_at_the_peak_until_the_batch_is_done_then_waits()
    {
        var settings = new TrafficSettings
        {
            Pattern = TrafficPattern.BatchImport, PeakPerMinute = 120, BatchSize = 50, BatchEveryMinutes = 10,
        };

        var importing = TrafficCurve.RateAt(settings, TimeSpan.FromSeconds(5), actionsThisCycle: 23);
        var done = TrafficCurve.RateAt(settings, TimeSpan.FromSeconds(40), actionsThisCycle: 50);

        Assert.AreEqual(120, importing.PerMinute, 0.01);
        Assert.AreEqual("Importing 23/50", importing.Phase);
        Assert.AreEqual(0, done.PerMinute);
        Assert.AreEqual("Waiting for next import", done.Phase);
    }

    [TestMethod]
    public void Cycle_index_tells_the_generator_when_a_new_batch_starts()
    {
        var settings = new TrafficSettings { Pattern = TrafficPattern.BatchImport, BatchEveryMinutes = 10 };

        Assert.AreEqual(0, TrafficCurve.CycleIndex(settings, TimeSpan.FromMinutes(9.9)));
        Assert.AreEqual(1, TrafficCurve.CycleIndex(settings, TimeSpan.FromMinutes(10)));
    }

    [TestMethod]
    [DataRow(TrafficPattern.BusinessDay)]
    [DataRow(TrafficPattern.Bursts)]
    [DataRow(TrafficPattern.BatchImport)]
    public void Preview_has_48_points_within_zero_and_the_peak(TrafficPattern pattern)
    {
        var settings = new TrafficSettings { Pattern = pattern, PeakPerMinute = 80 };

        var preview = TrafficCurve.Preview(settings);

        Assert.HasCount(48, preview);
        Assert.IsTrue(preview.All(p => p >= 0 && p <= 80), string.Join(", ", preview));
        Assert.AreEqual(80, preview.Max(), 0.01);
    }

    [TestMethod]
    public void Batch_import_preview_shows_the_batch_then_silence()
    {
        // 60 creates at 120/min take 30 s of a 10-minute cycle; the 48 points are 12.5 s apart,
        // so the points at 0, 12.5 and 25 s fall inside the batch.
        var settings = new TrafficSettings { Pattern = TrafficPattern.BatchImport, PeakPerMinute = 120, BatchSize = 60, BatchEveryMinutes = 10 };

        var preview = TrafficCurve.Preview(settings);

        Assert.IsTrue(preview.Take(3).All(p => p == 120), string.Join(", ", preview));
        Assert.IsTrue(preview.Skip(3).All(p => p == 0), string.Join(", ", preview));
    }

    [TestMethod]
    public void Settings_are_clamped_to_what_the_demo_supports()
    {
        var clamped = new TrafficSettings
        {
            PeakPerMinute = 5000, CycleMinutes = 0, BurstEveryMinutes = 0, BurstSeconds = 9999,
            BackgroundShare = 3, BatchSize = 0, BatchEveryMinutes = -1,
        }.Clamped();

        Assert.AreEqual(TrafficSettings.MaxPeakPerMinute, clamped.PeakPerMinute);
        Assert.AreEqual(1, clamped.CycleMinutes);
        Assert.AreEqual(1, clamped.BurstEveryMinutes);
        Assert.AreEqual(60, clamped.BurstSeconds, "A burst can't outlast its cycle.");
        Assert.AreEqual(1, clamped.BackgroundShare);
        Assert.AreEqual(1, clamped.BatchSize);
        Assert.AreEqual(1, clamped.BatchEveryMinutes);
        Assert.AreEqual(TrafficSettings.MinPeakPerMinute, new TrafficSettings { PeakPerMinute = 1 }.Clamped().PeakPerMinute);
    }
}
