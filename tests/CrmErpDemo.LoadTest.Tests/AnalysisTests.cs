#pragma warning disable CA1707, CA2007

using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

[TestClass]
public sealed class StopRuleTests
{
    // The fixtures are one 3-minute ramp step at 4/s with a 1-minute warm-up: 4 × 5 s = 20 messages allowed.
    private static readonly RateStep Step = new(0, 4, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));
    private static readonly StepDispatch Dispatch = new(0, TimeSpan.Zero, TimeSpan.FromMinutes(3), 720, 0, TimeSpan.Zero, 0, false);
    private static readonly RequestStats Clean = new(720, 718, 718, 0);

    [TestMethod]
    public void A_series_that_wobbles_without_growing_is_sustained()
    {
        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
        Assert.AreEqual(20, verdict.Threshold);
        Assert.AreEqual(25, verdict.SampleCount, "Samples from 60 s to 180 s.");
    }

    [TestMethod]
    public void A_growing_subscription_fails_the_step_and_is_named()
    {
        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, RecordedSeries.Load("dataplatform-growing.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.AreEqual("DataPlatformEndpoint/DataPlatformEndpoint", verdict.GrowingSeries);
        Assert.AreEqual(48, verdict.Growth, 1, "2 messages per 5 s over the 120 s judged.");
        StringAssert.Contains(verdict.Reasons[0], "DataPlatformEndpoint/DataPlatformEndpoint grew by", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_growing_outbox_fails_the_step()
    {
        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, RecordedSeries.Load("outbox-growing.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.AreEqual(StopRule.OutboxSeries, verdict.GrowingSeries);
    }

    [TestMethod]
    public void Growth_during_the_warmup_does_not_count()
    {
        // Backlog builds to 100 in the first minute, then stays flat.
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("ErpEndpoint/ErpEndpoint", Math.Min(i * 9, 100))])).ToList();

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
    }

    [TestMethod]
    public void Failed_requests_at_one_in_a_thousand_fail_the_step()
    {
        var verdict = StopRule.Evaluate(
            Step, Dispatch, new RequestStats(1000, 1000, 999, 1), RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        StringAssert.Contains(verdict.Reasons.Single(), "requests failed", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Send_lag_at_one_percent_fails_the_step()
    {
        var lagging = Dispatch with { Lagged = 8 };

        var verdict = StopRule.Evaluate(Step, lagging, Clean, RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        StringAssert.Contains(verdict.Reasons.Single(), "issued late", StringComparison.Ordinal);
    }

    [TestMethod]
    public void At_low_rates_one_message_in_flight_does_not_fail_the_step()
    {
        // 0.05/s allows 0.25 messages; the one-message floor keeps a single in-flight message from failing it.
        var slow = new RateStep(0, 0.05, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("DataPlatformEndpoint/DataPlatformEndpoint", i == 36 ? 1 : 0)])).ToList();

        var verdict = StopRule.Evaluate(slow, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.AreEqual(1, verdict.Threshold);
        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
    }

    [TestMethod]
    public void Too_few_samples_cannot_sustain_a_step()
    {
        var samples = new[] { Samples.At(100, []), Samples.At(170, []) };

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
    }

    [TestMethod]
    public void Growth_is_the_trend_times_the_window()
    {
        var points = Enumerable.Range(0, 25).Select(i => (Seconds: 60.0 + (i * 5), Value: 3.0 + (0.5 * i))).ToList();

        Assert.AreEqual(12, StopRule.Growth(points, 120), 1e-9);
        Assert.AreEqual(0, StopRule.Growth([(1, 5), (1, 9)], 120));
    }
}

[TestClass]
public sealed class CorrectnessCheckTests
{
    private static readonly CrmRunReport Crm = new("r1", 100, 100, []);
    private static readonly ErpRunReport Erp = new("r1", 100, 100, 0, 0, [], new OutboxDepth(0, 0, null));

    [TestMethod]
    public void A_clean_run_passes_every_check()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true));

        Assert.IsTrue(checks.All(c => c.Passed), string.Join("; ", checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.HasCount(6, checks);
    }

    [TestMethod]
    public void Unlinked_accounts_fail_created_equals_linked()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm with { Linked = 97 }, Erp, 0, 0, 0, 0, true));

        Assert.IsFalse(Check(checks, "created = linked").Passed);
    }

    [TestMethod]
    public void A_lost_create_fails_the_accepted_check()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(101, Crm, Erp, 0, 0, 0, 0, true));

        Assert.IsFalse(Check(checks, "every accepted request created an account").Passed);
    }

    [TestMethod]
    [DataRow(1, 0, 101)]
    [DataRow(0, 1, 101)]
    [DataRow(0, 0, 99)]
    public void Duplicate_missing_or_orphaned_ERP_customers_fail(int duplicates, int withoutAccount, int customers)
    {
        var erp = Erp with { DuplicateAccounts = duplicates, WithoutCrmAccount = withoutAccount, Customers = customers, CrmAccounts = customers == 99 ? 99 : 100 };

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, erp, 0, 0, 0, 0, true));

        Assert.IsFalse(Check(checks, "exactly one ERP customer per CRM account").Passed);
    }

    [TestMethod]
    public void New_dead_letters_or_failures_fail_and_a_missing_drain_fails()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 2, 0, 3, 0, false));

        Assert.IsFalse(Check(checks, "no dead-lettered messages").Passed);
        Assert.IsFalse(Check(checks, "no Failed messages").Passed);
        Assert.IsFalse(Check(checks, "drained").Passed);
    }

    [TestMethod]
    public void Injected_failures_pass_when_the_count_matches()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 5, 5, true));

        Assert.IsTrue(Check(checks, "Failed messages match the injected failures").Passed);
    }

    [TestMethod]
    public void Unreadable_run_reports_fail_their_checks()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, null, null, 0, 0, 0, 0, true));

        Assert.IsFalse(Check(checks, "created = linked").Passed);
        Assert.IsFalse(Check(checks, "exactly one ERP customer per CRM account").Passed);
    }

    [TestMethod]
    public void Only_dead_letters_added_during_the_run_count()
    {
        var before = new BrokerSnapshot([Samples.Queue("UnroutedHubEndpoint/UnroutedHubEndpoint", 0, 4)], new Dictionary<string, long>());
        var after = new BrokerSnapshot(
            [Samples.Queue("UnroutedHubEndpoint/UnroutedHubEndpoint", 0, 4), Samples.Queue("CrmEndpoint/CrmEndpoint", 0, 2)],
            new Dictionary<string, long>());

        Assert.AreEqual(2, CorrectnessChecks.NewDeadLetters(before, after));
        Assert.AreEqual(0, CorrectnessChecks.NewDeadLetters(after, before), "A purge between reads is not negative.");
    }

    [TestMethod]
    public void Only_Monitor_failures_added_during_the_run_count()
    {
        EndpointOutcome[] before = [new("ErpEndpoint", 3, 0, 0, 0, 0)];
        EndpointOutcome[] after = [new("ErpEndpoint", 5, 1, 0, 0, 1), new("CrmEndpoint", 1, 0, 0, 0, 0)];

        Assert.AreEqual(3, CorrectnessChecks.NewOutcomes(before, after, e => e.Failed));
    }

    private static CheckResult Check(IReadOnlyList<CheckResult> checks, string name) => checks.Single(c => c.Name == name);
}

