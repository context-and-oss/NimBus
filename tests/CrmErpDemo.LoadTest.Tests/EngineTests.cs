#pragma warning disable CA1707, CA2007

using CrmErpDemo.LoadTest.Engine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

[TestClass]
public sealed class RateScheduleTests
{
    [TestMethod]
    [DataRow(1.0, 60, 60L)]
    [DataRow(4.0, 180, 720L)]
    [DataRow(0.05, 180, 9L)]
    [DataRow(2.5, 3, 7L)]
    public void A_rate_step_issues_rate_times_duration_requests(double rate, int seconds, long expected)
    {
        var schedule = RateSchedule.Constant(rate, TimeSpan.FromSeconds(seconds));

        Assert.AreEqual(expected, schedule.TotalRequests);
    }

    [TestMethod]
    public void Due_times_are_evenly_spaced_from_the_step_start()
    {
        var step = RateSchedule.Constant(4, TimeSpan.FromSeconds(10)).Steps[0];

        Assert.AreEqual(TimeSpan.Zero, step.DueOffset(0));
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), step.DueOffset(1));
        Assert.AreEqual(TimeSpan.FromSeconds(9.75), step.DueOffset(39));
    }

    [TestMethod]
    public void A_ramp_has_one_step_per_rate_with_the_shared_duration_and_warmup()
    {
        var schedule = RateSchedule.Ramp([1, 2, 4], TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));

        Assert.AreEqual("steps", schedule.Shape);
        CollectionAssert.AreEqual(new[] { 1.0, 2.0, 4.0 }, schedule.Steps.Select(s => s.Rate).ToArray());
        Assert.IsTrue(schedule.Steps.All(s => s.Duration == TimeSpan.FromMinutes(3) && s.Warmup == TimeSpan.FromMinutes(1)));
        Assert.AreEqual(180 + 360 + 720, schedule.TotalRequests);
    }

    [TestMethod]
    public void A_ramp_must_rise_and_its_warmup_must_be_shorter_than_a_step()
    {
        Assert.Throws<ArgumentException>(() => RateSchedule.Ramp([2, 2], TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentException>(() => RateSchedule.Ramp([], TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RateSchedule.Ramp([1], TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RateSchedule.Constant(0, TimeSpan.FromMinutes(1)));
    }

    [TestMethod]
    public void A_burst_issues_every_request_at_once()
    {
        var step = RateSchedule.Burst(500).Steps[0];

        Assert.IsTrue(step.IsBurst);
        Assert.AreEqual(500, step.RequestCount);
        Assert.AreEqual(TimeSpan.Zero, step.DueOffset(499));
    }
}

[TestClass]
public sealed class OpenLoopSchedulerTests
{
    [TestMethod]
    public async Task Requests_go_out_at_their_due_times_and_none_lag()
    {
        var clock = new ManualClock();
        var scheduler = new OpenLoopScheduler(clock, TimeSpan.FromMilliseconds(50));
        var step = RateSchedule.Constant(10, TimeSpan.FromSeconds(30)).Steps[0];
        var fired = new List<SendSlot>();

        var dispatch = await scheduler.RunStepAsync(step, 0, fired.Add, CancellationToken.None);

        Assert.HasCount(300, fired);
        Assert.AreEqual(0, dispatch.Lagged);
        Assert.AreEqual(TimeSpan.FromSeconds(30), dispatch.EndedAt, "The step waits out its duration.");
        for (var i = 0; i < fired.Count; i++)
        {
            Assert.AreEqual(i, fired[i].Sequence);
            Assert.AreEqual(TimeSpan.FromSeconds(i / 10.0), fired[i].Due);
            Assert.AreEqual(fired[i].Due, fired[i].Issued);
        }
    }

    [TestMethod]
    public async Task Sequence_numbers_continue_from_the_previous_step()
    {
        var clock = new ManualClock();
        var scheduler = new OpenLoopScheduler(clock, TimeSpan.FromMilliseconds(50));
        var schedule = RateSchedule.Ramp([1, 2], TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
        var fired = new List<SendSlot>();

        var first = await scheduler.RunStepAsync(schedule.Steps[0], 0, fired.Add, CancellationToken.None);
        var second = await scheduler.RunStepAsync(schedule.Steps[1], first.Issued, fired.Add, CancellationToken.None);

        Assert.AreEqual(10, second.FirstSequence);
        CollectionAssert.AreEqual(Enumerable.Range(0, 30).Select(i => (long)i).ToArray(), fired.Select(f => f.Sequence).ToArray());
        Assert.AreEqual(TimeSpan.FromSeconds(10), second.StartedAt);
        Assert.AreEqual(1, fired[10].StepIndex);
    }

    [TestMethod]
    public async Task A_tool_slower_than_the_schedule_counts_every_late_request_as_lag()
    {
        // 100/s means one request every 10 ms; issuing each takes the tool 20 ms, so it falls ever further behind.
        var clock = new ManualClock();
        var scheduler = new OpenLoopScheduler(clock, TimeSpan.FromMilliseconds(50));
        var step = RateSchedule.Constant(100, TimeSpan.FromSeconds(10)).Steps[0];

        var dispatch = await scheduler.RunStepAsync(step, 0, _ => clock.Advance(TimeSpan.FromMilliseconds(20)), CancellationToken.None);

        Assert.AreEqual(1000, dispatch.Issued, "Open loop: late requests are still sent, not dropped.");
        // Request i is issued at 20 ms × i and due at 10 ms × i: late by 10 ms × i, over 50 ms from i = 6.
        Assert.AreEqual(994, dispatch.Lagged);
        Assert.IsGreaterThan(99.0, dispatch.LagPercent);
        Assert.AreEqual(TimeSpan.FromMilliseconds(9990), dispatch.MaxLag);
    }

    [TestMethod]
    public async Task A_short_stall_lags_only_the_requests_it_delays()
    {
        var clock = new ManualClock();
        var scheduler = new OpenLoopScheduler(clock, TimeSpan.FromMilliseconds(50));
        var step = RateSchedule.Constant(10, TimeSpan.FromSeconds(10)).Steps[0];

        // A 250 ms stall while issuing request 20 (due 2.0 s) delays requests 21 and 22 (due 2.1 and 2.2 s) by
        // 150 and 50 ms; 22 is exactly at the tolerance, so only 21 counts. The scheduler then catches up.
        var dispatch = await scheduler.RunStepAsync(step, 0, slot =>
        {
            if (slot.Sequence == 20) clock.Advance(TimeSpan.FromMilliseconds(250));
        }, CancellationToken.None);

        Assert.AreEqual(100, dispatch.Issued);
        Assert.AreEqual(1, dispatch.Lagged);
        Assert.AreEqual(1.0, dispatch.LagPercent);
    }

    [TestMethod]
    public async Task A_burst_has_no_lag_and_does_not_wait()
    {
        var clock = new ManualClock();
        var scheduler = new OpenLoopScheduler(clock, TimeSpan.FromMilliseconds(50));

        var dispatch = await scheduler.RunStepAsync(
            RateSchedule.Burst(200).Steps[0], 0, _ => clock.Advance(TimeSpan.FromMilliseconds(5)), CancellationToken.None);

        Assert.AreEqual(200, dispatch.Issued);
        Assert.AreEqual(0, dispatch.Lagged);
        Assert.AreEqual(TimeSpan.FromSeconds(1), dispatch.EndedAt);
    }

    [TestMethod]
    public async Task Stopping_ends_the_step_early_without_an_exception()
    {
        var clock = new ManualClock();
        var scheduler = new OpenLoopScheduler(clock, TimeSpan.FromMilliseconds(50));
        using var stop = new CancellationTokenSource();

        var dispatch = await scheduler.RunStepAsync(RateSchedule.Constant(10, TimeSpan.FromSeconds(10)).Steps[0], 0, slot =>
        {
            if (slot.Sequence == 4) stop.Cancel();
        }, stop.Token);

        Assert.IsTrue(dispatch.Stopped);
        Assert.AreEqual(5, dispatch.Issued);
    }
}

[TestClass]
public sealed class PercentileTests
{
    [TestMethod]
    public void Nearest_rank_percentiles_of_one_to_a_hundred()
    {
        var summary = Percentiles.Summarize(Enumerable.Range(1, 100).Select(i => (double)i).Reverse())!;

        Assert.AreEqual(100, summary.Count);
        Assert.AreEqual(50, summary.P50);
        Assert.AreEqual(95, summary.P95);
        Assert.AreEqual(99, summary.P99);
        Assert.AreEqual(100, summary.Max);
        Assert.AreEqual(50.5, summary.Mean);
    }

    [TestMethod]
    public void Percentiles_are_exact_sample_values_without_interpolation()
    {
        double[] sorted = [10, 20, 30, 40];

        Assert.AreEqual(20, Percentiles.Of(sorted, 50));
        Assert.AreEqual(40, Percentiles.Of(sorted, 95));
        Assert.AreEqual(10, Percentiles.Of(sorted, 0));
        Assert.AreEqual(30, Percentiles.Of(sorted, 51), "Rank ceil(0.51 × 4) = 3.");
    }

    [TestMethod]
    public void One_slow_request_in_a_hundred_is_the_p99_and_not_the_p95()
    {
        var values = Enumerable.Repeat(100.0, 99).Append(5000);

        var summary = Percentiles.Summarize(values)!;

        Assert.AreEqual(100, summary.P95);
        Assert.AreEqual(100, summary.P99);
        Assert.AreEqual(5000, summary.Max);
    }

    [TestMethod]
    public void No_values_give_no_summary()
    {
        Assert.IsNull(Percentiles.Summarize([]));
    }
}

[TestClass]
public sealed class RequestLogTests
{
    [TestMethod]
    public void Counts_per_step_and_failure_reasons()
    {
        var log = new RequestLog();
        for (var i = 0; i < 4; i++) log.OnIssued(new SendSlot(i, i < 2 ? 0 : 1, TimeSpan.Zero, TimeSpan.Zero));
        log.OnCompleted(new RequestRecord(0, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(30), true, 201, null));
        log.OnCompleted(new RequestRecord(1, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(30), false, 500, "HTTP 500"));
        log.OnCompleted(new RequestRecord(2, 1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(30), true, 201, null));

        Assert.AreEqual(new RequestStats(2, 2, 1, 1), log.StatsFor(0));
        Assert.AreEqual(new RequestStats(2, 1, 1, 0), log.StatsFor(1));
        Assert.AreEqual(50.0, log.StatsFor(0).FailedPercent);
        Assert.AreEqual(1, log.InFlight);
        Assert.AreEqual(1, log.Errors["HTTP 500"]);
        Assert.AreEqual(30, log.Records[0].DurationMs);
        Assert.AreEqual(1, log.StatsFor(1).Unresolved, "Issued, and no outcome yet.");
    }

    [TestMethod]
    public void The_judged_part_of_a_step_leaves_out_requests_due_in_the_warmup()
    {
        // One step, warm-up to 60 s: a failure and a late send before it, one of each after it.
        var log = new RequestLog();
        (double Due, double Sent, bool Accepted)[] requests =
        [
            (10, 10, false), (20, 25, true), (70, 70, true), (80, 80, false), (90, 90.2, true), (100, 100.01, true),
        ];
        for (var i = 0; i < requests.Length; i++)
        {
            var (due, sent, accepted) = requests[i];
            log.OnIssued(new SendSlot(i, 0, TimeSpan.FromSeconds(due), TimeSpan.FromSeconds(due)));
            log.OnCompleted(new RequestRecord(i, 0, TimeSpan.FromSeconds(due), TimeSpan.FromSeconds(sent), TimeSpan.FromSeconds(sent + 0.03), accepted, accepted ? 201 : 500, null));
        }

        var judged = log.StatsFor(0, TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(50));
        var whole = log.StatsFor(0, lagTolerance: TimeSpan.FromMilliseconds(50));

        Assert.AreEqual(new RequestStats(4, 4, 3, 1, 1), judged, "Only the 200 ms wait counts; 10 ms is within the tolerance.");
        Assert.AreEqual(new RequestStats(6, 6, 4, 2, 2), whole);
        Assert.AreEqual(25.0, judged.LagPercent);
        Assert.AreEqual(0, log.StatsFor(0, TimeSpan.FromSeconds(60)).Lagged, "Without a tolerance (a burst) nothing lags.");
    }

    [TestMethod]
    public void A_request_is_timed_from_when_it_was_sent_and_lags_from_when_it_was_due()
    {
        var record = new RequestRecord(0, 0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3.25), true, 201, null);

        Assert.AreEqual(250, record.DurationMs, "The wait for a connection is not the target's response time.");
        Assert.AreEqual(TimeSpan.FromSeconds(2), record.Lag);
    }
}
