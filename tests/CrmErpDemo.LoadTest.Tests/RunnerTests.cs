#pragma warning disable CA1707, CA2007

using System.Net;
using System.Text;
using System.Text.Json;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Pipeline;
using CrmErpDemo.LoadTest.Reporting;
using CrmErpDemo.LoadTest.Scenarios;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

/// <summary>
/// Whole runs against stand-ins for crm-api, erp-api, nimbus-ops and the broker. They run on the real
/// clock, with steps of a second or two.
/// </summary>
[TestClass]
public sealed class RunnerTests
{
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_ramp_does_not_advance_past_a_step_whose_requests_fail_after_it_ended()
    {
        // crm-api holds every request of the first step until well after the step has ended, then
        // refuses it. Judged at the step's end, all of them would still be in flight and none failed.
        using var target = new FakeTarget(crm: async request =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1800));
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var options = target.Options("ramp", new ScenarioOptions(null, null, [20, 40], TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(200), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.HasCount(1, summary.Steps, "The second step never started.");
        Assert.AreEqual(20, target.CrmRequests, "Only the first step's 20 requests were sent.");
        var verdict = summary.Steps[0].Verdict!;
        Assert.IsFalse(verdict.Sustained);
        Assert.IsFalse(verdict.Inconclusive, "The requests were waited for, so the step has a verdict.");
        Assert.AreEqual(100, verdict.FailedPercent);
        Assert.IsNull(summary.LastSustainedRate);
        Assert.AreEqual(20, summary.StoppedAtRate);
        Assert.IsFalse(summary.StoppedWithoutVerdict);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_run_in_which_crm_api_refuses_every_request_does_not_exit_with_success()
    {
        using var target = new FakeTarget(crm: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var options = target.Options("steady", new ScenarioOptions(20, TimeSpan.FromSeconds(1), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.AreEqual(0, summary.Accepted);
        Assert.AreEqual(20, summary.FailedRequests);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "crm-api accepted requests").Passed);
        Assert.IsTrue(summary.Checks.Single(c => c.Name == "created = linked").Passed, "Nothing was created, so the counts agree; that alone would have passed the run.");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_run_whose_Monitor_feed_is_stale_at_the_end_does_not_pass_the_outcome_checks()
    {
        // The feed answers fresh for the preflight, then only stale.
        var calls = 0;
        using var target = new FakeTarget(monitorStale: () => Interlocked.Increment(ref calls) > 1);
        var options = target.Options("steady", new ScenarioOptions(20, TimeSpan.FromSeconds(1), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "no Failed messages").Passed);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "no dead-lettered messages").Passed);
        Assert.IsTrue(summary.Notes.Any(n => n.Contains("stale", StringComparison.Ordinal)));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_clean_run_passes_and_exits_with_success()
    {
        using var target = new FakeTarget();
        var options = target.Options("steady", new ScenarioOptions(10, TimeSpan.FromSeconds(2), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0));

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, string.Join("; ", summary.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        Assert.AreEqual(20, summary.Accepted);
        Assert.IsTrue(summary.Valid);
        Assert.IsTrue(summary.Steps[0].Verdict!.Sustained, string.Join("; ", summary.Steps[0].Verdict!.Reasons));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_pipeline_run_accepts_lowercased_topic_names_from_Azure_Service_Bus()
    {
        // Azure Service Bus lowercases topic names in runtime properties while preserving subscription casing.
        using var target = new FakeTarget(lowercaseTopics: true);
        var options = target.Options("steady", Steady(10, 1), "pipeline");

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        Assert.AreEqual(10, summary.Handled);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_clean_pipeline_run_passes_and_reports_what_the_sink_handled()
    {
        using var target = new FakeTarget();
        var options = target.Options("steady", Steady(20, 1), "pipeline") with { Pipeline = PipelineOptions.Default with { Sessions = 4, SinkSessions = 16 } };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        Assert.AreEqual("pipeline", summary.Path);
        Assert.AreEqual(20, summary.Accepted);
        Assert.AreEqual(20, summary.Handled);
        Assert.AreEqual(20, summary.RoundTripLatency!.Count);
        Assert.AreEqual(16, target.Transport.StartedWith!.SinkSessions, "The sink was started with the run's settings.");
        Assert.HasCount(4, target.Transport.Published.Select(m => m.SessionKey).Distinct().ToList());
        Assert.AreEqual(0, target.CrmRequests, "The pipeline path sends nothing to crm-api.");
        Assert.IsTrue(summary.Checks.Single(c => c.Name == "every session was handled in order").Passed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_pipeline_run_whose_sink_never_gets_a_message_neither_drains_nor_passes()
    {
        // The queues are empty throughout; only the sink's own count shows that a message is missing.
        using var target = new FakeTarget(transport: new FakePipelineTransport { Lose = sequence => sequence == 3 });
        var options = target.Options("steady", Steady(20, 1), "pipeline") with { DrainTimeout = TimeSpan.FromSeconds(2) };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.IsNull(summary.DrainSeconds);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "drained").Passed);
        var handled = summary.Checks.Single(c => c.Name == "every published message was handled");
        Assert.IsFalse(handled.Passed);
        StringAssert.Contains(handled.Detail, "published 20, handled 19", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_pipeline_run_in_which_a_message_is_delivered_twice_fails_that_check_only()
    {
        using var target = new FakeTarget(transport: new FakePipelineTransport { Repeat = sequence => sequence == 5 });
        var options = target.Options("steady", Steady(20, 1), "pipeline");

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        CollectionAssert.AreEqual(new[] { "no message was handled twice" }, summary.Checks.Where(c => !c.Passed).Select(c => c.Name).ToArray());
    }

    [TestMethod]
    public async Task A_pipeline_run_against_a_broker_without_the_load_test_topics_is_refused()
    {
        using var target = new FakeTarget(loadTestTopics: false);
        var options = target.Options("steady", Steady(20, 1), "pipeline");

        var exception = await Assert.ThrowsAsync<LoadTestException>(
            () => LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None));

        StringAssert.Contains(exception.Message, "NIMBUS_LOADTEST=true", StringComparison.Ordinal);
        Assert.IsNull(target.Transport.StartedWith, "Nothing was started.");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_failure_storm_turns_ERP_error_mode_on_for_the_middle_part_and_off_again()
    {
        using var target = new FakeTarget();
        var options = target.Options("failure-storm", Steady(10, 3) with { FailureRate = 0.5, FailureReason = "throttled" });

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        CollectionAssert.AreEqual(
            new[]
            {
                """/api/admin/error-mode {"enabled":true,"reason":"throttled","failureRate":0.5}""",
                """/api/admin/error-mode {"enabled":false,"reason":null,"failureRate":null}""",
            },
            target.ErpSwitches.ToArray());
        Assert.HasCount(3, summary.Steps);
        Assert.AreEqual("storm: ERP error mode on", summary.Steps[1].Label);
        Assert.IsNotNull(summary.Storm);
        Assert.IsGreaterThan(summary.Storm.FromSeconds, summary.Storm.ToSeconds);
        // 10 of the 30 requests were sent while the mode was on: after the first step, before the last.
        Assert.AreEqual(10, target.CrmRequestsWhileErrorModeOn);
        Assert.IsTrue(summary.Notes.Any(n => n.Contains("The storm failed no message", StringComparison.Ordinal)), "The stand-in ERP fails nothing, and the report says so.");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_failure_storm_that_is_aborted_still_turns_ERP_error_mode_off()
    {
        using var target = new FakeTarget();
        var options = target.Options("failure-storm", Steady(10, 6));
        using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, abort.Token));

        Assert.HasCount(2, target.ErpSwitches);
        StringAssert.Contains(target.ErpSwitches[^1], "\"enabled\":false", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Slow_consumer_on_the_round_trip_delays_the_ERP_adapter_for_the_run_and_no_longer()
    {
        using var target = new FakeTarget();
        var options = target.Options("slow-consumer", Steady(10, 1) with { DelayMs = 750 });

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        CollectionAssert.AreEqual(
            new[]
            {
                """/api/admin/processing-delay {"enabled":true,"delayMs":750}""",
                """/api/admin/processing-delay {"enabled":false,"delayMs":750}""",
            },
            target.ErpSwitches.ToArray());
        Assert.AreEqual(0, target.CrmRequestsBeforeFirstSwitch, "The delay was on before the first request.");
        Assert.AreEqual(750, summary.ErpDelayMs);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Hot_session_on_the_round_trip_creates_its_accounts_once_and_then_updates_them_in_turn()
    {
        using var target = new FakeTarget();
        var options = target.Options("hot-session", Steady(10, 1)) with { Pipeline = PipelineOptions.Default with { Sessions = 2 } };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        Assert.AreEqual(2, target.CrmCreates);
        Assert.AreEqual(10, target.CrmUpdates);
        CollectionAssert.AreEquivalent(new[] { "lt-run1-0-v5", "lt-run1-1-v5" }, target.AccountNames.ToArray());
        Assert.AreEqual("create the accounts", summary.Steps[0].Label);
        Assert.IsNull(summary.Steps[0].Verdict, "Creating the accounts is preparation, not a judged step.");
        var order = summary.Checks.Single(c => c.Name == "every ERP customer ended at the last version published for it");
        Assert.IsTrue(order.Passed, order.Detail);
        StringAssert.Contains(summary.Checks.Single(c => c.Name == "every accepted request created an account").Detail, "accepted creations 2, created 2", StringComparison.Ordinal);
        Assert.IsNull(summary.RoundTripLatency, "An update moves the timestamp the latency is measured to.");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Hot_session_fails_when_an_ERP_customer_is_left_at_an_earlier_version()
    {
        // ERP applies every update but the last one of the second account.
        using var target = new FakeTarget(erpIgnores: name => name == "lt-run1-1-v5");
        var options = target.Options("hot-session", Steady(10, 1)) with { Pipeline = PipelineOptions.Default with { Sessions = 2 } };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        var order = summary.Checks.Single(c => c.Name == "every ERP customer ended at the last version published for it");
        Assert.IsFalse(order.Passed);
        StringAssert.Contains(order.Detail, "expected 'lt-run1-1-v5', ERP has 'lt-run1-1-v4'", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_pipeline_run_is_not_drained_while_the_sinks_handler_still_holds_a_message()
    {
        // The handler takes 1.5 s, and a message in a handler is on no queue: every sample shows empty
        // queues from the start. Drained must wait for samples taken after the sink had caught up.
        using var target = new FakeTarget();
        var options = target.Options("steady", Steady(10, 1), "pipeline") with { Pipeline = PipelineOptions.Default with { HandlerMs = 1500 } };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        // The last message is published about 0.9 s in and handled about 2.4 s in; sending ends at 1 s.
        Assert.IsGreaterThan(1.2, summary.DrainSeconds!.Value);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_pipeline_run_that_lost_an_accepted_message_fails_although_as_many_were_handled_as_accepted()
    {
        // Message 3 is accepted and never delivered. Message 5 is delivered, and its publish then
        // reports a timeout. 19 accepted, 19 handled.
        using var target = new FakeTarget(transport: new FakePipelineTransport { Lose = s => s == 3, AckLost = s => s == 5 });
        var options = target.Options("steady", Steady(20, 1), "pipeline");

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.AreEqual(19, summary.Accepted);
        Assert.AreEqual(19, summary.Handled);
        var handled = summary.Checks.Single(c => c.Name == "every published message was handled");
        Assert.IsFalse(handled.Passed);
        StringAssert.Contains(handled.Detail, "numbers 3", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_repeat_delivered_while_the_sink_shuts_down_is_still_counted()
    {
        using var target = new FakeTarget(transport: new FakePipelineTransport { RepeatAtShutdown = s => s == 7 });
        var options = target.Options("steady", Steady(20, 1), "pipeline");

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.IsFalse(summary.Checks.Single(c => c.Name == "no message was handled twice").Passed);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_data_volume_run_whose_queues_never_empty_after_a_fill_fails_and_names_the_step_it_skipped()
    {
        // The sink never gets message 3, so the run cannot settle after the fill. The final drain
        // would then find the queues empty; without this check the run passed with nothing measured.
        using var target = new FakeTarget(transport: new FakePipelineTransport { Lose = s => s == 3 });
        var options = target.Options("data-volume", Volume(20), "pipeline") with { DrainTimeout = TimeSpan.FromSeconds(1) };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.HasCount(1, summary.Steps, "The measured step never ran.");
        var planned = summary.Checks.Single(c => c.Name == "the run did everything it planned");
        Assert.IsFalse(planned.Passed);
        StringAssert.Contains(planned.Detail, "step 1 (fill to 20); step 2 did not run", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_data_volume_fill_that_falls_short_of_its_volume_does_not_go_on_to_measure_at_it()
    {
        using var target = new FakeTarget(transport: new FakePipelineTransport { AckLost = s => s == 4 });
        var options = target.Options("data-volume", Volume(20), "pipeline");

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.HasCount(1, summary.Steps);
        StringAssert.Contains(
            summary.Checks.Single(c => c.Name == "the run did everything it planned").Detail,
            "ended with 19 publishes accepted, short of 20", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Latency_over_the_run_leaves_out_the_wait_between_two_steps()
    {
        // 1 s of filling, at least 1 s of settling (the handler takes that long), 1 s of measuring.
        using var target = new FakeTarget();
        var options = target.Options("data-volume", Volume(20), "pipeline") with { Pipeline = PipelineOptions.Default with { HandlerMs = 1000 } };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(0, exit, Failures(summary));
        Assert.HasCount(2, summary.Steps);
        Assert.IsLessThan(2.4, summary.LatencyOverTime[^1].ToSeconds, "Two seconds were spent sending.");
        Assert.IsTrue(summary.LatencyOverTime.All(w => w.Latency is not null), "No part of the sending time is empty.");
        Assert.IsLessThan(2.4, summary.SendSeconds);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Hot_session_does_not_start_updating_until_every_account_is_linked()
    {
        // crm-api never links the second account, though the queues are empty.
        using var target = new FakeTarget(linked: created => Math.Min(created, 1));
        var options = target.Options("hot-session", Steady(10, 1)) with
        {
            Pipeline = PipelineOptions.Default with { Sessions = 2 }, DrainTimeout = TimeSpan.FromSeconds(2),
        };

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        Assert.AreEqual(0, target.CrmUpdates, "No update was sent.");
        StringAssert.Contains(
            summary.Checks.Single(c => c.Name == "the run did everything it planned").Detail,
            "crm-api has 2 of the 2 accounts and 1 of them linked", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_storm_whose_switch_on_was_applied_but_never_answered_is_still_switched_off()
    {
        // erp-api turns error mode on, and the connection drops before its answer arrives.
        using var target = new FakeTarget(erpDropsAnswer: body => body.Contains("\"enabled\":true", StringComparison.Ordinal));
        var options = target.Options("failure-storm", Steady(10, 3));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None));

        Assert.HasCount(2, target.ErpSwitches);
        StringAssert.Contains(target.ErpSwitches[^1], "\"enabled\":false", StringComparison.Ordinal);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task A_run_that_cannot_switch_the_ERP_delay_off_again_does_not_exit_with_success()
    {
        using var target = new FakeTarget(erpDropsAnswer: body => body.Contains("\"enabled\":false", StringComparison.Ordinal));
        var options = target.Options("slow-consumer", Steady(10, 1) with { DelayMs = 750 });

        var exit = await LoadTestRunner.RunAsync(options, target.Target, CancellationToken.None, CancellationToken.None);
        var summary = await ReportWriter.ReadAsync(target.RunDirectory, CancellationToken.None);

        Assert.AreEqual(LoadTestRunner.ExitChecksFailed, exit);
        StringAssert.Contains(
            summary.Checks.Single(c => c.Name == "the run did everything it planned").Detail,
            "processing delay could not be turned off again", StringComparison.Ordinal);
    }

    // data-volume with one volume: a fill of one second at 20/s, then a measured second at 10/s.
    private static ScenarioOptions Volume(long volume) =>
        Steady(10, 1) with { Volumes = [volume], FillRate = 20, Warmup = TimeSpan.Zero };

    private static ScenarioOptions Steady(double rate, double seconds) =>
        new(rate, TimeSpan.FromSeconds(seconds), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), 0);

    private static string Failures(RunSummary summary) =>
        string.Join("; ", summary.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}"));

    /// <summary>
    /// Stand-ins for the three services, the broker and the pipeline transport. crm-api answers its
    /// account requests as the test says; every account it accepts is reported back as created,
    /// linked and held once by ERP, under the name of its last accepted request.
    /// </summary>
    private sealed class FakeTarget : IDisposable
    {
        private const string RunId = "run1";
        private readonly string _output = Path.Combine(Path.GetTempPath(), "crmerp-loadtest-tests", Guid.NewGuid().ToString("N"));
        private readonly List<HttpClient> _clients = [];
        private readonly List<Account> _accounts = [];
        private readonly Func<string, bool> _erpIgnores;
        private readonly Func<int, int> _linked;
        private int _crmRequests;
        private int _crmCreates;
        private int _crmUpdates;
        private int _crmRequestsWhileErrorModeOn;
        private int _crmRequestsBeforeFirstSwitch = -1;
        private volatile bool _errorModeOn;

        public FakeTarget(
            Func<HttpRequestMessage, Task<HttpResponseMessage>>? crm = null, Func<bool>? monitorStale = null,
            FakePipelineTransport? transport = null, bool loadTestTopics = true, Func<string, bool>? erpIgnores = null,
            Func<int, int>? linked = null, Func<string, bool>? erpDropsAnswer = null, bool lowercaseTopics = false)
        {
            _erpIgnores = erpIgnores ?? (_ => false);
            _linked = linked ?? (created => created);
            Transport = transport ?? new FakePipelineTransport();
            var crmLoad = Client(async request =>
            {
                Interlocked.Increment(ref _crmRequests);
                if (_errorModeOn) Interlocked.Increment(ref _crmRequestsWhileErrorModeOn);
                if (crm is not null) return Record(await crm(request), null, null);
                var name = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.GetProperty("legalName").GetString()!;
                if (request.Method == HttpMethod.Put)
                {
                    Interlocked.Increment(ref _crmUpdates);
                    return Record(new HttpResponseMessage(HttpStatusCode.OK), Guid.Parse(request.RequestUri!.Segments[^1]), name);
                }

                Interlocked.Increment(ref _crmCreates);
                return Record(new HttpResponseMessage(HttpStatusCode.Created), null, name);
            });
            var crmProbe = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath.EndsWith("/load-test", StringComparison.Ordinal)
                ? """{"enabled":true,"service":"crm-api","preset":"tuned","settings":"test","broker":"emulator","storeProvider":"sqlserver"}"""
                : CrmReport())));
            var erpProbe = Client(async request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Put)
                {
                    var body = await request.Content!.ReadAsStringAsync();
                    lock (ErpSwitches)
                    {
                        if (ErpSwitches.Count == 0) _crmRequestsBeforeFirstSwitch = CrmRequests;
                        ErpSwitches.Add($"{path} {body}");
                    }

                    if (path.EndsWith("/error-mode", StringComparison.Ordinal)) _errorModeOn = body.Contains("\"enabled\":true", StringComparison.Ordinal);
                    // The switch is applied either way; the test decides whether the caller hears of it.
                    if (erpDropsAnswer?.Invoke(body) == true) throw new HttpRequestException("The connection was closed before the response arrived.");
                    return Json("{}");
                }

                return Json(path switch
                {
                    _ when path.EndsWith("/load-test", StringComparison.Ordinal) =>
                        """{"enabled":true,"service":"erp-api","preset":"tuned","settings":"test","broker":"emulator","storeProvider":"sqlserver"}""",
                    _ when path.EndsWith("/outbox", StringComparison.Ordinal) => """{"pending":0,"parked":0,"oldestPendingAgeMs":null}""",
                    _ => ErpReport(),
                });
            });
            var ops = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
                ? $$"""{"environment":"dev","stale":{{(monitorStale?.Invoke() == true ? "true" : "false")}},"endpoints":[{"status":{"endpointId":"ErpEndpoint","failedCount":0,"deferredCount":0,"pendingCount":0,"deadletterCount":0},"blockedSessionCount":0}]}"""
                : """{"generatedAtUtc":"2999-01-01T00:00:00Z","lastHour":[]}""")));
            Target = new RunTarget("test", crmLoad, new TargetApiClient(crmProbe, erpProbe), new MonitorFeedClient(ops), new EmptyBroker(loadTestTopics, lowercaseTopics))
            {
                MonitorRetryDelay = TimeSpan.FromMilliseconds(20),
                Pipeline = () => Transport,
            };
        }

        public RunTarget Target { get; }

        public FakePipelineTransport Transport { get; }

        /// <summary>Every PUT erp-api received, as "path body", in order.</summary>
        public List<string> ErpSwitches { get; } = [];

        public int CrmRequests => Volatile.Read(ref _crmRequests);

        public int CrmCreates => Volatile.Read(ref _crmCreates);

        public int CrmUpdates => Volatile.Read(ref _crmUpdates);

        public int CrmRequestsWhileErrorModeOn => Volatile.Read(ref _crmRequestsWhileErrorModeOn);

        public int CrmRequestsBeforeFirstSwitch => Volatile.Read(ref _crmRequestsBeforeFirstSwitch);

        /// <summary>The name each account ended with in CRM.</summary>
        public List<string> AccountNames
        {
            get
            {
                lock (_accounts) return _accounts.Select(a => a.CrmName).ToList();
            }
        }

        public string RunDirectory => Path.Combine(_output, RunId);

        // A lag tolerance no build machine exceeds: these tests are not about the tool's own timing.
        public RunOptions Options(string scenario, ScenarioOptions shape, string path = "roundtrip") => new(
            "test", scenario, path, shape, ["DK"], 64, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(30), _output, RunId);

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
            if (Directory.Exists(_output)) Directory.Delete(_output, recursive: true);
        }

        // An accepted create adds an account; an accepted update renames it, in CRM and (unless the
        // test says ERP ignores that name) in ERP.
        private HttpResponseMessage Record(HttpResponseMessage response, Guid? updated, string? name)
        {
            lock (_accounts)
            {
                if (response.StatusCode == HttpStatusCode.Created)
                {
                    var account = new Account(Guid.NewGuid(), Guid.NewGuid()) { CrmName = name ?? "", ErpName = name ?? "" };
                    _accounts.Add(account);
                    response.Content = new StringContent($$"""{"id":"{{account.Id}}"}""", Encoding.UTF8, "application/json");
                }
                else if (updated is { } id && name is not null && _accounts.SingleOrDefault(a => a.Id == id) is { } existing)
                {
                    existing.CrmName = name;
                    if (!_erpIgnores(name)) existing.ErpName = name;
                }
            }

            return response;
        }

        private string CrmReport()
        {
            lock (_accounts)
            {
                var links = string.Join(",", _accounts.Select(a => $$"""{"accountId":"{{a.Id}}","erpCustomerId":"{{a.Customer}}"}"""));
                return $$"""{"runId":"{{RunId}}","created":{{_accounts.Count}},"linked":{{_linked(_accounts.Count)}},"latencies":[],"links":[{{links}}]}""";
            }
        }

        private string ErpReport()
        {
            lock (_accounts)
            {
                var links = string.Join(",", _accounts.Select(a => $$"""{"customerId":"{{a.Customer}}","crmAccountId":"{{a.Id}}"}"""));
                var versions = string.Join(",", _accounts.Select(a => $"\"{a.Id}\":\"{a.ErpName}\""));
                return $$"""{"runId":"{{RunId}}","customers":{{_accounts.Count}},"crmAccounts":{{_accounts.Count}},"duplicateAccounts":0,"withoutCrmAccount":0,"duplicateAccountSample":[],"outbox":{"pending":0,"parked":0,"oldestPendingAgeMs":null},"links":[{{links}}],"versions":{""" + versions + "}}";
            }
        }

        private HttpClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        {
            var client = new HttpClient(new AsyncHandler(respond)) { BaseAddress = new Uri("http://target.test/") };
            _clients.Add(client);
            return client;
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private sealed class Account(Guid id, Guid customer)
        {
            public Guid Id { get; } = id;

            public Guid Customer { get; } = customer;

            public string CrmName { get; set; } = "";

            public string ErpName { get; set; } = "";
        }
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    /// <summary>A broker whose subscriptions never hold a message.</summary>
    private sealed class EmptyBroker(bool loadTestTopics, bool lowercaseTopics = false) : IBrokerObserver
    {
        public Task<BrokerSnapshot> ReadAsync(CancellationToken cancellationToken)
        {
            string Topic(string name) => lowercaseTopics ? name.ToLowerInvariant() : name;
            return Task.FromResult(new BrokerSnapshot(
                loadTestTopics
                    ? [new QueueDepth(Topic("ErpEndpoint"), "ErpEndpoint", 0, 0), new QueueDepth(Topic("LoadSinkEndpoint"), "LoadSinkEndpoint", 0, 0)]
                    : [new QueueDepth(Topic("ErpEndpoint"), "ErpEndpoint", 0, 0)],
                new Dictionary<string, long> { [Topic("ErpEndpoint")] = 0 }));
        }

        public Task<string> DescribeAsync(CancellationToken cancellationToken) => Task.FromResult("emulator");
    }
}