[TestClass]
public sealed class RunAnalysisTests
{
    [TestMethod]
    public void The_drain_rate_is_how_fast_a_backlog_fell_to_empty()
    {
        IReadOnlyList<(TimeSpan, long)> drain = [(TimeSpan.FromSeconds(100), 300), (TimeSpan.FromSeconds(105), 250), (TimeSpan.FromSeconds(130), 0), (TimeSpan.FromSeconds(135), 0)];

        Assert.AreEqual(10, RunAnalysis.DrainRate(drain));
    }

    [TestMethod]
    public void A_backlog_too_small_or_never_falling_has_no_or_zero_drain_rate()
    {
        Assert.IsNull(RunAnalysis.DrainRate([(TimeSpan.Zero, 5), (TimeSpan.FromSeconds(5), 0)]));
        Assert.AreEqual(0, RunAnalysis.DrainRate([(TimeSpan.Zero, 50), (TimeSpan.FromSeconds(5), 60)]));
    }

    [TestMethod]
    public void Queues_report_peaks_and_drain_rates_and_skip_idle_subscriptions()
    {
        var samples = new[]
        {
            Samples.At(0, [Samples.Queue("A/A", 0), Samples.Queue("B/B", 0)]),
            Samples.At(5, [Samples.Queue("A/A", 40), Samples.Queue("B/B", 0)]),
            Samples.At(10, [Samples.Queue("A/A", 20), Samples.Queue("B/B", 0)], phase: "drain"),
            Samples.At(15, [Samples.Queue("A/A", 0), Samples.Queue("B/B", 0)], phase: "drain"),
        };

        var queues = RunAnalysis.Queues(samples, TimeSpan.FromSeconds(10));

        var a = queues.Single();
        Assert.AreEqual("A/A", a.Queue);
        Assert.AreEqual(40, a.PeakActive);
        Assert.AreEqual(20, a.ActiveAtSendEnd);
        Assert.AreEqual(4, a.DrainRate);
    }

    [TestMethod]
    public void Messages_per_transaction_sum_the_Monitor_minutes_of_the_run()
    {
        var start = new DateTimeOffset(2026, 11, 30, 12, 0, 30, TimeSpan.Zero);
        MonitorMinute[] minutes =
        [
            new(start.AddMinutes(-2).AddSeconds(-30), 1000, 1000, 0),
            new(start.AddSeconds(-30), 12, 10, 0),
            new(start.AddSeconds(30), 48, 40, 0),
        ];

        var (published, handled) = RunAnalysis.PerTransaction(minutes, start, start.AddMinutes(1.5), 10);

        Assert.AreEqual(6, published);
        Assert.AreEqual(5, handled);
    }

    [TestMethod]
    public void A_run_older_than_the_Monitor_hour_has_no_messages_per_transaction()
    {
        var start = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        MonitorMinute[] minutes = [new(start.AddMinutes(5), 10, 10, 0)];

        Assert.AreEqual((null, null), RunAnalysis.PerTransaction(minutes, start, start.AddMinutes(70), 10));
    }
}
