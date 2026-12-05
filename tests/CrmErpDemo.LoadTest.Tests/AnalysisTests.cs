#pragma warning disable CA1707, CA2007

using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

/// <summary>
/// The stop rule against <c>emulator-shipped-ramp.csv</c>: the samples.csv of the first baseline
/// ramp, unedited. The demo ran the <c>shipped</c> preset on the Service Bus emulator, with
/// 10-minute steps at 0.01, 0.02 and 0.05 accounts per second and a 2-minute warm-up.
/// dataplatform-adapter handles one message every 40 s (0.025/s), so it keeps up with the first
/// two steps, its backlog moving between 0 and 1, and falls behind in the third.
/// </summary>
[TestClass]
public sealed class RecordedRampTests
{
    private static readonly IReadOnlyList<Sample> Samples = RecordedSeries.Load("emulator-shipped-ramp.csv");

    [TestMethod]
    [DataRow(0, 0.01, 6)]
    [DataRow(1, 0.02, 12)]
    public void A_step_the_slowest_consumer_keeps_up_with_is_sustained(int stepIndex, double rate, int issued)
    {
        var verdict = Judge(stepIndex, rate, issued);

        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
        Assert.IsTrue(verdict.MinimumLimitApplied, "5 s of the rate is under one message.");
        Assert.AreEqual(1, verdict.Threshold);
        Assert.IsLessThan(0.5, verdict.Growth, "A backlog that moves between 0 and 1 has no trend.");
    }

    [TestMethod]
    public void The_step_above_the_slowest_consumers_ceiling_fails_and_names_it()
    {
        var verdict = Judge(2, 0.05, 30);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsFalse(verdict.Inconclusive);
        Assert.AreEqual("DataPlatformEndpoint/DataPlatformEndpoint", verdict.GrowingSeries);
        // 0.05/s in, 0.025/s out, over the 480 s judged: 12 messages.
        Assert.AreEqual(12, verdict.Growth, 0.5);
    }

    [TestMethod]
    public void Every_judged_window_holds_the_broker_and_the_outbox_in_every_sample()
    {
        foreach (var stepIndex in new[] { 0, 1, 2 })
        {
            var window = Samples.Where(s => s.StepIndex == stepIndex).ToList();
            Assert.IsGreaterThanOrEqualTo(120, window.Count, "10 minutes at one sample per 5 s.");
            Assert.IsTrue(window.All(s => s.Broker is not null && s.OutboxPending is not null));
        }
    }

    private static StepVerdict Judge(int stepIndex, double rate, int issued)
    {
        var own = Samples.Where(s => s.StepIndex == stepIndex).ToList();
        var step = new RateStep(stepIndex, rate, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2));
        var dispatch = new StepDispatch(stepIndex, own[0].Elapsed, own[^1].Elapsed, issued, 0, TimeSpan.Zero, 0, false);
        return StopRule.Evaluate(step, dispatch, new RequestStats(issued, issued, issued, 0), Samples, StopRuleOptions.Default);
    }
}

[TestClass]
public sealed class StopRuleTests
{
    // These three series are hand-made: one 3-minute ramp step at 4/s with a 1-minute warm-up, so
    // 4 × 5 s = 20 messages are allowed. RecordedRampTests below judges a series captured from a run.
    private static readonly RateStep Step = new(0, 4, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));
    private static readonly StepDispatch Dispatch = new(0, TimeSpan.Zero, TimeSpan.FromMinutes(3), 720, 0, TimeSpan.Zero, 0, false);
    private static readonly RequestStats Clean = new(720, 720, 720, 0);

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
        var lagging = Clean with { Lagged = 8 };

        var verdict = StopRule.Evaluate(Step, Dispatch, lagging, RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsFalse(verdict.Inconclusive, "A rule failed; that is a verdict.");
        StringAssert.Contains(verdict.Reasons.Single(), "sent late", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_scheduler_that_issued_late_does_not_decide_the_step_by_itself()
    {
        // Lag is judged where requests were sent, in the judged window; the dispatch counts the whole step.
        var verdict = StopRule.Evaluate(Step, Dispatch with { Lagged = 100 }, Clean, RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
    }

    [TestMethod]
    public void A_broker_that_went_unread_for_most_of_the_window_leaves_the_step_unjudged()
    {
        // 25 samples in the window, and the broker answered in 2 of them.
        var samples = Enumerable.Range(0, 37).Select(i => i % 10 == 0
            ? Samples.At(i * 5, [Samples.Queue("ErpEndpoint/ErpEndpoint", 0)])
            : new Sample(TimeSpan.FromSeconds(i * 5), "send", 0, 4, 0, 0, 0, null, 0, 0, null)).ToList();

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained, "No evidence is not a sustained step.");
        Assert.IsTrue(verdict.Inconclusive);
        StringAssert.Contains(verdict.Reasons.Single(), "the broker was read in only 2 of 25 samples", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_broker_that_never_answered_leaves_the_step_unjudged()
    {
        var samples = Enumerable.Range(0, 37)
            .Select(i => new Sample(TimeSpan.FromSeconds(i * 5), "send", 0, 4, 0, 0, 0, null, 0, 0, null)).ToList();

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsTrue(verdict.Inconclusive);
    }

    [TestMethod]
    public void An_outbox_that_went_unread_leaves_the_step_unjudged()
    {
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("ErpEndpoint/ErpEndpoint", 0)], outbox: null)).ToList();

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsTrue(verdict.Inconclusive);
        StringAssert.Contains(verdict.Reasons.Single(), StopRule.OutboxSeries + " was read in only 0 of 25 samples", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_few_missed_reads_do_not_stop_a_step_from_being_judged()
    {
        // The outbox misses 4 of the window's 25 samples: 84% coverage.
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("ErpEndpoint/ErpEndpoint", 0)], outbox: i is 14 or 20 or 26 or 32 ? null : 0)).ToList();

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
    }

    [TestMethod]
    public void Growth_that_was_seen_fails_the_step_even_when_other_evidence_is_missing()
    {
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("ErpEndpoint/ErpEndpoint", i * 2)], outbox: null)).ToList();

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsFalse(verdict.Inconclusive, "The backlog grew; the missing outbox does not soften that.");
        Assert.AreEqual("ErpEndpoint/ErpEndpoint", verdict.GrowingSeries);
    }

    [TestMethod]
    public void Requests_without_an_outcome_leave_the_step_unjudged()
    {
        // 720 issued, 700 answered and all accepted: the other 20 may still fail.
        var verdict = StopRule.Evaluate(Step, Dispatch, new RequestStats(720, 700, 700, 0), RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsTrue(verdict.Inconclusive);
        StringAssert.Contains(verdict.Reasons.Single(), "20 of 720 requests had no outcome", StringComparison.Ordinal);
    }

    [TestMethod]
    public void At_low_rates_one_message_in_flight_does_not_fail_the_step()
    {
        // 0.05/s allows 0.25 messages; the one-message floor keeps a single in-flight message from failing it.
        var slow = new RateStep(0, 0.05, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("DataPlatformEndpoint/DataPlatformEndpoint", i == 36 ? 1 : 0)])).ToList();

        var verdict = StopRule.Evaluate(slow, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.AreEqual(1, verdict.Threshold);
        Assert.IsTrue(verdict.MinimumLimitApplied, "The verdict says the limit was the minimum, not 5 seconds' worth.");
        Assert.IsTrue(verdict.Sustained, string.Join("; ", verdict.Reasons));
    }

    [TestMethod]
    public void At_low_rates_a_backlog_that_keeps_growing_still_fails_the_step()
    {
        // 0.05/s into a consumer that handles 0.03/s: the backlog gains a message every 50 s.
        var slow = new RateStep(0, 0.05, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1));
        var samples = Enumerable.Range(0, 37).Select(i => Samples.At(i * 5, [Samples.Queue("DataPlatformEndpoint/DataPlatformEndpoint", i / 10)])).ToList();

        var verdict = StopRule.Evaluate(slow, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsTrue(verdict.MinimumLimitApplied);
    }

    [TestMethod]
    public void From_a_fifth_of_a_message_per_second_the_limit_is_five_seconds_worth()
    {
        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, RecordedSeries.Load("sustained.csv"), StopRuleOptions.Default);

        Assert.IsFalse(verdict.MinimumLimitApplied);
    }

    [TestMethod]
    public void The_minimum_is_as_strict_as_the_plan_once_the_window_is_24_over_the_rate()
    {
        Assert.AreEqual(TimeSpan.FromMinutes(8), StopRule.WindowForPlanPrecision(0.05, StopRuleOptions.Default));
        Assert.AreEqual(TimeSpan.FromMinutes(2), StopRule.WindowForPlanPrecision(0.2, StopRuleOptions.Default), "At 0.2/s the two limits meet.");
    }

    [TestMethod]
    public void Too_few_samples_cannot_sustain_a_step()
    {
        var samples = new[] { Samples.At(100, []), Samples.At(170, []) };

        var verdict = StopRule.Evaluate(Step, Dispatch, Clean, samples, StopRuleOptions.Default);

        Assert.IsFalse(verdict.Sustained);
        Assert.IsTrue(verdict.Inconclusive);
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
    // 100 accounts, each linked to its own ERP customer.
    private static readonly (Guid Account, Guid Customer)[] Pairs =
        Enumerable.Range(0, 100).Select(_ => (Guid.NewGuid(), Guid.NewGuid())).ToArray();

    private static readonly CrmRunReport Crm = new("r1", 100, 100, [], Pairs.Select(p => new CrmLink(p.Account, p.Customer)).ToList());
    private static readonly ErpRunReport Erp = new(
        "r1", 100, 100, 0, 0, [], new OutboxDepth(0, 0, null), Pairs.Select(p => new ErpLink(p.Customer, p.Account)).ToList());

    private const string OnePerAccount = "exactly one ERP customer per CRM account, and the link names it";

    [TestMethod]
    public void A_clean_run_passes_every_check()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, 0));

        Assert.IsTrue(checks.All(c => c.Passed), string.Join("; ", checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.HasCount(8, checks);
    }

    [TestMethod]
    public void Unlinked_accounts_fail_created_equals_linked()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm with { Linked = 97 }, Erp, 0, 0, 0, 0, true, 0));

        Assert.IsFalse(Check(checks, "created = linked").Passed);
    }

    [TestMethod]
    public void A_lost_create_fails_the_accepted_check()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(101, Crm, Erp, 0, 0, 0, 0, true, 0));

        Assert.IsFalse(Check(checks, "every accepted request created an account").Passed);
    }

    [TestMethod]
    public void A_second_ERP_customer_for_one_account_fails()
    {
        var erp = Erp with { Links = [.. Erp.Links, new ErpLink(Guid.NewGuid(), Pairs[0].Account)] };

        var links = CorrectnessChecks.CompareLinks(Crm.Links, erp.Links);

        Assert.AreEqual(1, links.WithoutExactlyOne);
        Assert.IsFalse(Check(CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, erp, 0, 0, 0, 0, true, 0)), OnePerAccount).Passed);
    }

    [TestMethod]
    public void A_missing_ERP_customer_fails()
    {
        var erp = Erp with { Links = Erp.Links.Skip(1).ToList() };

        var links = CorrectnessChecks.CompareLinks(Crm.Links, erp.Links);

        Assert.AreEqual(1, links.WithoutExactlyOne);
        Assert.IsFalse(links.Matches);
    }

    [TestMethod]
    public void An_ERP_customer_without_a_CRM_account_fails()
    {
        var erp = Erp with { Links = [.. Erp.Links, new ErpLink(Guid.NewGuid(), null)] };

        var links = CorrectnessChecks.CompareLinks(Crm.Links, erp.Links);

        Assert.AreEqual(1, links.OutsideTheRun);
        Assert.IsFalse(links.Matches);
    }

    [TestMethod]
    public void Two_accounts_linked_to_each_others_customers_fail_although_every_count_matches()
    {
        // The counts are those of a clean run: 100 accounts, 100 linked, 100 customers, none duplicated.
        var crossed = Crm.Links.ToList();
        crossed[0] = new CrmLink(Pairs[0].Account, Pairs[1].Customer);
        crossed[1] = new CrmLink(Pairs[1].Account, Pairs[0].Customer);

        var links = CorrectnessChecks.CompareLinks(crossed, Erp.Links);
        var check = Check(CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm with { Links = crossed }, Erp, 0, 0, 0, 0, true, 0)), OnePerAccount);

        Assert.AreEqual(2, links.LinkedElsewhere);
        Assert.IsFalse(check.Passed);
        StringAssert.Contains(check.Detail, Pairs[0].Account.ToString(), StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_ERP_customer_naming_an_account_outside_the_run_fails_although_every_count_matches()
    {
        // One customer names an unrelated CRM account: still 100 customers with 100 distinct, non-null account ids.
        var erpLinks = Erp.Links.ToList();
        erpLinks[0] = new ErpLink(Pairs[0].Customer, Guid.NewGuid());

        var links = CorrectnessChecks.CompareLinks(Crm.Links, erpLinks);

        Assert.AreEqual(1, links.OutsideTheRun);
        Assert.AreEqual(1, links.WithoutExactlyOne, "The account that customer should have named has none.");
        Assert.IsFalse(links.Matches);
    }

    [TestMethod]
    public void An_unlinked_account_whose_customer_exists_counts_as_linked_elsewhere()
    {
        var unlinked = Crm.Links.ToList();
        unlinked[0] = new CrmLink(Pairs[0].Account, null);

        Assert.AreEqual(1, CorrectnessChecks.CompareLinks(unlinked, Erp.Links).LinkedElsewhere);
    }

    [TestMethod]
    public void Outbox_rows_parked_during_the_run_fail_and_older_ones_do_not()
    {
        Assert.AreEqual(2, CorrectnessChecks.NewParked(3, 5));
        Assert.AreEqual(0, CorrectnessChecks.NewParked(3, 3), "Rows parked before the run are not the run's.");
        Assert.IsNull(CorrectnessChecks.NewParked(3, null));

        Assert.IsFalse(Check(CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, 2)), "no parked outbox rows").Passed);
        Assert.IsTrue(Check(CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, 0)), "no parked outbox rows").Passed);
    }

    [TestMethod]
    public void An_outbox_that_could_not_be_read_at_the_end_fails_the_parked_check()
    {
        var check = Check(CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, null)), "no parked outbox rows");

        Assert.IsFalse(check.Passed);
        StringAssert.Contains(check.Detail, "could not be read", StringComparison.Ordinal);
    }

    [TestMethod]
    public void New_dead_letters_or_failures_fail_and_a_missing_drain_fails()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 2, 0, 3, 0, false, 0));

        Assert.IsFalse(Check(checks, "no dead-lettered messages").Passed);
        Assert.IsFalse(Check(checks, "no Failed messages").Passed);
        Assert.IsFalse(Check(checks, "drained").Passed);
    }

    [TestMethod]
    public void A_run_in_which_every_request_was_refused_fails_although_nothing_was_lost()
    {
        // Nothing accepted, so nothing created, linked or written to ERP: every count agrees at zero.
        var crm = new CrmRunReport("r1", 0, 0, [], []);
        var erp = new ErpRunReport("r1", 0, 0, 0, 0, [], new OutboxDepth(0, 0, null), []);

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(0, crm, erp, 0, 0, 0, 0, true, 0, FailedRequests: 60, EveryRequestMustBeAccepted: true));

        var accepted = Check(checks, "crm-api accepted every request");
        Assert.IsFalse(accepted.Passed);
        Assert.AreEqual("accepted 0, failed 60", accepted.Detail);
        Assert.IsTrue(checks.Where(c => c != accepted).All(c => c.Passed), "It is the only check that can tell.");
    }

    [TestMethod]
    public void Smoke_fails_on_a_single_refused_request_and_other_scenarios_do_not()
    {
        var smoke = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, 0, FailedRequests: 1, EveryRequestMustBeAccepted: true));
        var steady = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, 0, FailedRequests: 1));
        var nothing = CorrectnessChecks.Evaluate(new CorrectnessInput(0, Crm, Erp, 0, 0, 0, 0, true, 0, FailedRequests: 100));

        Assert.IsFalse(Check(smoke, "crm-api accepted every request").Passed);
        Assert.IsTrue(Check(steady, "crm-api accepted requests").Passed, "Refusals under load are a result, reported with the rate.");
        Assert.IsFalse(Check(nothing, "crm-api accepted requests").Passed);
    }

    [TestMethod]
    public void Outcomes_that_could_not_be_read_at_the_end_fail_their_checks()
    {
        Assert.IsNull(CorrectnessChecks.NewOutcomes([new EndpointOutcome("ErpEndpoint", 3, 0, 0, 0, 0)], null, e => e.Failed), "No read is not zero new failures.");
        Assert.IsNull(CorrectnessChecks.NewDeadLetters(new BrokerSnapshot([], new Dictionary<string, long>()), null));

        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, null, null, null, 0, true, 0));

        var deadLetters = Check(checks, "no dead-lettered messages");
        var failed = Check(checks, "no Failed messages");
        Assert.IsFalse(deadLetters.Passed);
        Assert.IsFalse(failed.Passed);
        StringAssert.Contains(deadLetters.Detail, "unknown", StringComparison.Ordinal);
        StringAssert.Contains(failed.Detail, "no fresh read at the end", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_step_that_could_not_be_judged_fails_the_run()
    {
        var judged = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 0, 0, true, 0, UnjudgedSteps: []));
        var unjudged = CorrectnessChecks.Evaluate(new CorrectnessInput(
            100, Crm, Erp, 0, 0, 0, 0, true, 0, UnjudgedSteps: ["step 2 (8/s): the broker was read in only 2 of 25 samples; at least 20 are needed"]));

        Assert.IsTrue(Check(judged, "every step could be judged").Passed);
        var check = Check(unjudged, "every step could be judged");
        Assert.IsFalse(check.Passed);
        StringAssert.Contains(check.Detail, "step 2 (8/s)", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Injected_failures_pass_when_the_count_matches()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, Crm, Erp, 0, 0, 5, 5, true, 0));

        Assert.IsTrue(Check(checks, "Failed messages match the injected failures").Passed);
    }

    [TestMethod]
    public void Unreadable_run_reports_fail_their_checks()
    {
        var checks = CorrectnessChecks.Evaluate(new CorrectnessInput(100, null, null, 0, 0, 0, 0, true, 0));

        Assert.IsFalse(Check(checks, "created = linked").Passed);
        Assert.IsFalse(Check(checks, OnePerAccount).Passed);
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
    public void The_drain_rate_of_a_backlog_that_fills_after_sending_stops_starts_at_its_peak()
    {
        // The shape a downstream subscription has in a burst: empty when sending stops, filled by
        // the consumer before it, then emptied.
        IReadOnlyList<(TimeSpan, long)> drain =
        [
            (TimeSpan.FromSeconds(5), 0), (TimeSpan.FromSeconds(10), 32), (TimeSpan.FromSeconds(15), 40),
            (TimeSpan.FromSeconds(20), 39), (TimeSpan.FromSeconds(1615), 0), (TimeSpan.FromSeconds(1620), 0),
        ];

        Assert.AreEqual(0.025, RunAnalysis.DrainRate(drain));
        Assert.IsNull(RunAnalysis.DrainRate([(TimeSpan.Zero, 0), (TimeSpan.FromSeconds(5), 9), (TimeSpan.FromSeconds(10), 0)]));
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
